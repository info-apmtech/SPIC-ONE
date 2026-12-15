using System.Security.Cryptography;
using System.Text;

namespace SpicAPI.Notifications;

/// <summary>API keys for the outside notification door. Only the SHA-256 hash is ever stored; the plain key exists once, at creation.</summary>
public static class NotifyKeys
{
    public const string Scheme = "NotifyKey";
    public const string Header = "X-Notify-Key";
    public const string ClientIdClaim = "notify_client_id";
    private const string KeyPrefixText = "ntf_";

    /// <summary>A new key ("ntf_" + 32 random bytes, base64url), its SHA-256 hex hash, and its first 8 characters for display.</summary>
    public static (string Key, string Hash, string Prefix) Generate()
    {
        var key = KeyPrefixText + Base64Url(RandomNumberGenerator.GetBytes(32));
        return (key, Hash(key), key[..8]);
    }

    /// <summary>Lower-case hex SHA-256 of the key's UTF-8 bytes.</summary>
    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
