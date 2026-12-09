namespace SPIC.Core.FarmerPortal;

/// <summary>Per-IP and all-sign-ups hourly caps for the farmer password sign-up.</summary>
public sealed record SignupLimits(int PerIpHourly, int GlobalHourly)
{
    public const int DefaultPerIpHourly = 5;
    public const int DefaultGlobalHourly = 200;

    /// <summary>FarmerPortal:SignupPerIpHourlyCap / SignupGlobalHourlyCap; missing, junk or non-positive → default.</summary>
    public static SignupLimits From(string? perIp, string? global) =>
        new(Positive(perIp, DefaultPerIpHourly), Positive(global, DefaultGlobalHourly));

    private static int Positive(string? value, int fallback) =>
        int.TryParse(value, out var n) && n > 0 ? n : fallback;
}

public enum SignupOutcome { Allowed, IpHourLimit, GlobalHourLimit }

/// <summary>
/// Farmer username/password sign-up (docs/superpowers/specs/2026-12-01-farmer-password-signup-design.md).
/// Pure rules, pinned by the regression harness; FarmerAuthController only applies them.
/// </summary>
public static class FarmerSignupRules
{
    /// <summary>UserInfo.CreatedBy of an account made by the password sign-up.</summary>
    public const string CreatedBy = "FarmerSignup";

    public const int MinUserNameLength = 4;
    public const int MaxUserNameLength = 30;
    public const int MinPasswordLength = 8;

    /// <summary>Wrong passwords before a farmer account is locked, and for how long.</summary>
    public const int MaxFailedPasswords = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan LimitWindow = TimeSpan.FromHours(1);

    public static string NormaliseUserName(string? userName) => (userName ?? string.Empty).Trim();

    /// <summary>Null when the user name can be used, else the message to show.</summary>
    public static string? UserNameError(string? userName)
    {
        var name = NormaliseUserName(userName);
        if (name.Length == 0) return "Please choose a user name.";
        if (name.Length < MinUserNameLength || name.Length > MaxUserNameLength) return "User name must be 4 to 30 characters.";
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_'))
            return "Use only letters, numbers, dot (.) and underscore (_).";
        // Never a mobile number: SAS soil records are matched by user name as well as by phone.
        if (!name.Any(char.IsAsciiLetter)) return "User name must contain at least one letter.";
        // "f" + 10 digits is the user name of the OTP accounts (FarmerPhone.UserNameFor).
        if (name.Length == 11 && (name[0] == 'f' || name[0] == 'F') && name.Skip(1).All(char.IsAsciiDigit))
            return "This user name is not available.";
        return null;
    }

    /// <summary>Null when the password can be used, else the message to show.</summary>
    public static string? PasswordError(string? password) =>
        (password ?? string.Empty).Length < MinPasswordLength ? "Password must be at least 8 characters." : null;

    /// <summary>
    /// The phone number that may be used to find the farmer's SAS records: a self-sign-up number counts only once
    /// it is confirmed by OTP, so typing someone else's number shows nothing. OTP and staff-created accounts are unchanged.
    /// </summary>
    public static string TrustedSasPhone(string? phone, bool phoneConfirmed, string? createdBy) =>
        createdBy == CreatedBy && !phoneConfirmed ? string.Empty : phone ?? string.Empty;

    /// <summary>Only Farmer-role accounts count wrong passwords towards the lockout; staff login is unchanged.</summary>
    public static bool CountsFailedPasswords(SPIC.Core.Entities.AppRole role) => role == SPIC.Core.Entities.AppRole.Farmer;

    /// <summary>
    /// The IP the per-IP sign-up cap counts against. The web host is Blazor Server, so every web farmer reaches the
    /// API from the web container; only with FarmerPortal:TrustedClientKey set does the API see the browser's IP.
    /// Without the key the per-IP cap would lock every web farmer out after a few sign-ups, so only the global cap applies.
    /// </summary>
    public static string? LimiterIp(string? clientIp, bool trustedKeyConfigured) => trustedKeyConfigured ? clientIp : null;

    /// <summary>
    /// Public sign-up is open in Production only once FarmerPortal:TrustedClientKey is set: without it the API
    /// cannot tell web farmers apart (they all come from the web host), so there is no per-IP cap and one client
    /// could make accounts, probe numbers and use up the global cap. Always open outside Production.
    /// </summary>
    public static bool SignupAvailable(bool isProduction, bool trustedKeyConfigured) => !isProduction || trustedKeyConfigured;

    /// <summary>
    /// An OTP for a number held, unverified, by a password sign-up does NOT open that account. The number was only
    /// typed at sign-up, so receiving its SMS proves nothing about who owns the account: the person who knows the
    /// password does. The OTP sign-in is refused (no session, no change to the account, no second account) and the
    /// farmer is told to use the user name and password. Accounts made by OTP, or by staff, are not affected.
    /// </summary>
    public static bool OtpBlockedByPasswordAccount(string? createdBy, bool phoneConfirmed) => createdBy == CreatedBy && !phoneConfirmed;

    /// <summary>The answer when <see cref="OtpBlockedByPasswordAccount"/> refuses an OTP sign-in.</summary>
    public const string PasswordAccountOtpMessage =
        "This mobile number belongs to an account that signs in with a user name and password. Please sign in with your user name and password.";

    /// <summary>The answer when an OTP sign-in finds an account made (or given the Farmer role) by staff whose number was never verified.</summary>
    public const string UnverifiedAccountOtpMessage =
        "This mobile number is linked to an account set up by SPIC staff and has not been verified. Please sign in with the user name and password you were given, or contact SPIC support.";

    /// <summary>
    /// Ownership rule for OTP sign-in (2026-12-09): an OTP opens an EXISTING farmer account only when that account's
    /// number is already verified (<c>PhoneNumberConfirmed</c>, which only an OTP-created account or a trusted
    /// process sets). Anything else (a password sign-up, an account staff created or moved to the Farmer role, any
    /// account whose number was only typed in) is refused and left exactly as it is: the code proves the phone, not
    /// the account. Returns the refusal message, or null when the OTP may open the account. A number with no account
    /// still gets a new OTP account.
    /// </summary>
    public static string? OtpRefusalForExisting(string? createdBy, bool phoneConfirmed) =>
        phoneConfirmed ? null
        : OtpBlockedByPasswordAccount(createdBy, phoneConfirmed) ? PasswordAccountOtpMessage
        : UnverifiedAccountOtpMessage;

    /// <summary>Whether one more sign-up may go ahead, given the attempts already made (UTC).</summary>
    public static (SignupOutcome Outcome, int RetryAfterSeconds) DecideSignup(DateTime nowUtc,
        IReadOnlyList<DateTime> ipAttemptsUtc, IReadOnlyList<DateTime> globalAttemptsUtc, SignupLimits limits)
    {
        var windowStart = nowUtc - LimitWindow;
        var ip = ipAttemptsUtc.Where(t => t > windowStart).ToList();
        if (ip.Count >= limits.PerIpHourly) return (SignupOutcome.IpHourLimit, RetryAfter(ip, nowUtc));
        var global = globalAttemptsUtc.Where(t => t > windowStart).ToList();
        if (global.Count >= limits.GlobalHourly) return (SignupOutcome.GlobalHourLimit, RetryAfter(global, nowUtc));
        return (SignupOutcome.Allowed, 0);
    }

    private static int RetryAfter(List<DateTime> counted, DateTime nowUtc)
    {
        var leaves = counted.Min() + LimitWindow - nowUtc;
        return Math.Max(1, (int)Math.Ceiling(leaves.TotalSeconds));
    }
}
