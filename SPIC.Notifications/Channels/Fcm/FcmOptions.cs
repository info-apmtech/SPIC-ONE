using System.Security.Cryptography;
using System.Text.Json;

namespace SPIC.Notifications.Channels.Fcm;

public sealed record FcmCredential(string ProjectId, string ClientEmail, string PrivateKeyPem)
{
    /// <summary>The generated ToString would print the private key.</summary>
    public override string ToString() => $"FcmCredential {{ ProjectId = {ProjectId}, ClientEmail = {ClientEmail}, PrivateKey = *** }}";
}

/// <summary>Firebase Cloud Messaging settings (<c>Notifications:Fcm</c>). <see cref="ServiceAccountJson"/> is a secret: environment variable only.</summary>
public sealed class FcmOptions
{
    public const string SectionName = "Notifications:Fcm";

    /// <summary>Firebase project id. Falls back to <c>project_id</c> in the service account JSON.</summary>
    public string? ProjectId { get; set; }

    /// <summary>The service account key file's contents (secret).</summary>
    public string? ServiceAccountJson { get; set; }

    /// <summary>Path to the service account key file, used when <see cref="ServiceAccountJson"/> is empty.</summary>
    public string? ServiceAccountFile { get; set; }

    /// <summary>False on any missing or unparsable part; never throws.</summary>
    public bool TryReadCredential(out FcmCredential credential)
    {
        credential = null!;
        try
        {
            var json = ServiceAccountJson;
            if (string.IsNullOrWhiteSpace(json) && !string.IsNullOrWhiteSpace(ServiceAccountFile) && File.Exists(ServiceAccountFile))
                json = File.ReadAllText(ServiceAccountFile);
            if (string.IsNullOrWhiteSpace(json)) return false;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var email = Str(root, "client_email");
            var key = Str(root, "private_key");
            var project = !string.IsNullOrWhiteSpace(ProjectId) ? ProjectId.Trim() : Str(root, "project_id");
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(project)) return false;
            // The project id goes into a URL path: keep it to what Firebase allows.
            if (!project.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')) return false;
            using (var rsa = RSA.Create()) rsa.ImportFromPem(key); // a garbage key means not configured
            credential = new FcmCredential(project, email, key);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
