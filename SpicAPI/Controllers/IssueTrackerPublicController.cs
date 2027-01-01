using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;
using SPIC.Core.IssueTracker;
using Spic.Infrastructure.Data;
using SpicAPI.Services;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Raising an issue before sign-in (docs/issue-tracker.md).
    ///
    ///   GET  api/IssueTrackerPublic/captcha        a picture captcha
    ///   POST api/IssueTrackerPublic/otp/request    captcha answer + mobile -> SMS code
    ///   POST api/IssueTrackerPublic/issues         multipart: mobile + code + the issue -> reference number
    ///
    /// The SMS code is only sent for a correct captcha, and an issue is only saved for a correct code. The
    /// send and try limits are the farmer sign-in's (FarmerOtpRules), counted in this feature's own table.
    /// </summary>
    [AllowAnonymous]
    [ApiController]
    [Route("api/[controller]")]
    public class IssueTrackerPublicController : ControllerBase
    {
        private const string InvalidPhoneMessage = "Please enter a valid 10-digit mobile number.";
        private const string CaptchaMessage = "The characters did not match. Please try the new picture.";
        private const string ExpiredCodeMessage = "This code has expired. Please ask for a new code.";
        private const string TooManyTriesMessage = "Too many tries, request a new code.";

        private readonly AppDbContext _db;
        private readonly ISmsSender _sms;
        private readonly IConfiguration _config;
        private readonly IHostEnvironment _env;
        private readonly IssueTrackerStore _store;
        private readonly ILogger<IssueTrackerPublicController> _logger;

        public IssueTrackerPublicController(AppDbContext db, ISmsSender sms, IConfiguration config, IHostEnvironment env,
            IssueTrackerStore store, ILogger<IssueTrackerPublicController> logger)
        {
            _db = db;
            _sms = sms;
            _config = config;
            _env = env;
            _store = store;
            _logger = logger;
        }

        [HttpGet("captcha")]
        [ResponseCache(NoStore = true)]
        public ActionResult<IssueCaptchaDto> Captcha()
        {
            var answer = IssueCaptcha.NewAnswer();
            return Ok(new IssueCaptchaDto
            {
                Token = IssueCaptcha.CreateToken(answer, DateTime.UtcNow, SigningKey()),
                Image = "data:image/png;base64," + Convert.ToBase64String(IssueCaptcha.Png(answer))
            });
        }

        [HttpPost("otp/request")]
        public async Task<IActionResult> RequestOtp([FromBody] IssueOtpRequestDto? dto)
        {
            var phone = FarmerPhone.Normalise(dto?.Phone);
            if (!FarmerPhone.IsValid(phone))
                return BadRequest(Error(InvalidPhoneMessage));

            // Never pretend: without a real SMS provider a production user would wait for a code
            // that is only written to the server log.
            if (_env.IsProduction() && !_sms.DeliversRealSms)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, Error("SMS is not set up yet. Please try later."));

            var now = DateTime.UtcNow;
            if (!await UseCaptchaAsync(dto?.CaptchaToken, dto?.CaptchaAnswer, now))
                return BadRequest(Error(CaptchaMessage));

            var ip = ClientIp();
            var limits = OtpLimits.From(_config["IssueTracker:OtpPerIpHourlyCap"], _config["IssueTracker:OtpGlobalHourlyCap"]);

            var retentionCutoff = now - FarmerOtpRules.Retention;
            await _db.IssueOtpChallenges.Where(c => c.CreatedAtUtc < retentionCutoff).ExecuteDeleteAsync();

            var code = FarmerOtpRules.GenerateCode();
            var challenge = new IssueOtpChallenge
            {
                Phone = phone,
                CodeHash = Hash(code, phone),
                CreatedAtUtc = now,
                ExpiresAtUtc = now + FarmerOtpRules.CodeLifetime,
                RequestIp = ip
            };

            // Count and insert under advisory locks, so the caps hold across parallel requests and replicas.
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                await LockAsync("issue-otp:phone:" + phone);
                if (ip is not null) await LockAsync("issue-otp:ip:" + ip);
                await LockAsync("issue-otp:global");

                var windowStart = now - FarmerOtpRules.LimitWindow;
                var dayStart = now - FarmerOtpRules.DayWindow;
                var phoneSends = await _db.IssueOtpChallenges.AsNoTracking()
                    .Where(c => c.Phone == phone && c.CreatedAtUtc > dayStart)
                    .Select(c => c.CreatedAtUtc)
                    .ToListAsync();
                var ipSends = ip is null ? 0
                    : await _db.IssueOtpChallenges.CountAsync(c => c.RequestIp == ip && c.CreatedAtUtc > windowStart);
                var globalSends = await _db.IssueOtpChallenges.CountAsync(c => c.CreatedAtUtc > windowStart);

                var decision = FarmerOtpRules.DecideSend(now, phoneSends, ipSends, globalSends, limits);
                if (!decision.Allowed)
                {
                    _logger.LogInformation("Issue OTP for {Phone} refused: {Outcome}", FarmerPhone.Mask(phone), decision.Outcome);
                    Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString();
                    return StatusCode(StatusCodes.Status429TooManyRequests, Error(decision.Outcome == OtpSendOutcome.Cooldown
                        ? $"Please wait {decision.RetryAfterSeconds} seconds before asking for a new code."
                        : "Too many codes were asked for. Please try again later."));
                }

                _db.IssueOtpChallenges.Add(challenge);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            // The row stays even when sending fails, so a failing provider cannot be hammered past the limits.
            var sent = await _sms.SendOtpAsync(phone, code, HttpContext.RequestAborted);
            if (!sent.Success)
                return StatusCode(StatusCodes.Status502BadGateway, Error("We could not send the SMS right now. Please try again in a minute."));

            // A provider that generates its own code (the APM gateway): store the code it actually sent.
            if (sent.ProviderGeneratedCode is { } providerCode)
            {
                var providerHash = Hash(providerCode, phone);
                await _db.IssueOtpChallenges.Where(c => c.Id == challenge.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.CodeHash, providerHash));
            }

            return Ok(new IssueOtpResponseDto
            {
                ExpiresInSeconds = (int)FarmerOtpRules.CodeLifetime.TotalSeconds,
                ResendInSeconds = (int)FarmerOtpRules.ResendCooldown.TotalSeconds,
                DevCode = _env.IsDevelopment() && !_sms.DeliversRealSms ? code : null
            });
        }

        [HttpPost("issues")]
        [RequestSizeLimit(IssueRules.MaxRequestBytes)]
        public async Task<IActionResult> Create([FromForm] string? phone, [FromForm] string? code, [FromForm] string? name,
            [FromForm] string? module, [FromForm] string? description, [FromForm] List<IFormFile>? files)
        {
            phone = FarmerPhone.Normalise(phone);
            if (!FarmerPhone.IsValid(phone))
                return BadRequest(Error(InvalidPhoneMessage));
            code = code?.Trim();
            if (!FarmerOtpRules.IsWellFormedCode(code))
                return BadRequest(Error("Please enter the 6-digit code from the SMS."));

            // Everything else is checked before the code is used up, so a typo does not cost a new SMS.
            if ((IssueRules.NameError(name) ?? IssueRules.FieldsError(module, description)) is { } fieldError)
                return BadRequest(Error(fieldError));
            var (images, imageError) = await IssueTrackerStore.ReadImagesAsync(files);
            if (imageError is not null)
                return BadRequest(Error(imageError));

            var now = DateTime.UtcNow;
            var challenge = await _db.IssueOtpChallenges.AsNoTracking()
                .Where(c => c.Phone == phone && c.ConsumedAtUtc == null && c.ExpiresAtUtc > now)
                .OrderByDescending(c => c.CreatedAtUtc)
                .FirstOrDefaultAsync();

            switch (FarmerOtpRules.DecideVerify(now, challenge?.ExpiresAtUtc, challenge?.ConsumedAtUtc,
                        challenge?.Attempts ?? 0, challenge?.CodeHash, Hash(code!, phone)))
            {
                case OtpVerifyOutcome.NoChallenge:
                    return BadRequest(Error(ExpiredCodeMessage));
                case OtpVerifyOutcome.TooManyAttempts:
                    return BadRequest(Error(TooManyTriesMessage));
                case OtpVerifyOutcome.WrongCode:
                    // Atomic, so parallel guesses cannot get past the attempt limit.
                    var counted = await _db.IssueOtpChallenges
                        .Where(c => c.Id == challenge!.Id && c.ConsumedAtUtc == null && c.Attempts < FarmerOtpRules.MaxAttempts)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.Attempts, c => c.Attempts + 1));
                    var left = FarmerOtpRules.TriesLeftAfterWrong(challenge!.Attempts);
                    return BadRequest(Error(counted == 0 || left == 0
                        ? TooManyTriesMessage
                        : $"That code is not right. {left} {(left == 1 ? "try" : "tries")} left."));
            }

            var issue = new IssueTicket
            {
                Source = IssueSource.Public,
                ReporterName = name!.Trim(),
                ReporterPhone = phone,
                Module = module!.Trim(),
                Description = description!.Trim().ReplaceLineEndings("\n")
            };

            // Using the code and saving the issue succeed or fail together.
            await using var tx = await _db.Database.BeginTransactionAsync();
            var consumed = await _db.IssueOtpChallenges
                .Where(c => c.Id == challenge!.Id && c.ConsumedAtUtc == null && c.Attempts < FarmerOtpRules.MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAtUtc, now));
            if (consumed == 0)
                return BadRequest(Error(ExpiredCodeMessage));
            await _store.AddAsync(issue, images);
            await tx.CommitAsync();

            _logger.LogInformation("Public issue {IssueId} raised from {Phone}", issue.Id, FarmerPhone.Mask(phone));
            return Ok(new IssueCreatedDto { Id = issue.Id, ReferenceNo = IssueRules.ReferenceNo(issue.Id) });
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>True only for an unexpired captcha of ours, on its first try, with the right answer.</summary>
        private async Task<bool> UseCaptchaAsync(string? token, string? answer, DateTime now)
        {
            if (!IssueCaptcha.TryRead(token, now, SigningKey(), out var nonce, out var expires))
                return false;

            await _db.IssueCaptchaUses.Where(c => c.ExpiresAtUtc < now).ExecuteDeleteAsync();
            var inserted = await _db.Database.ExecuteSqlInterpolatedAsync(
                $@"INSERT INTO ""IssueCaptchaUses"" (""Nonce"", ""ExpiresAtUtc"") VALUES ({nonce}, {expires}) ON CONFLICT DO NOTHING");
            return inserted == 1 && IssueCaptcha.AnswerMatches(token!, answer, SigningKey());
        }

        private string SigningKey() => _config["Jwt:Key"]
            ?? throw new InvalidOperationException("Jwt:Key is not configured.");

        private string Hash(string code, string phone)
        {
            var pepper = _config["FarmerPortal:OtpPepper"];
            return FarmerOtpRules.HashCode(code, "issue:" + phone, string.IsNullOrWhiteSpace(pepper) ? SigningKey() : pepper);
        }

        /// <summary>The browser IP the SPIC web host forwards (with the trusted key), else the proxy chain.</summary>
        private string? ClientIp() => FarmerOtpRules.ClientIp(
            Request.Headers[FarmerOtpRules.ClientIpHeader].ToString(),
            Request.Headers[FarmerOtpRules.ClientKeyHeader].ToString(),
            _config["FarmerPortal:TrustedClientKey"],
            Request.Headers["X-Forwarded-For"].ToString(),
            HttpContext.Connection.RemoteIpAddress?.ToString());

        private Task LockAsync(string key) =>
            _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");

        private static IssueErrorDto Error(string message) => new() { Message = message };
    }
}
