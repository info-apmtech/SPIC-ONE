using System.Net.Http.Json;
using SPIC.Core.AppUpdates;
using SPIC.MauiBlazorApp.Shared.Services.Telemetry;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Asks the API whether this installed app is out of date (docs/app-updates.md). Used by
/// Components/Feedback/AppUpdatePrompt, which sits in Routes.razor so it covers the login screen
/// too. Does nothing on the Web host: the website is always the latest version.
///
/// Every failure (offline, old API without the endpoint, bad JSON) is silent and leaves the app
/// usable - an update check must never be the reason someone cannot work.
/// </summary>
public sealed class AppUpdateService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ClientInfo _client;
    private readonly PlatformService _platform;

    // Optional updates dismissed in this app run, by version, so the banner does not come back on
    // every page. Static: one app process = one user, and a restart shows it again (on purpose).
    private static string? _dismissedVersion;

    public AppUpdateService(HttpClient http, ClientInfo client, PlatformService platform)
    {
        _http = http;
        _client = client;
        _platform = platform;
    }

    /// <summary>Last answer from the API; null until the first successful check.</summary>
    public AppUpdateInfo? Current { get; private set; }

    /// <summary>The version this app reports (ApplicationDisplayVersion).</summary>
    public string InstalledVersion => _client.Version;

    /// <summary>Whether this host checks at all (installed apps only).</summary>
    public bool IsEnabled => !_platform.IsWeb;

    public bool IsRequired => Current?.Status == AppUpdateStatus.Required;

    public bool ShowOptional =>
        Current?.Status == AppUpdateStatus.Optional &&
        !string.Equals(_dismissedVersion, Current.LatestVersion, StringComparison.OrdinalIgnoreCase);

    public event Action? OnChange;

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEnabled) return;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            var url = "api/AppUpdate?platform=" + Uri.EscapeDataString(_client.ClientHeader) +
                      "&version=" + Uri.EscapeDataString(_client.Version);
            var info = await _http.GetFromJsonAsync<AppUpdateInfo>(url, timeout.Token);
            if (info is null) return;

            Current = info;
            OnChange?.Invoke();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timed out: keep the previous answer.
        }
        catch (HttpRequestException)
        {
        }
        catch (System.Text.Json.JsonException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    /// <summary>Hide the optional banner for this version until the app restarts.</summary>
    public void DismissOptional()
    {
        if (Current?.Status != AppUpdateStatus.Optional) return;
        _dismissedVersion = Current.LatestVersion;
        OnChange?.Invoke();
    }
}
