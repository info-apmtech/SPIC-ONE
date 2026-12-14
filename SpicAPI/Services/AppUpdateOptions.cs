namespace SpicAPI.Services;

/// <summary>
/// Configuration section "AppUpdates" (docs/app-updates.md). One entry per installed app; in Azure
/// set e.g. AppUpdates__Android__LatestVersion=1.7.0 and AppUpdates__Android__MinimumVersion=1.6.0.
/// An empty entry means "no update to announce", so this ships switched off.
/// </summary>
public sealed class AppUpdateOptions
{
    public const string SectionName = "AppUpdates";

    public AppUpdatePlatformOptions Android { get; set; } = new();
    public AppUpdatePlatformOptions iOS { get; set; } = new();
    public AppUpdatePlatformOptions Windows { get; set; } = new();
    public AppUpdatePlatformOptions MacCatalyst { get; set; } = new();

    /// <summary>Entry for the X-Spic-Client style platform name (android, ios, windows, maccatalyst).</summary>
    public AppUpdatePlatformOptions? For(string? platform) => platform?.Trim().ToLowerInvariant() switch
    {
        "android" => Android,
        "ios" => iOS,
        "windows" => Windows,
        "maccatalyst" or "mac" or "macos" => MacCatalyst,
        _ => null
    };
}

public sealed class AppUpdatePlatformOptions
{
    /// <summary>Newest version in the store / on the download feed. Older apps see an optional banner.</summary>
    public string? LatestVersion { get; set; }

    /// <summary>Oldest version still allowed. Older apps are blocked until updated. Leave empty normally.</summary>
    public string? MinimumVersion { get; set; }

    /// <summary>Play Store / App Store / .appinstaller link the Update button opens.</summary>
    public string? UpdateUrl { get; set; }

    /// <summary>Optional one-line "what's new" text shown in the prompt.</summary>
    public string? Notes { get; set; }
}
