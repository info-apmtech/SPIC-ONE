using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Fcm;

/// <summary>The RS256 JWT a Google service account exchanges for an access token.</summary>
public static class GoogleJwt
{
    public const string Scope = "https://www.googleapis.com/auth/firebase.messaging";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    public static string Create(string clientEmail, string privateKeyPem, DateTime nowUtc)
    {
        var iat = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["alg"] = "RS256", ["typ"] = "JWT" });
        var claims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = clientEmail, ["scope"] = Scope, ["aud"] = TokenEndpoint, ["iat"] = iat, ["exp"] = iat + 3600,
        });
        var signingInput = PushContent.Base64Url(header) + "." + PushContent.Base64Url(claims);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + PushContent.Base64Url(signature);
    }
}
