using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.WebPush;

/// <summary>
/// The VAPID <c>Authorization</c> header (RFC 8292): an ES256 JWT for the push service's origin. A token is valid 12 hours and
/// reused per origin while more than an hour of validity remains. Each cache entry is one immutable record, replaced whole.
/// </summary>
public sealed class VapidSigner
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan MinRemaining = TimeSpan.FromHours(1);

    private sealed record Cached(string Header, DateTime ExpiresUtc, string Identity);

    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);

    /// <exception cref="InvalidOperationException">The options do not hold a usable key (the channel checks this first).</exception>
    public string GetAuthorization(Uri endpoint, WebPushOptions options, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.TryReadCredential(out var credential))
            throw new InvalidOperationException("Web push is not configured.");

        var audience = endpoint.Scheme + "://" + endpoint.IdnHost.ToLowerInvariant() + (endpoint.IsDefaultPort ? "" : ":" + endpoint.Port);
        var identity = credential.Subject + "|" + credential.PublicKey + "|" + Convert.ToHexString(SHA256.HashData(credential.PrivateScalar));
        if (_cache.TryGetValue(audience, out var cached) && cached.Identity == identity
            && cached.ExpiresUtc - nowUtc > MinRemaining && cached.ExpiresUtc - nowUtc <= Lifetime)
            return cached.Header;

        var expires = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) + Lifetime;
        var header = "vapid t=" + Create(credential, audience, expires) + ", k=" + credential.PublicKey;
        _cache[audience] = new Cached(header, expires, identity);
        return header;
    }

    private static string Create(WebPushCredential credential, string audience, DateTime expiresUtc)
    {
        var exp = new DateTimeOffset(expiresUtc).ToUnixTimeSeconds();
        var head = Encoding.ASCII.GetBytes("{\"typ\":\"JWT\",\"alg\":\"ES256\"}");
        var claims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["aud"] = audience, ["exp"] = exp, ["sub"] = credential.Subject });
        var signingInput = PushContent.Base64Url(head) + "." + PushContent.Base64Url(claims);
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = credential.PrivateScalar,
            Q = new ECPoint { X = credential.PublicPoint[1..33], Y = credential.PublicPoint[33..65] },
        });
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + PushContent.Base64Url(signature);
    }
}
