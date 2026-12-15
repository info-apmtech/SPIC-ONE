using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Apns;

/// <summary>
/// The ES256 provider token APNs asks for. Apple wants it refreshed no more often than every 20 minutes and no less often
/// than every 60, so one token is reused for 40 minutes. The token and its issue time live in one immutable record swapped
/// in a single assignment, so concurrent senders never see a half-updated pair; minting happens under a lock, so senders
/// that reach the refresh moment together get one new token, not one each.
/// </summary>
public sealed class ApnsTokenSigner
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(40);
    private static readonly TimeSpan MinRefresh = TimeSpan.FromMinutes(20);

    private sealed record Cached(string Token, DateTime IssuedAtUtc, string Identity);

    private readonly object _mint = new();
    private volatile Cached? _cached;

    /// <param name="forceNew">The provider rejected the token: issue a new one, but only if the cached one is at least 20 minutes old.</param>
    /// <exception cref="InvalidOperationException">The options do not hold a usable key (the channel checks this first).</exception>
    public string GetToken(ApnsOptions options, DateTime nowUtc, bool forceNew)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.TryReadCredential(out var credential))
            throw new InvalidOperationException("APNs is not configured.");

        var identity = credential.KeyId + "|" + credential.TeamId + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential.PrivateKeyPem)));
        var seen = _cached;
        if (Usable(seen, identity, nowUtc, forceNew)) return seen!.Token;

        lock (_mint)
        {
            var current = _cached;
            // Another sender minted for this credential while this one waited: use that token (it is brand new).
            if (current != null && !ReferenceEquals(current, seen) && current.Identity == identity) return current.Token;
            if (Usable(current, identity, nowUtc, forceNew)) return current!.Token;

            var token = Create(credential, nowUtc);
            _cached = new Cached(token, nowUtc, identity);
            return token;
        }
    }

    private static bool Usable(Cached? cached, string identity, DateTime nowUtc, bool forceNew)
    {
        if (cached == null || cached.Identity != identity) return false;
        var age = nowUtc - cached.IssuedAtUtc;
        return age >= TimeSpan.Zero && age < Lifetime && !(forceNew && age >= MinRefresh);
    }

    private static string Create(ApnsCredential credential, DateTime nowUtc)
    {
        var iat = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = credential.KeyId });
        var claims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["iss"] = credential.TeamId, ["iat"] = iat });
        var signingInput = PushContent.Base64Url(header) + "." + PushContent.Base64Url(claims);
        using var key = ECDsa.Create();
        key.ImportFromPem(credential.PrivateKeyPem);
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + PushContent.Base64Url(signature);
    }
}
