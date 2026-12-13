using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SPIC.Core.Entities;

namespace SPIC.Notifications.Channels.Push;

public sealed record WebPushSubscription(Uri Endpoint, byte[] P256dh, byte[] Auth);

/// <summary>Per-platform token checks, and the host allow-lists that keep a registered endpoint from pointing at an arbitrary server.</summary>
public static class PushTokenRules
{
    public static readonly string[] DefaultWebPushHosts =
        { "fcm.googleapis.com", "updates.push.services.mozilla.com", "push.services.mozilla.com", "web.push.apple.com", ".notify.windows.com" };

    public static readonly string[] DefaultWnsHostSuffixes = { ".notify.windows.com" };

    private static readonly Regex FcmToken = new(@"^[A-Za-z0-9:_\-]{1,4096}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>Apple says the device token length may vary: even-length hex, 64 to 200 characters.</summary>
    private static readonly Regex ApnsToken = new(@"^(?:[0-9a-fA-F]{2}){32,100}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Null when the token is acceptable for the platform, otherwise a short reason that never contains the token.</summary>
    public static string? Validate(NotificationDevicePlatform platform, string token,
        IReadOnlyCollection<string> webPushHosts, IReadOnlyCollection<string> wnsHostSuffixes)
    {
        if (string.IsNullOrEmpty(token)) return "The token is empty.";
        switch (platform)
        {
            case NotificationDevicePlatform.Android:
                return FcmToken.IsMatch(token) ? null : "Not a valid FCM token.";
            case NotificationDevicePlatform.iOS:
            case NotificationDevicePlatform.MacCatalyst:
                return ApnsToken.IsMatch(token) ? null : "Not a valid APNs token.";
            case NotificationDevicePlatform.Web:
            {
                var sub = ParseSubscription(token);
                if (sub == null) return "Not a valid web push subscription.";
                return HostAllowed(sub.Endpoint, webPushHosts) ? null : "The web push endpoint is not an allowed push service.";
            }
            case NotificationDevicePlatform.Windows:
            {
                if (!Uri.TryCreate(token, UriKind.Absolute, out var uri)) return "Not a valid WNS channel URI.";
                return HostAllowed(uri, wnsHostSuffixes) ? null : "The WNS channel URI is not an allowed host.";
            }
            default:
                return "Unknown platform.";
        }
    }

    /// <summary>https, default port, no user-info, and a host matching an entry: ".x.y" matches any subdomain of x.y, otherwise exact.</summary>
    public static bool HostAllowed(Uri uri, IReadOnlyCollection<string> entries)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        foreach (var raw in entries)
        {
            var entry = raw.Trim().ToLowerInvariant();
            if (entry.Length == 0) continue;
            if (entry[0] == '.') { if (host.Length > entry.Length && host.EndsWith(entry, StringComparison.Ordinal)) return true; }
            else if (host == entry) return true;
        }
        return false;
    }

    /// <summary>Reads <c>{"endpoint","keys":{"p256dh","auth"}}</c>; null unless the endpoint is an absolute URI, p256dh is 65 bytes starting 0x04 and auth is 16 bytes.</summary>
    public static WebPushSubscription? ParseSubscription(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            using var doc = JsonDocument.Parse(token);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("endpoint", out var ep) || ep.ValueKind != JsonValueKind.String) return null;
            if (!root.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Object) return null;
            if (!keys.TryGetProperty("p256dh", out var p) || p.ValueKind != JsonValueKind.String) return null;
            if (!keys.TryGetProperty("auth", out var a) || a.ValueKind != JsonValueKind.String) return null;
            if (!Uri.TryCreate(ep.GetString(), UriKind.Absolute, out var endpoint)) return null;
            var p256dh = PushContent.FromBase64Url(p.GetString()!);
            var auth = PushContent.FromBase64Url(a.GetString()!);
            if (p256dh.Length != 65 || p256dh[0] != 0x04 || auth.Length != 16) return null;
            if (!IsP256Point(p256dh)) return null;
            return new WebPushSubscription(endpoint, p256dh, auth);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>True when the 65 bytes (0x04, X, Y) are a point on the NIST P-256 curve.</summary>
    private static bool IsP256Point(byte[] point)
    {
        try
        {
            using var ecdh = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..65] },
            });
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or ArgumentException)
        {
            // Windows (CNG) reports an off-curve point as PlatformNotSupportedException, OpenSSL as CryptographicException.
            return false;
        }
    }
}
