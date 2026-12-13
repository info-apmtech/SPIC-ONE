using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Windows;

/// <summary>
/// Client-credentials token for WNS from Microsoft Entra. Cached (one immutable record) until five minutes before expiry;
/// one refresh at a time. A non-200 throws a fixed-text <see cref="InvalidOperationException"/> with no response body.
/// </summary>
public sealed class EntraWnsTokenSource(IOptionsMonitor<WindowsPushOptions> options, IPushTransport transport) : IWnsAccessTokenSource, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Cached(string Token, DateTime ValidUntilUtc);
    private volatile Cached? _cached;

    public async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && Fresh() is { } fast) return fast;
        await _gate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && Fresh() is { } cached) return cached;
            if (!options.CurrentValue.TryReadCredential(out var credential))
                throw new InvalidOperationException("WNS credential is missing or invalid.");

            var form = "grant_type=client_credentials"
                + "&client_id=" + Uri.EscapeDataString(credential.ClientId)
                + "&client_secret=" + Uri.EscapeDataString(credential.ClientSecret)
                + "&scope=" + Uri.EscapeDataString("https://wns.windows.com/.default");
            var uri = new Uri($"https://login.microsoftonline.com/{Uri.EscapeDataString(credential.TenantId)}/oauth2/v2.0/token");
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.OAuth, HttpMethod.Post, uri,
                new Dictionary<string, string>(), Encoding.UTF8.GetBytes(form), "application/x-www-form-urlencoded"), ct);
            if (response.Status != 200)
                throw new InvalidOperationException($"WNS access token request failed (HTTP {response.Status}).");

            string? token = null;
            var expiresIn = 3600;
            try
            {
                using var doc = JsonDocument.Parse(response.Body);
                if (doc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String) token = t.GetString();
                if (doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds)) expiresIn = seconds;
            }
            catch (JsonException)
            {
                // Unreadable body: token stays null and the check below throws the fixed-text error.
            }
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("WNS access token response had no token.");

            _cached = new Cached(token, DateTime.UtcNow.AddSeconds(Math.Max(0, expiresIn - 300)));
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? Fresh() => _cached is { } c && DateTime.UtcNow < c.ValidUntilUtc ? c.Token : null;

    public void Dispose() => _gate.Dispose();
}
