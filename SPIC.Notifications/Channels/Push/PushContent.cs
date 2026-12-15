using System.Globalization;
using System.Text;
using System.Text.Json;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Channels.Push;

public static class PushContent
{
    private const int MaxTitleChars = 200;
    private const string Ellipsis = "…";

    /// <summary>
    /// Title (at most 200 characters) and body whose UTF-8 bytes together fit <paramref name="maxBytes"/>. A title that alone
    /// does not fit is cut (ending with an ellipsis) so its bytes are within <paramref name="maxBytes"/>, and the body then
    /// takes what remains. Cuts are on text-element boundaries (never inside a surrogate pair or a combining sequence).
    /// </summary>
    public static (string Title, string Body) Fit(string title, string? body, int maxBytes)
    {
        title ??= "";
        if (title.Length > MaxTitleChars) title = CutElements(title, int.MaxValue, MaxTitleChars, "");
        body ??= "";
        if (Encoding.UTF8.GetByteCount(title) > maxBytes) title = CutElements(title, maxBytes, int.MaxValue, Ellipsis);
        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(title));
        if (Encoding.UTF8.GetByteCount(body) <= budget) return (title, body);
        return (title, CutElements(body, budget, int.MaxValue, Ellipsis));
    }

    /// <summary>Whole text elements of <paramref name="s"/> within <paramref name="maxChars"/> UTF-16 units, then <paramref name="suffix"/>, all within <paramref name="maxBytes"/> UTF-8 bytes; empty when even the suffix does not fit.</summary>
    private static string CutElements(string s, int maxBytes, int maxChars, string suffix)
    {
        var room = maxBytes == int.MaxValue ? int.MaxValue : maxBytes - Encoding.UTF8.GetByteCount(suffix);
        if (room < 0) return "";
        var sb = new StringBuilder();
        var used = 0;
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            var n = Encoding.UTF8.GetByteCount(element);
            if (used + n > room || sb.Length + element.Length > maxChars) break;
            sb.Append(element);
            used += n;
        }
        return sb.Append(suffix).ToString();
    }

    public static string CollapseId(Guid id) => id.ToString("N");

    public static string ShortTag(Guid id) => CollapseId(id)[..16];

    /// <summary>Seconds the provider may hold the push: until <paramref name="expiresAt"/> (at least 0), else the default, at most <paramref name="maxSeconds"/>.</summary>
    public static int TtlSeconds(DateTime? expiresAt, int defaultHours, DateTime nowUtc, int maxSeconds)
    {
        long seconds = expiresAt is { } e ? (long)Math.Max(0, (e - nowUtc).TotalSeconds) : (long)defaultHours * 3600;
        return (int)Math.Min(seconds, maxSeconds);
    }

    /// <summary>The Retry-After header as a delay: delta-seconds or an HTTP date. Null when absent or unreadable.</summary>
    public static TimeSpan? ParseRetryAfter(PushHttpResponse r, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!r.Headers.TryGetValue("Retry-After", out var v) || string.IsNullOrWhiteSpace(v)) return null;
        v = v.Trim();
        if (long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var secs))
            return TimeSpan.FromSeconds(Math.Min(secs, 365L * 24 * 3600));
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            return date.UtcDateTime > nowUtc ? date.UtcDateTime - nowUtc : TimeSpan.Zero;
        return null;
    }

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    /// <summary>
    /// An OAuth token response's <c>access_token</c> and <c>expires_in</c> (a JSON number or a numeric string; 3600 when
    /// absent or unreadable). Token null when the body is not a JSON object or has no string token. Never throws.
    /// </summary>
    internal static (string? Token, int ExpiresIn) ReadAccessToken(string? body)
    {
        const int DefaultExpiresIn = 3600;
        if (string.IsNullOrEmpty(body)) return (null, DefaultExpiresIn);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, DefaultExpiresIn);
            var token = root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var expiresIn = DefaultExpiresIn;
            if (root.TryGetProperty("expires_in", out var e))
            {
                if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n)) expiresIn = n;
                else if (e.ValueKind == JsonValueKind.String
                         && int.TryParse(e.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var sn)) expiresIn = sn;
            }
            return (token, expiresIn);
        }
        catch (JsonException)
        {
            return (null, DefaultExpiresIn);
        }
    }

    /// <summary>The payload's Data, plus <c>route</c> when set and <c>notificationId</c> (the message id, "D" format).</summary>
    public static IReadOnlyDictionary<string, string> DataWithRoute(NotificationDelivery d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var data = new Dictionary<string, string>();
        if (d.Payload.Data != null) foreach (var (k, v) in d.Payload.Data) data[k] = v;
        if (!string.IsNullOrEmpty(d.Payload.Route)) data["route"] = d.Payload.Route;
        data["notificationId"] = d.Message.Id.ToString("D");
        return data;
    }
}
