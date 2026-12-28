namespace SPIC.Core.DTOs;

// "Update password" on the Profile page (api/Profile/password). No request carries a user id or a
// mobile number: both come from the signed-in account on the server.

public sealed class ProfilePasswordMobileDto
{
    /// <summary>False when the account has no usable 10-digit mobile.</summary>
    public bool HasMobile { get; set; }
    public string MaskedMobile { get; set; } = string.Empty;
}

public sealed class ProfilePasswordOtpSentDto
{
    public string MaskedMobile { get; set; } = string.Empty;
    public int ResendInSeconds { get; set; }
    /// <summary>Only filled in Development when no real SMS provider is set up.</summary>
    public string? DevCode { get; set; }
}

public sealed class ProfilePasswordVerifyDto
{
    public string? Code { get; set; }
}

public sealed class ProfilePasswordTicketDto
{
    /// <summary>Single-use proof that the code was verified; needed to set the password.</summary>
    public string Ticket { get; set; } = string.Empty;
}

public sealed class ProfilePasswordSetDto
{
    public string? Ticket { get; set; }
    public string? NewPassword { get; set; }
    public string? ConfirmPassword { get; set; }
}

public sealed class ProfilePasswordMessageDto
{
    public string? Message { get; set; }
    public int RetryAfterSeconds { get; set; }
}
