using System.Security.Cryptography;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.WebPush;

/// <summary>The checked VAPID key pair. <see cref="ToString"/> never prints the private scalar.</summary>
public sealed record WebPushCredential(string Subject, string PublicKey, byte[] PublicPoint, byte[] PrivateScalar)
{
    public override string ToString() => $"WebPushCredential {{ Subject = {Subject}, PublicKey = {PublicKey}, PrivateKey = *** }}";
}

/// <summary>Web push settings (<c>Notifications:WebPush</c>). <see cref="PrivateKey"/> is a secret: environment variable only.</summary>
public sealed class WebPushOptions
{
    public const string SectionName = "Notifications:WebPush";

    /// <summary>The VAPID contact (RFC 8292 <c>sub</c>): a <c>mailto:</c> or <c>https:</c> URI.</summary>
    public string? Subject { get; set; }

    /// <summary>The VAPID public key: base64url of the 65-byte uncompressed P-256 point. Not secret; browsers need it to subscribe.</summary>
    public string? PublicKey { get; set; }

    /// <summary>The VAPID private key: base64url of the 32-byte P-256 scalar (secret).</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Extra push service hosts a subscription may point at (see <see cref="PushTokenRules.HostAllowed"/>), added to the built-in list.</summary>
    public List<string> AllowedEndpointHosts { get; set; } = new();

    /// <summary>The defaults plus the configured entries, trimmed, lower-case and distinct.</summary>
    public IReadOnlyCollection<string> EffectiveAllowedEndpointHosts =>
        PushTokenRules.DefaultWebPushHosts
            .Concat(AllowedEndpointHosts.Where(h => !string.IsNullOrWhiteSpace(h)))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

    /// <summary>
    /// False on a missing part, a Subject that is not mailto:/https:, keys of the wrong size, or a private key whose public
    /// point is not <see cref="PublicKey"/> (proved by signing and verifying). Never throws.
    /// </summary>
    public bool TryReadCredential(out WebPushCredential credential)
    {
        credential = null!;
        try
        {
            var subject = Subject?.Trim();
            var pub = PublicKey?.Trim();
            var priv = PrivateKey?.Trim();
            if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(pub) || string.IsNullOrEmpty(priv)) return false;
            if (!subject.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && !subject.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return false;
            if (subject.Length <= 7 || subject.Any(c => c < 0x20 || c > 0x7e)) return false;
            var point = PushContent.FromBase64Url(pub);
            var d = PushContent.FromBase64Url(priv);
            if (point.Length != 65 || point[0] != 0x04 || d.Length != 32) return false;

            var q = new ECPoint { X = point[1..33], Y = point[33..65] };
            using var signing = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = q });
            using var verifying = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = q });
            var probe = new byte[] { 1, 2, 3 };
            if (!verifying.VerifyData(probe, signing.SignData(probe, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256)) return false;

            credential = new WebPushCredential(subject, pub, point, d);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
