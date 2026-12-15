namespace SPIC.Core.AppUpdates;

/// <summary>
/// App update check (docs/app-updates.md). The installed apps (Android / iOS / Windows / Mac) ask
/// GET api/AppUpdate?platform=..&amp;version=.. on start; the API answers from configuration
/// (AppUpdates:&lt;Platform&gt;), so a release is announced or made compulsory without a new build.
/// </summary>
public enum AppUpdateStatus
{
    /// <summary>Nothing to do (also the answer when the platform is not configured).</summary>
    UpToDate = 0,
    /// <summary>A newer version exists; the app shows a dismissible banner.</summary>
    Optional = 1,
    /// <summary>The installed version is below the minimum; the app blocks until updated.</summary>
    Required = 2
}

/// <summary>Response of GET api/AppUpdate.</summary>
public sealed record AppUpdateInfo(
    AppUpdateStatus Status,
    string? LatestVersion,
    string? MinimumVersion,
    string? UpdateUrl,
    string? Notes);

/// <summary>Version parsing and comparison shared by the API and the apps.</summary>
public static class AppVersionRules
{
    /// <summary>
    /// Parses "1.6", "1.6.0", "1.6.0.9", "v1.6.0" or "1.6.0+abc123" into a 4-part Version with missing
    /// parts as 0, so "1.6" == "1.6.0". Returns null for anything else.
    /// </summary>
    public static Version? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.StartsWith('v') || v.StartsWith('V')) v = v[1..];
        var cut = v.IndexOfAny(['+', '-', ' ']);
        if (cut > 0) v = v[..cut];

        var parts = v.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        }
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    /// <summary>
    /// Required when installed &lt; minimum, Optional when installed &lt; latest, otherwise UpToDate.
    /// An unreadable installed version is treated as up to date: a bad header must never lock
    /// anybody out of the app.
    /// </summary>
    public static AppUpdateStatus Evaluate(string? installed, string? latest, string? minimum)
    {
        var current = Parse(installed);
        if (current is null) return AppUpdateStatus.UpToDate;

        var min = Parse(minimum);
        if (min is not null && current < min) return AppUpdateStatus.Required;

        var newest = Parse(latest);
        if (newest is not null && current < newest) return AppUpdateStatus.Optional;

        return AppUpdateStatus.UpToDate;
    }
}
