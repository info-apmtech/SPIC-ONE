using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace SPIC.Core.IssueTracker;

/// <summary>
/// A self-hosted picture captcha for the public issue form. No state is kept when one is issued: the
/// token carries its own nonce and expiry, signed, plus a signature over the answer. The API records the
/// nonce when an answer is tried, so each captcha gets exactly one try.
/// The digits are drawn as line strokes into a PNG, so no font and no native graphics library is needed.
/// </summary>
public static class IssueCaptcha
{
    public const int Length = 5;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static string NewAnswer() =>
        RandomNumberGenerator.GetInt32(0, 100_000).ToString("D5", CultureInfo.InvariantCulture);

    /// <summary>nonce.expiry.signature(nonce, expiry).signature(nonce, expiry, answer)</summary>
    public static string CreateToken(string answer, DateTime nowUtc, string key)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var expiry = new DateTimeOffset(nowUtc + Lifetime, TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"{nonce}.{expiry}.{Sign(key, nonce, expiry, "")}.{Sign(key, nonce, expiry, answer)}";
    }

    /// <summary>True when this server issued the token and it has not expired (says nothing about the answer).</summary>
    public static bool TryRead(string? token, DateTime nowUtc, string key, out string nonce, out DateTime expiresUtc)
    {
        nonce = "";
        expiresUtc = default;
        var parts = token?.Split('.');
        if (parts is not { Length: 4 } || parts[0].Length != 32) return false;
        if (!Same(parts[2], Sign(key, parts[0], parts[1], ""))) return false;
        if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        expiresUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        nonce = parts[0];
        return expiresUtc > nowUtc;
    }

    /// <summary>Call only after <see cref="TryRead"/> succeeded and the nonce was recorded as used.</summary>
    public static bool AnswerMatches(string token, string? answer, string key)
    {
        var parts = token.Split('.');
        return parts.Length == 4 && Same(parts[3], Sign(key, parts[0], parts[1], answer?.Trim() ?? ""));
    }

    private static string Sign(string key, string nonce, string expiry, string answer) =>
        Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"issue-captcha|{nonce}|{expiry}|{answer}")));

    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    // ------------------------------------------------------------------ picture

    private const int Width = 180;
    private const int Height = 56;

    // Strokes of each digit on a 4 x 8 grid: "x,y x,y" point lists, ';' between separate strokes.
    private static readonly string[] Glyphs =
    {
        "1,0 3,0 4,2 4,6 3,8 1,8 0,6 0,2 1,0",
        "0,2 2,0 2,8;0,8 4,8",
        "0,2 1,0 3,0 4,2 4,3 0,8 4,8",
        "0,0 4,0 2,3 4,5 4,7 3,8 1,8 0,7",
        "3,8 3,0 0,5 4,5",
        "4,0 0,0 0,4 3,3 4,5 4,7 3,8 0,8",
        "3,0 1,1 0,4 0,7 1,8 3,8 4,6 3,4 0,5",
        "0,0 4,0 1,8",
        "1,0 3,0 4,2 3,4 1,4 0,2 1,0;1,4 0,6 1,8 3,8 4,6 3,4",
        "4,3 1,4 0,2 1,0 3,0 4,1 4,4 3,7 1,8"
    };

    /// <summary>An 8-bit greyscale PNG of the answer's digits, jittered, with noise lines and dots.</summary>
    public static byte[] Png(string answer)
    {
        var pixels = new byte[Width * Height];
        Array.Fill(pixels, (byte)244);

        for (var i = 0; i < 4; i++)
            Line(pixels, Rand(0, Width), Rand(0, Height), Rand(0, Width), Rand(0, Height), (byte)Rand(130, 185), 0);
        for (var i = 0; i < 350; i++)
            pixels[Rand(0, Height) * Width + Rand(0, Width)] = (byte)Rand(70, 180);

        var x = 12;
        foreach (var digit in answer)
        {
            var sx = Rand(50, 66) / 10.0;          // glyph width 4 units
            var sy = Rand(38, 48) / 10.0;          // glyph height 8 units
            var lean = Rand(-25, 26) / 100.0;
            var top = Rand(4, Height - (int)(8 * sy) - 3);
            var ink = (byte)Rand(20, 90);
            foreach (var stroke in Glyphs[digit - '0'].Split(';'))
            {
                var points = stroke.Split(' ').Select(p => p.Split(',')).Select(p =>
                {
                    double gx = int.Parse(p[0], CultureInfo.InvariantCulture), gy = int.Parse(p[1], CultureInfo.InvariantCulture);
                    return (X: (int)(x + gx * sx + (4 - gy) * lean * sx) + Rand(-1, 2), Y: (int)(top + gy * sy) + Rand(-1, 2));
                }).ToArray();
                for (var i = 1; i < points.Length; i++)
                    Line(pixels, points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y, ink, 1);
            }
            x += (int)(4 * sx) + Rand(8, 13);
        }

        return Encode(pixels);
    }

    private static int Rand(int min, int maxExclusive) => RandomNumberGenerator.GetInt32(min, maxExclusive);

    private static void Line(byte[] pixels, int x0, int y0, int x1, int y1, byte ink, int thickness)
    {
        var steps = Math.Max(1, Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)));
        for (var s = 0; s <= steps; s++)
        {
            var px = x0 + (x1 - x0) * s / steps;
            var py = y0 + (y1 - y0) * s / steps;
            for (var dy = 0; dy <= thickness; dy++)
                for (var dx = 0; dx <= thickness; dx++)
                    if (px + dx >= 0 && px + dx < Width && py + dy >= 0 && py + dy < Height)
                        pixels[(py + dy) * Width + px + dx] = ink;
        }
    }

    private static byte[] Encode(byte[] pixels)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8; // bit depth; colour type 0 = greyscale

        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            for (var y = 0; y < Height; y++)
            {
                zlib.WriteByte(0); // filter: none
                zlib.Write(pixels, y * Width, Width);
            }

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", data.ToArray());
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        var body = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type, body);
        data.CopyTo(body, 4);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        png.Write(body);
        var crc = 0xFFFFFFFFu;
        foreach (var b in body)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        png.Write(number);
    }
}
