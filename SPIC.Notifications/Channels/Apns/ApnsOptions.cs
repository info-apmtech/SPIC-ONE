using System.Security.Cryptography;

namespace SPIC.Notifications.Channels.Apns;

public sealed record ApnsCredential(string KeyId, string TeamId, string BundleId, string MacCatalystBundleId, string PrivateKeyPem)
{
    /// <summary>The generated ToString would print the private key.</summary>
    public override string ToString() => $"ApnsCredential {{ KeyId = {KeyId}, TeamId = {TeamId}, BundleId = {BundleId}, MacCatalystBundleId = {MacCatalystBundleId}, PrivateKey = *** }}";
}

/// <summary>Apple Push Notification service settings (<c>Notifications:Apns</c>). <see cref="PrivateKey"/> is a secret: environment variable only.</summary>
public sealed class ApnsOptions
{
    public const string SectionName = "Notifications:Apns";

    private const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>The 10-character key id of the .p8 key.</summary>
    public string? KeyId { get; set; }

    /// <summary>The 10-character Apple developer team id.</summary>
    public string? TeamId { get; set; }

    /// <summary>The iOS app's bundle id; sent as <c>apns-topic</c>.</summary>
    public string? BundleId { get; set; }

    /// <summary>The Mac Catalyst app's bundle id; defaults to <see cref="BundleId"/>.</summary>
    public string? MacCatalystBundleId { get; set; }

    /// <summary>The .p8 file's PEM text (secret).</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Send to the sandbox host (development builds) instead of production.</summary>
    public bool UseSandbox { get; set; }

    /// <summary>False on any missing part or a key that is not a P-256 EC key; never throws.</summary>
    public bool TryReadCredential(out ApnsCredential credential)
    {
        credential = null!;
        try
        {
            var keyId = KeyId?.Trim();
            var teamId = TeamId?.Trim();
            var bundle = BundleId?.Trim();
            var mac = string.IsNullOrWhiteSpace(MacCatalystBundleId) ? bundle : MacCatalystBundleId.Trim();
            var pem = PrivateKey;
            if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(bundle)
                || string.IsNullOrWhiteSpace(mac) || string.IsNullOrWhiteSpace(pem)) return false;
            // The bundle id goes into a header: keep it to what a bundle id allows.
            if (!IsBundleId(bundle) || !IsBundleId(mac)) return false;
            // An environment variable often carries the PEM on one line with literal "\n".
            if (!pem.Contains('\n') && pem.Contains("\\n", StringComparison.Ordinal)) pem = pem.Replace("\\n", "\n", StringComparison.Ordinal);
            if (!IsP256(pem)) return false;
            credential = new ApnsCredential(keyId, teamId, bundle, mac, pem);
            return true;
        }
        catch (Exception)
        {
            // Anything at all: not configured. IsConfigured must never throw.
            return false;
        }
    }

    private static bool IsBundleId(string s) => s.Length <= 155 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');

    private static bool IsP256(string pem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(pem);
        var oid = key.ExportParameters(false).Curve.Oid;
        return key.KeySize == 256 && (oid.Value == P256Oid || string.Equals(oid.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase)
            || string.Equals(oid.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase));
    }
}
