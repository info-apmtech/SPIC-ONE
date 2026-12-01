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
    /// The view asked for: ?mode=mobile|signup, or the mobile view when the app's start page ("") opens on a device
    /// whose last sign-in was a farmer (recheck U5). An explicit /login keeps the form.
    /// </summary>
    public static string? Requested(string relativePath, string? queryMode, bool lastSignInFarmer)
    {
        if (queryMode is Mobile or SignUp) return queryMode;
        var path = (relativePath ?? string.Empty).Split('?', '#')[0];
        return path.Length == 0 && lastSignInFarmer ? Mobile : null;
    }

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
