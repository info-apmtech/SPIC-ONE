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
    public const string FarmerNote = "Farmers: sign in with your username and password.";

    /// <summary>
    /// The view asked for: ?mode=mobile|signup only. The start page always shows the normal form, also on a device
    /// whose last sign-in was a farmer (owner, 2026-12-01): the farmer bar offers the mobile code one tap away.
    /// </summary>
    public static string? Requested(string? queryMode) => queryMode is Mobile or SignUp ? queryMode : null;

    /// <summary>Only a farmer view waits for api/FarmerAuth/options; the staff form shows at once.</summary>
    public static bool WaitForOptions(string? requested) => requested is Mobile or SignUp;

    /// <summary>The view to show and the note under the form title, once the options are known (null = unknown).</summary>
    public static (string? Mode, string? Notice) Resolve(string? requested, FarmerAuthOptionsDto? options) => requested switch
    {
        Mobile when options?.MobileCodeAvailable == true => (Mobile, null),
        SignUp when options?.SignupAvailable == true => (SignUp, null),
        Mobile or SignUp => (null, FarmerNote),
        _ => (null, null)
    };
}
