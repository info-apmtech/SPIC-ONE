using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Fcm;

/// <summary>
/// Exchanges a signed service account JWT for an access token at Google's token endpoint (always the fixed URL: the key
/// file's <c>token_uri</c> is ignored so credentials are never posted elsewhere). Cached until five minutes before expiry;
/// one refresh at a time. The cache is keyed to the credential (client email and a SHA-256 of the key), so a changed
/// credential gets a new token at once. A non-200 throws a fixed-text <see cref="InvalidOperationException"/> with no response body.
/// </summary>
public sealed class GoogleServiceAccountTokenSource(IOptionsMonitor<FcmOptions> options, IPushTransport transport) : IFcmAccessTokenSource, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Cached(string Token, DateTime ValidUntilUtc, string Identity);
    private volatile Cached? _cached;

    public async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!options.CurrentValue.TryReadCredential(out var credential))
            throw new InvalidOperationException("FCM credential is missing or unreadable.");
        var identity = Identity(credential);
        if (!forceRefresh && Fresh(identity) is { } fast) return fast;
        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited (not after a forced refresh).
            if (!forceRefresh && Fresh(identity) is { } cached) return cached;

            var jwt = GoogleJwt.Create(credential.ClientEmail, credential.PrivateKeyPem, DateTime.UtcNow);
            var form = "grant_type=" + Uri.EscapeDataString("urn:ietf:params:oauth:grant-type:jwt-bearer") + "&assertion=" + Uri.EscapeDataString(jwt);
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.OAuth, HttpMethod.Post, new Uri(GoogleJwt.TokenEndpoint),
                new Dictionary<string, string>(), Encoding.UTF8.GetBytes(form), "application/x-www-form-urlencoded"), ct);
            if (response.Status != 200)
                throw new InvalidOperationException($"FCM access token request failed (HTTP {response.Status}).");

            // An unreadable body leaves the token null and the check below throws the fixed-text error.
            var (token, expiresIn) = PushContent.ReadAccessToken(response.Body);
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("FCM access token response had no token.");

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

    private static string Identity(FcmCredential credential) =>
        credential.ClientEmail + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential.PrivateKeyPem)));

    public void Dispose() => _gate.Dispose();
}
