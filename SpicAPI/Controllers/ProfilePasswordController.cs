using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;
using SpicAPI.Services;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// "Update password" on the Profile page, proved by an SMS code.
    ///
    ///   GET  api/Profile/password             -> the registered mobile, masked
    ///   POST api/Profile/password/otp         -> sends a code to that mobile
    ///   POST api/Profile/password/otp/verify  { code }  -> a single-use ticket
    ///   POST api/Profile/password             { ticket, newPassword, confirmPassword }
    ///
    /// The user and the mobile come only from the signed-in account. Code rules (length, lifetime,
    /// attempts, send limits) are FarmerOtpRules, the same as the mobile sign-in. The state is one
    /// AppUserTokens row per user, so a code can only ever be used by the account that asked for it,
    /// and every change to it runs under a per-user PostgreSQL advisory lock.
    /// Farmers are refused by FarmerDenyByDefaultFilter (no [FarmerAccess] here).
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/Profile/password")]
    public class ProfilePasswordController : ControllerBase
    {
        private const string TokenProvider = "SpicPasswordOtp";
        private const string TokenName = "challenge";
        private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(10);

        private const string NoMobileMessage =
            "No valid mobile number is registered on your account. Please ask your administrator to add one.";
        private const string ExpiredMessage = "This code has expired. Please ask for a new code.";
        private const string TooManyMessage = "Too many tries, request a new code.";
        private const string VerifyAgainMessage = "Your verification has expired. Please ask for a new code.";

        private readonly AppDbContext _db;
        private readonly UserManager<UserInfo> _userManager;
        private readonly IGenericRepository<Employeelogin> _employeeLogins;
        private readonly ISmsSender _sms;
        private readonly IConfiguration _config;
        private readonly IHostEnvironment _env;
        private readonly ILogger<ProfilePasswordController> _logger;

        public ProfilePasswordController(AppDbContext db, UserManager<UserInfo> userManager,
            IGenericRepository<Employeelogin> employeeLogins, ISmsSender sms, IConfiguration config,
            IHostEnvironment env, ILogger<ProfilePasswordController> logger)
        {
            _db = db;
            _userManager = userManager;
            _employeeLogins = employeeLogins;
            _sms = sms;
            _config = config;
            _env = env;
            _logger = logger;
        }

        private sealed class State
        {
            public string Phone { get; set; } = "";
            public string? CodeHash { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public int Attempts { get; set; }
            public string? TicketHash { get; set; }
            public DateTime TicketExpiresAtUtc { get; set; }
            public List<DateTime> SendsUtc { get; set; } = new();
        }

        [HttpGet]
        public async Task<IActionResult> Mobile()
        {
            var user = await CurrentUserAsync();
            if (user is null) return Unauthorized();

            var phone = await RegisteredMobileAsync(user);
            return Ok(new ProfilePasswordMobileDto
            {
                HasMobile = phone is not null,
                MaskedMobile = phone is null ? "" : FarmerPhone.Mask(phone)
            });
        }

        [HttpPost("otp")]
        public async Task<IActionResult> SendCode()
        {
            var user = await CurrentUserAsync();
            if (user is null) return Unauthorized();

            var phone = await RegisteredMobileAsync(user);
            if (phone is null) return BadRequest(Error(NoMobileMessage));

            if (_env.IsProduction() && !_sms.DeliversRealSms)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, Error("SMS is not set up yet. Please try later."));

            var now = DateTime.UtcNow;
            var code = FarmerOtpRules.GenerateCode();

            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var (row, state) = await LoadLockedAsync(user.Id);
                state.SendsUtc.RemoveAll(t => t <= now - FarmerOtpRules.DayWindow);

                // Per-number limits only: the caller is signed in, so there is no anonymous IP or pumping risk.
                var decision = FarmerOtpRules.DecideSend(now, state.SendsUtc, 0, 0, OtpLimits.Default);
                if (!decision.Allowed)
                {
                    Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString();
                    return StatusCode(StatusCodes.Status429TooManyRequests, new ProfilePasswordMessageDto
                    {
                        Message = decision.Outcome == OtpSendOutcome.Cooldown
                            ? $"Please wait {decision.RetryAfterSeconds} seconds before asking for a new code."
                            : "Too many codes were sent to your mobile. Please try again later.",
                        RetryAfterSeconds = decision.RetryAfterSeconds
                    });
                }

                state.Phone = phone;
                state.CodeHash = Hash(code, phone, user.Id);
                state.ExpiresAtUtc = now + FarmerOtpRules.CodeLifetime;
                state.Attempts = 0;
                state.TicketHash = null;
                state.SendsUtc.Add(now);
                await SaveAsync(row, state);
                await tx.CommitAsync();
            }

            var sent = await _sms.SendOtpAsync(phone, code, HttpContext.RequestAborted);
            if (!sent.Success)
                return StatusCode(StatusCodes.Status502BadGateway, Error("We could not send the SMS right now. Please try again in a minute."));

            // The APM gateway makes its own code: store the hash of the one it really sent.
            if (sent.ProviderGeneratedCode is { } providerCode)
            {
                await using var tx = await _db.Database.BeginTransactionAsync();
                var (row, state) = await LoadLockedAsync(user.Id);
                if (state.CodeHash == Hash(code, phone, user.Id))
                {
                    state.CodeHash = Hash(providerCode, phone, user.Id);
                    await SaveAsync(row, state);
                    await tx.CommitAsync();
                }
            }

            return Ok(new ProfilePasswordOtpSentDto
            {
                MaskedMobile = FarmerPhone.Mask(phone),
                ResendInSeconds = (int)FarmerOtpRules.ResendCooldown.TotalSeconds,
                DevCode = _env.IsDevelopment() && !_sms.DeliversRealSms ? code : null
            });
        }

        [HttpPost("otp/verify")]
        public async Task<IActionResult> VerifyCode([FromBody] ProfilePasswordVerifyDto dto)
        {
            var user = await CurrentUserAsync();
            if (user is null) return Unauthorized();

            var code = dto.Code?.Trim();
            if (!FarmerOtpRules.IsWellFormedCode(code))
                return BadRequest(Error("Please enter the 6-digit code from the SMS."));

            var phone = await RegisteredMobileAsync(user);
            if (phone is null) return BadRequest(Error(NoMobileMessage));

            var now = DateTime.UtcNow;
            await using var tx = await _db.Database.BeginTransactionAsync();
            var (row, state) = await LoadLockedAsync(user.Id);

            // A code sent to a number that is no longer the registered one does not count.
            var live = state.CodeHash is not null && state.Phone == phone;
            var outcome = FarmerOtpRules.DecideVerify(now, live ? state.ExpiresAtUtc : null, null, state.Attempts,
                state.CodeHash, Hash(code!, phone, user.Id));

            switch (outcome)
            {
                case OtpVerifyOutcome.NoChallenge:
                    return BadRequest(Error(ExpiredMessage));
                case OtpVerifyOutcome.TooManyAttempts:
                    return BadRequest(Error(TooManyMessage));
                case OtpVerifyOutcome.WrongCode:
                    var left = FarmerOtpRules.TriesLeftAfterWrong(state.Attempts);
                    state.Attempts++;
                    await SaveAsync(row, state);
                    await tx.CommitAsync();
                    return BadRequest(Error(left == 0 ? TooManyMessage
                        : left == 1 ? "That code is not right. 1 try left."
                        : $"That code is not right. {left} tries left."));
            }

            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            state.CodeHash = null; // single use
            state.TicketHash = HashTicket(ticket);
            state.TicketExpiresAtUtc = now + TicketLifetime;
            await SaveAsync(row, state);
            await tx.CommitAsync();

            return Ok(new ProfilePasswordTicketDto { Ticket = ticket });
        }

        [HttpPost]
        public async Task<IActionResult> SetPassword([FromBody] ProfilePasswordSetDto dto)
        {
            var user = await CurrentUserAsync();
            if (user is null) return Unauthorized();

            var password = dto.NewPassword ?? "";
            if (string.IsNullOrWhiteSpace(password))
                return BadRequest(Error("Please enter a new password."));
            if (password != dto.ConfirmPassword)
                return BadRequest(Error("The two passwords do not match."));

            // The policy configured in Program.cs, the same validators UserManager runs on create.
            foreach (var validator in _userManager.PasswordValidators)
            {
                var check = await validator.ValidateAsync(_userManager, user, password);
                if (!check.Succeeded)
                    return BadRequest(Error(string.Join(" ", check.Errors.Select(e => e.Description))));
            }

            var now = DateTime.UtcNow;
            await using var tx = await _db.Database.BeginTransactionAsync();
            var (row, state) = await LoadLockedAsync(user.Id);

            if (string.IsNullOrEmpty(dto.Ticket) || state.TicketHash is null || state.TicketExpiresAtUtc <= now
                || !FarmerOtpRules.HashesMatch(state.TicketHash, HashTicket(dto.Ticket)))
                return BadRequest(Error(VerifyAgainMessage));

            // Saved through the context, not UserManager.UpdateAsync: its user-name / e-mail validators
            // would block a password change for older accounts whose other fields do not pass them.
            user.PasswordHash = _userManager.PasswordHasher.HashPassword(user, password);
            user.SecurityStamp = Guid.NewGuid().ToString();
            user.ConcurrencyStamp = Guid.NewGuid().ToString();
            // The legacy plaintext column is cleared, never refilled: the employee editor sends it back
            // on save, which would silently restore the old password.
            user.Password = string.Empty;
            user.UpdatedAt = DateTime.Now;
            user.UpdatedBy = user.Id;

            state.TicketHash = null;
            row.Value = JsonSerializer.Serialize(state);

            // Sign out everywhere: no refresh token issued under the old password survives.
            var localNow = DateTime.Now;
            var tokens = await _db.RefreshTokens.Where(t => t.UserId == user.Id && !t.IsRevoked).ToListAsync();
            foreach (var token in tokens)
            {
                token.IsRevoked = true;
                token.RevokedAt = localNow;
            }

            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            _logger.LogInformation("User {UserId} changed their password from the Profile page (SMS code)", user.Id);
            return Ok(new ProfilePasswordMessageDto { Message = "Password updated. Please sign in with your new password." });
        }

        // ---------------------------------------------------------------- helpers

        private async Task<UserInfo?> CurrentUserAsync()
        {
            var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var user = id is null ? null : await _userManager.FindByIdAsync(id);
            return user;
        }

        /// <summary>
        /// The signed-in account's mobile. Employees: the Official Phone on their employee record first,
        /// because the employee editor updates that and not AppUsers.PhoneNumber, which can be stale.
        /// Everyone else: AppUsers.PhoneNumber (dealers then fall back to their registration).
        /// </summary>
        private async Task<string?> RegisteredMobileAsync(UserInfo user)
        {
            if (user.Role == AppRole.Dealer)
            {
                if (Usable(user.PhoneNumber) is { } own) return own;
                var dealerPhone = await _db.DealerRegistrations.AsNoTracking()
                    .Where(d => d.UserTableId == user.Id)
                    .Select(d => d.OfficialContactNumber)
                    .FirstOrDefaultAsync();
                return Usable(dealerPhone);
            }

            var login = (await _employeeLogins.GetAllWithInactive().ResolveAsync(user.Id, user.UserName)).Row;
            var employee = login is null
                ? null
                : await _db.Set<EmployeeInformation>().AsNoTracking()
                    .FirstOrDefaultAsync(e => e.Id == login.EmployeeInformationID);
            return Usable(employee?.OfficialPhoneNumber) ?? Usable(user.PhoneNumber) ?? Usable(employee?.PersonalPhoneNumber);

            static string? Usable(string? stored)
            {
                var phone = FarmerPhone.Normalise(stored);
                return FarmerPhone.IsValid(phone) ? phone : null;
            }
        }

        /// <summary>The caller's state row, under a lock held until the surrounding transaction ends.</summary>
        private async Task<(IdentityUserToken<string> Row, State State)> LoadLockedAsync(string userId)
        {
            var key = "password-otp:" + userId;
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");

            var row = await _db.UserTokens.FirstOrDefaultAsync(t =>
                t.UserId == userId && t.LoginProvider == TokenProvider && t.Name == TokenName);
            if (row is null)
            {
                row = new IdentityUserToken<string> { UserId = userId, LoginProvider = TokenProvider, Name = TokenName };
                _db.UserTokens.Add(row);
            }
            else
            {
                // A second load in the same request must see what is in the database now.
                await _db.Entry(row).ReloadAsync();
            }

            var state = string.IsNullOrEmpty(row.Value) ? null : JsonSerializer.Deserialize<State>(row.Value);
            return (row, state ?? new State());
        }

        private Task SaveAsync(IdentityUserToken<string> row, State state)
        {
            row.Value = JsonSerializer.Serialize(state);
            return _db.SaveChangesAsync();
        }

        private string Hash(string code, string phone, string userId) =>
            FarmerOtpRules.HashCode(code, phone + ":" + userId, Pepper());

        private static string HashTicket(string ticket) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));

        private string Pepper()
        {
            var pepper = _config["FarmerPortal:OtpPepper"];
            return string.IsNullOrWhiteSpace(pepper) ? _config["Jwt:Key"] ?? string.Empty : pepper;
        }

        private static ProfilePasswordMessageDto Error(string message) => new() { Message = message };
    }
}
