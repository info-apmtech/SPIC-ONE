using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Windows;

/// <summary>
/// Client-credentials token for WNS from Microsoft Entra. Cached (one immutable record) until five minutes before expiry;
/// one refresh at a time. The cache is keyed to the credential (a SHA-256 of tenant, client and secret), so a changed
/// credential gets a new token at once. A non-200 throws a fixed-text <see cref="InvalidOperationException"/> with no response body.
/// </summary>
public sealed class EntraWnsTokenSource(IOptionsMonitor<WindowsPushOptions> options, IPushTransport transport) : IWnsAccessTokenSource, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Cached(string Token, DateTime ValidUntilUtc, string Identity);
    private volatile Cached? _cached;

    public async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!options.CurrentValue.TryReadCredential(out var credential))
            throw new InvalidOperationException("WNS credential is missing or invalid.");
        var identity = Identity(credential);
        if (!forceRefresh && Fresh(identity) is { } fast) return fast;
        await _gate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && Fresh(identity) is { } cached) return cached;

            var form = "grant_type=client_credentials"
                + "&client_id=" + Uri.EscapeDataString(credential.ClientId)
                + "&client_secret=" + Uri.EscapeDataString(credential.ClientSecret)
                + "&scope=" + Uri.EscapeDataString("https://wns.windows.com/.default");
            var uri = new Uri($"https://login.microsoftonline.com/{Uri.EscapeDataString(credential.TenantId)}/oauth2/v2.0/token");
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.OAuth, HttpMethod.Post, uri,
                new Dictionary<string, string>(), Encoding.UTF8.GetBytes(form), "application/x-www-form-urlencoded"), ct);
            if (response.Status != 200)
                throw new InvalidOperationException($"WNS access token request failed (HTTP {response.Status}).");

            // An unreadable body leaves the token null and the check below throws the fixed-text error.
            var (token, expiresIn) = PushContent.ReadAccessToken(response.Body);
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("WNS access token response had no token.");

            _cached = new Cached(token, DateTime.UtcNow.AddSeconds(Math.Max(0, expiresIn - 300)), identity);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? Fresh(string identity) =>
        _cached is { } c && c.Identity == identity && DateTime.UtcNow < c.ValidUntilUtc ? c.Token : null;

    private static string Identity(WnsCredential credential) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential.TenantId + "|" + credential.ClientId + "|" + credential.ClientSecret)));

    public void Dispose() => _gate.Dispose();
}
