using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SpicAPI.Services;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.FarmerPortal;
using System.Security.Claims;
using System.Text.RegularExpressions;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Self-service profile for the currently logged-in user.
    ///
    /// The target record is resolved exclusively from the authenticated claims (the request carries no
    /// id), so a caller can never address another user:
    ///
    ///   ClaimTypes.NameIdentifier -> UserInfo.Id -> Employeelogin.UserId -> EmployeeInformation.Id
    ///
    /// Only email and phone numbers can be changed. Every other value (name, code, role, designation,
    /// location, status) is managed by an administrator through Employee Management. Dealer and Farmer
    /// accounts cannot edit here.
    ///
    ///   Employee          EmployeeInformation.Email / PersonalPhoneNumber / OfficialPhoneNumber, with
    ///                     AppUsers.Email and AppUsers.PhoneNumber (= official phone) kept in step.
    ///   No employee row   (Admin, SuperAdmin, ...) AppUsers.Email / PhoneNumber.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class ProfileController : ControllerBase
    {
        private const string NotAllowedMessage = "Profile editing is not available for Dealer and Farmer accounts.";

        private readonly UserManager<UserInfo> _userManager;
        private readonly AppDbContext _db;

        public ProfileController(UserManager<UserInfo> userManager, AppDbContext db)
        {
            _userManager = userManager;
            _db = db;
        }

        /// <summary>
        /// The caller's own identity id. Falls back to the short JWT claim
        /// names in case a token was issued without the mapped claim type.
        /// Never read from the request.
        /// </summary>
        private string? CurrentUserId =>
            User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("nameid")?.Value
            ?? User.FindFirst("sub")?.Value;

        [HttpGet]
        public async Task<IActionResult> GetMyProfile()
        {
            var user = await CurrentUserAsync();
            if (user == null)
                return NotFound(new { message = "Authenticated user could not be resolved." });

            if (IsAdminRole(user.Role))
                return Ok(MapAccountToDto(user));

            var (login, employee) = await ResolveEmployeeAsync(user);
            if (login == null || employee == null)
            {
                return CanEdit(user.Role)
                    ? Ok(MapAccountToDto(user))
                    : NotFound(new { message = "No employee record is linked to this account." });
            }

            var dto = MapToDto(employee, user, login);

            if (dto.Role == AppRole.SpecialAdmin)
            {
                dto.SpecialAdminLocations = await _db.Set<SpecialAdminLocations>().AsNoTracking()
                    .Where(x => x.EmployeeInformationID == employee.Id)
                    .Select(r => new SpecialAdminLocationItem
                    {
                        StateId = r.StateId,
                        RegionId = r.RegionId,
                        HeadquarterId = r.HeadquarterId
                    })
                    .ToListAsync();
            }

            return Ok(dto);
        }

        [HttpPut]
        public async Task<IActionResult> UpdateMyProfile([FromBody] ProfileUpdateDto request)
        {
            var user = await CurrentUserAsync();
            if (user == null)
                return NotFound(new { message = "Authenticated user could not be resolved." });

            if (!CanEdit(user.Role))
                return Refused();

            if (IsAdminRole(user.Role))
                return await UpdateAccountAsync(user, request);

            var (login, employee) = await ResolveEmployeeAsync(user);
            if (login != null && !CanEdit(login.Role))
                return Refused();

            return login == null || employee == null
                ? await UpdateAccountAsync(user, request)
                : await UpdateEmployeeAsync(user, login, employee, request);
        }

        private async Task<IActionResult> UpdateEmployeeAsync(
            UserInfo user, Employeelogin login, EmployeeInformation employee, ProfileUpdateDto request)
        {
            // A value that is missing or unchanged is left alone and not re-validated, so an old record
            // with (say) no official phone does not block an e-mail correction.
            var email = Changed(request.Email, employee.Email);
            var personalPhone = Changed(request.PersonalPhoneNumber, employee.PersonalPhoneNumber);
            var officialPhone = Changed(request.OfficialPhoneNumber, employee.OfficialPhoneNumber);

            if (personalPhone != null && !IsPhone(personalPhone))
                return Invalid("Personal phone number must be 10 digits.");
            if (officialPhone != null && !IsPhone(officialPhone))
                return Invalid("Official phone number must be 10 digits.");
            if (officialPhone != null && await IsFarmerNumberAsync(officialPhone, user.Id))
                return Invalid("That official phone number belongs to a farmer account.");

            if (email != null)
            {
                if (EmailError(email) is { } error)
                    return Invalid(error);

                // One person may hold several employee records / logins under one Employee Code;
                // those share an e-mail address legitimately.
                var code = (employee.EmployeeCode ?? string.Empty).Trim().ToLower();
                var ownRecordIds = await _db.Set<EmployeeInformation>()
                    .Where(x => x.Id == employee.Id || (code != "" && x.EmployeeCode.ToLower() == code))
                    .Select(x => x.Id)
                    .ToListAsync();
                var ownUserIds = await _db.Set<Employeelogin>()
                    .Where(l => ownRecordIds.Contains(l.EmployeeInformationID))
                    .Select(l => l.UserId)
                    .ToListAsync();
                ownUserIds.Add(user.Id);

                var lower = email.ToLower();
                if (await _db.Set<EmployeeInformation>()
                        .AnyAsync(x => !ownRecordIds.Contains(x.Id) && x.Email.ToLower() == lower))
                    return Invalid("Email is already used by another employee.");
                if (await IsEmailOfAnotherAccountAsync(email, ownUserIds))
                    return Invalid("Email is already used by another account.");
            }

            if (email == null && personalPhone == null && officialPhone == null)
                return Saved(MapToDto(employee, user, login));

            await using var transaction = await _db.Database.BeginTransactionAsync();

            // Several logins can point to one employee record. As in the employee editor
            // (EmployeeRegistrationController.Update), a login that changes it gets its own record, so
            // nobody else's contact details change.
            var shared = await _db.Set<Employeelogin>().AnyAsync(l =>
                l.EmployeeInformationID == employee.Id && l.Id != login.Id
                && l.UserId != user.Id && l.UserId != user.UserName);
            if (shared)
                employee = await GiveOwnRecordAsync(login, employee, user.Id);

            employee.Email = email ?? employee.Email;
            employee.PersonalPhoneNumber = personalPhone ?? employee.PersonalPhoneNumber;
            employee.OfficialPhoneNumber = officialPhone ?? employee.OfficialPhoneNumber;
            employee.UpdatedAt = DateTime.Now;
            employee.UpdatedBy = user.Id;

            ApplyToAccount(user, email, officialPhone);

            try
            {
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (DbUpdateException)
            {
                return Invalid("Profile could not be updated. Please try again.");
            }

            return Saved(MapToDto(employee, user, login));
        }

        /// <summary>Accounts with no employee record: e-mail and phone live on AppUsers only.</summary>
        private async Task<IActionResult> UpdateAccountAsync(UserInfo user, ProfileUpdateDto request)
        {
            var email = Changed(request.Email, user.Email);
            var phone = Changed(request.PhoneNumber, user.PhoneNumber);

            if (phone != null && !IsPhone(phone))
                return Invalid("Phone number must be 10 digits.");
            if (phone != null && await IsFarmerNumberAsync(phone, user.Id))
                return Invalid("That phone number belongs to a farmer account.");

            if (email != null)
            {
                if (EmailError(email) is { } error)
                    return Invalid(error);
                if (await IsEmailOfAnotherAccountAsync(email, new List<string> { user.Id }))
                    return Invalid("Email is already used by another account.");
            }

            if (email != null || phone != null)
            {
                ApplyToAccount(user, email, phone);
                try
                {
                    await _db.SaveChangesAsync();
                }
                catch (DbUpdateException)
                {
                    return Invalid("Profile could not be updated. Please try again.");
                }
            }

            return Saved(MapAccountToDto(user));
        }

        /// <summary>
        /// Saved through the context, not UserManager.UpdateAsync: its user-name validator would block an
        /// e-mail or phone change for older accounts (see ProfilePasswordController.SetPassword).
        /// </summary>
        private void ApplyToAccount(UserInfo user, string? email, string? phone)
        {
            if (email == null && phone == null) return;

            if (email != null)
            {
                user.Email = email;
                user.NormalizedEmail = _userManager.NormalizeEmail(email);
            }
            if (phone != null)
                user.PhoneNumber = phone;

            user.ConcurrencyStamp = Guid.NewGuid().ToString();
            user.UpdatedAt = DateTime.Now;
            user.UpdatedBy = user.Id;
        }

        private async Task<EmployeeInformation> GiveOwnRecordAsync(
            Employeelogin login, EmployeeInformation source, string userId)
        {
            var copy = (EmployeeInformation)_db.Entry(source).CurrentValues.ToObject();
            copy.Id = 0;
            copy.CreatedBy = userId;
            copy.CreatedAt = DateTime.Now;
            _db.Add(copy);
            await _db.SaveChangesAsync();

            login.EmployeeInformationID = copy.Id;

            // Multi-location assignments are keyed by the employee record, so they move with the login.
            if (login.Role == AppRole.SpecialAdmin)
            {
                var rows = await _db.Set<SpecialAdminLocations>().AsNoTracking()
                    .Where(x => x.EmployeeInformationID == source.Id)
                    .ToListAsync();
                foreach (var row in rows)
                {
                    row.Id = 0;
                    row.EmployeeInformationID = copy.Id;
                    _db.Add(row);
                }
            }

            return copy;
        }

        private async Task<UserInfo?> CurrentUserAsync()
        {
            var userId = CurrentUserId;
            return string.IsNullOrWhiteSpace(userId) ? null : await _userManager.FindByIdAsync(userId);
        }

        /// <summary>
        /// The caller's login and employee rows, through the one shared rule in EmployeeloginSelection,
        /// so the Profile page, the update and the JWT claims all act on the same Employeelogin row.
        /// </summary>
        private async Task<(Employeelogin? Login, EmployeeInformation? Employee)> ResolveEmployeeAsync(UserInfo user)
        {
            var login = (await _db.Set<Employeelogin>().ResolveAsync(user.Id, user.UserName)).Row;
            if (login == null) return (null, null);

            var employee = await _db.Set<EmployeeInformation>().FindAsync(login.EmployeeInformationID);
            return (login, employee);
        }

        private async Task<bool> IsEmailOfAnotherAccountAsync(string email, List<string> ownUserIds)
        {
            // AppUsers.NormalizedEmail carries a non-unique index, so the database will not refuse one.
            var normalized = _userManager.NormalizeEmail(email);
            return await _db.Users.AnyAsync(u => !ownUserIds.Contains(u.Id) && u.NormalizedEmail == normalized);
        }

        /// <summary>
        /// The farmer SMS sign-in refuses a number that any non-farmer account carries
        /// (FarmerAuthController.BelongsToNonFarmerAsync), so taking a farmer's number here would lock
        /// that farmer out.
        /// </summary>
        private async Task<bool> IsFarmerNumberAsync(string phone, string userId)
        {
            var userName = FarmerPhone.UserNameFor(phone);
            var variants = FarmerPhone.StoredVariants(phone);
            return await _db.Users.AnyAsync(u => u.Id != userId && u.Role == AppRole.Farmer &&
                (u.UserName == userName || u.UserName == phone
                 || (u.PhoneNumber != null && variants.Contains(u.PhoneNumber))));
        }

        /// <summary>The trimmed new value, or null when nothing was sent or it equals the stored one.</summary>
        private static string? Changed(string? requested, string? stored)
        {
            var value = requested?.Trim();
            return value == null || value == (stored ?? string.Empty).Trim() ? null : value;
        }

        private static bool IsPhone(string value) => Regex.IsMatch(value, @"\A[0-9]{10}\z");

        private static string? EmailError(string email) =>
            email.Length == 0 ? "Email is required."
            : email.Length > 256 || !Regex.IsMatch(email, @"\A[^@\s]+@[^@\s]+\.[^@\s]+\z") ? "Enter a valid email address."
            : null;

        private static bool CanEdit(AppRole role) => role != AppRole.Dealer && role != AppRole.Farmer;

        /// <summary>Admin and SuperAdmin are seeded/created straight into AspNetUsers with no linked
        /// EmployeeInformation/Employeelogin row.</summary>
        private static bool IsAdminRole(AppRole role) => role == AppRole.Admin || role == AppRole.SuperAdmin;

        private IActionResult Refused() =>
            StatusCode(StatusCodes.Status403Forbidden, new { message = NotAllowedMessage });

        private IActionResult Invalid(string message) => BadRequest(new { message });

        private IActionResult Saved(ProfileDto data) =>
            Ok(new { message = "Profile updated successfully", requiresReauthentication = false, data });

        private static ProfileDto MapAccountToDto(UserInfo user) => new()
        {
            Name = user.Name ?? string.Empty,
            Email = user.Email ?? string.Empty,
            UserName = user.UserName ?? string.Empty,
            PhoneNumber = user.PhoneNumber ?? string.Empty,
            Role = user.Role,
            DesignationId = user.DesignationId ?? 0,
            RegionIds = Array.Empty<int>(),
            HeadquartersIds = Array.Empty<int>(),
            IsActive = user.IsActive
        };

        private static ProfileDto MapToDto(EmployeeInformation employee, UserInfo user, Employeelogin login) => new()
        {
            LoginId = login.Id,
            EmployeeInformationId = employee.Id,
            EmployeeCode = employee.EmployeeCode ?? string.Empty,
            Name = employee.Name ?? string.Empty,
            Email = employee.Email ?? string.Empty,
            PersonalPhoneNumber = employee.PersonalPhoneNumber ?? string.Empty,
            OfficialPhoneNumber = employee.OfficialPhoneNumber ?? string.Empty,
            Role = login.Role,
            DesignationId = user.DesignationId ?? 0,
            ZoneId = login.ZoneId,
            StateId = login.StateId,
            RegionId = login.RegionId,
            HeadquartersId = login.HeadquartersId,
            RegionIds = login.RegionIds ?? (login.RegionId > 0 ? new[] { login.RegionId } : Array.Empty<int>()),
            HeadquartersIds = login.HeadquartersIds ?? (login.HeadquartersId > 0 ? new[] { login.HeadquartersId } : Array.Empty<int>()),
            IsActive = login.IsActive
        };
    }
}
