using SPIC.Core.DTOs;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Which view the login card opens with (docs/superpowers/specs/2026-12-01-farmer-password-signup-design.md):
/// null = username / password form, "mobile" = farmer mobile code, "signup" = create a farmer account.
/// Pure, pinned by the regression harness (FarmerPortalSignupTests).
/// </summary>
public static class LoginModes
{
    public const string Mobile = "mobile";
    public const string SignUp = "signup";

    /// <summary>Mobile code requested but not confirmed available (false, or unknown - options still loading,
    /// or the options call failed/timed out/404'd): never assumed open (2026-12-03 message correction).</summary>
    public const string MobileUnavailableNote = "Mobile OTP sign-in is currently unavailable. Please try again later.";

    /// <summary>Sign-up requested but not confirmed available, same "unknown = unavailable" rule as above.</summary>
    public const string SignUpUnavailableNote = "Farmer account creation is currently unavailable. Please try again later.";

    /// <summary>
    /// The view asked for: ?mode=mobile|signup only. The start page always shows the normal form, also on a device
    /// whose last sign-in was a farmer (owner, 2026-12-01): the farmer bar offers the mobile code one tap away.
    /// </summary>
    public static string? Requested(string? queryMode) => queryMode is Mobile or SignUp ? queryMode : null;

    /// <summary>Only a farmer view waits for api/FarmerAuth/options; the staff form shows at once.</summary>
    public static bool WaitForOptions(string? requested) => requested is Mobile or SignUp;

    /// <summary>The view to show and the note under the form title, once the options are known (null = unknown).
    /// A previous generic "sign in with your username and password" note was misleading for a new farmer with no
    /// account yet; the note is now specific to which action was requested, whether it was confirmed unavailable
    /// or simply not yet confirmed (options null/errored/timed out) - both are "not open" until proven otherwise.</summary>
    public static (string? Mode, string? Notice) Resolve(string? requested, FarmerAuthOptionsDto? options) => requested switch
    {
        Mobile when options?.MobileCodeAvailable == true => (Mobile, null),
        SignUp when options?.SignupAvailable == true => (SignUp, null),
        Mobile => (null, MobileUnavailableNote),
        SignUp => (null, SignUpUnavailableNote),
        _ => (null, null)
    };
}
