using SPIC.Core.Entities;

namespace SPIC.Core.DTOs
{
    /// <summary>
    /// Self-service profile update for the currently logged-in user: e-mail and phone numbers only.
    ///
    /// Ownership is resolved on the server from the authenticated claims, so the contract carries no
    /// user, employee or login id. A property left null is not changed.
    ///
    /// Employees send Email, PersonalPhoneNumber and OfficialPhoneNumber (EmployeeInformation).
    /// Accounts without an employee record send Email and PhoneNumber (AppUsers).
    /// </summary>
    public class ProfileUpdateDto
    {
        public string? Email { get; set; }
        public string? PersonalPhoneNumber { get; set; }
        public string? OfficialPhoneNumber { get; set; }
        public string? PhoneNumber { get; set; }
    }

    /// <summary>
    /// The caller's own profile, self-scoped. Carries ids rather than lookup text
    /// for Designation/Zone/State/Region/Headquarter so the edit form can bind the
    /// dropdowns directly to the current selection, exactly as the entities store
    /// them. The page resolves the display names from the same master APIs.
    /// </summary>
    public class ProfileDto
    {
        /// <summary>Identity of the Employeelogin row the server resolved through
        /// the shared selection rule. The Profile page must display and edit this
        /// exact row rather than picking one itself, because GET and PUT resolve it
        /// the same way.</summary>
        public int LoginId { get; set; }
        public int EmployeeInformationId { get; set; }

        public string EmployeeCode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;

        /// <summary>UserInfo.UserName. Only populated for accounts without an employee record
        /// (EmployeeInformationId 0); left empty otherwise.</summary>
        public string UserName { get; set; } = string.Empty;
        public string PersonalPhoneNumber { get; set; } = string.Empty;
        public string OfficialPhoneNumber { get; set; } = string.Empty;

        /// <summary>UserInfo.PhoneNumber, for accounts without an employee record.</summary>
        public string PhoneNumber { get; set; } = string.Empty;

        public AppRole Role { get; set; }
        public int DesignationId { get; set; }
        public int ZoneId { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquartersId { get; set; }
        public int[]? RegionIds { get; set; }
        public int[]? HeadquartersIds { get; set; }
        public bool IsActive { get; set; } = true;

        public List<SpecialAdminLocationItem>? SpecialAdminLocations { get; set; }
    }
}
