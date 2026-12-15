using System.Security.Cryptography;
using System.Text;

namespace SPIC.Notifications.Channels.WebPush;

/// <summary>Web push message encryption: RFC 8291 key agreement with the RFC 8188 aes128gcm content coding, one record of 4096 bytes.</summary>
public static class WebPushEncryptor
{
    private const int RecordSize = 4096;
    private const int HeaderSize = 16 + 4 + 1 + 65;

    /// <summary>The most plaintext one record holds: record size minus header, tag and the delimiter byte.</summary>
    public const int MaxPlaintextBytes = RecordSize - HeaderSize - 16 - 1;

    /// <param name="uaPublic">The subscription's p256dh: 65-byte uncompressed point.</param>
    /// <param name="authSecret">The subscription's auth: 16 bytes.</param>
    /// <param name="senderKey">The application server key for this message; a fresh P-256 key when null (tests pass the RFC's).</param>
    /// <param name="salt">16 random bytes; fresh when null.</param>
    public static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret, ECDiffieHellman? senderKey = null, byte[]? salt = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(uaPublic);
        ArgumentNullException.ThrowIfNull(authSecret);
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04) throw new ArgumentException("The user agent key must be a 65-byte uncompressed P-256 point.", nameof(uaPublic));
        if (authSecret.Length != 16) throw new ArgumentException("The auth secret must be 16 bytes.", nameof(authSecret));
        if (plaintext.Length > MaxPlaintextBytes) throw new ArgumentException($"The plaintext is over {MaxPlaintextBytes} bytes.", nameof(plaintext));
        if (salt != null && salt.Length != 16) throw new ArgumentException("The salt must be 16 bytes.", nameof(salt));
        salt ??= RandomNumberGenerator.GetBytes(16);

        using var generated = senderKey == null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var sender = senderKey ?? generated!;
        var sp = sender.ExportParameters(false);
        var asPublic = new byte[65];
        asPublic[0] = 0x04;
        sp.Q.X!.CopyTo(asPublic, 1 + 32 - sp.Q.X!.Length);
        sp.Q.Y!.CopyTo(asPublic, 33 + 32 - sp.Q.Y!.Length);

        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] },
        });
        var ecdhSecret = sender.DeriveRawSecretAgreement(ua.PublicKey);

        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);
        var keyInfo = Combine(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        var padded = new byte[plaintext.Length + 1];
        plaintext.CopyTo(padded, 0);
        padded[^1] = 0x02; // last (and only) record
        var cipher = new byte[padded.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16)) aes.Encrypt(nonce, padded, cipher, tag);

        var output = new byte[HeaderSize + cipher.Length + tag.Length];
        salt.CopyTo(output, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(16, 4), RecordSize);
        output[20] = 65;
        asPublic.CopyTo(output, 21);
        cipher.CopyTo(output, HeaderSize);
        tag.CopyTo(output, HeaderSize + cipher.Length);
        return output;
    }

    private static byte[] Combine(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
