using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Fcm;

/// <summary>
/// Exchanges a signed service account JWT for an access token at Google's token endpoint (always the fixed URL: the key
/// file's <c>token_uri</c> is ignored so credentials are never posted elsewhere). Cached until five minutes before expiry;
/// one refresh at a time. A non-200 throws a fixed-text <see cref="InvalidOperationException"/> with no response body.
/// </summary>
public sealed class GoogleServiceAccountTokenSource(IOptionsMonitor<FcmOptions> options, IPushTransport transport) : IFcmAccessTokenSource, IDisposable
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
            // Another caller may have refreshed while this one waited (not after a forced refresh).
            if (!forceRefresh && Fresh() is { } cached) return cached;
            if (!options.CurrentValue.TryReadCredential(out var credential))
                throw new InvalidOperationException("FCM credential is missing or unreadable.");

            var jwt = GoogleJwt.Create(credential.ClientEmail, credential.PrivateKeyPem, DateTime.UtcNow);
            var form = "grant_type=" + Uri.EscapeDataString("urn:ietf:params:oauth:grant-type:jwt-bearer") + "&assertion=" + Uri.EscapeDataString(jwt);
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.OAuth, HttpMethod.Post, new Uri(GoogleJwt.TokenEndpoint),
                new Dictionary<string, string>(), Encoding.UTF8.GetBytes(form), "application/x-www-form-urlencoded"), ct);
            if (response.Status != 200)
                throw new InvalidOperationException($"FCM access token request failed (HTTP {response.Status}).");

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
                throw new InvalidOperationException("FCM access token response had no token.");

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
