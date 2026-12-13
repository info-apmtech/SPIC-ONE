using System.Globalization;
using System.Text;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Channels.Push;

public static class PushContent
{
    private const int MaxTitleChars = 200;
    private const string Ellipsis = "…";

    /// <summary>
    /// Title (at most 200 characters) and body whose UTF-8 bytes together fit <paramref name="maxBytes"/>. A body that does
    /// not fit is cut on a character boundary (never inside a surrogate pair) and ends with an ellipsis.
    /// </summary>
    public static (string Title, string Body) Fit(string title, string? body, int maxBytes)
    {
        title ??= "";
        if (title.Length > MaxTitleChars) title = CutChars(title, MaxTitleChars);
        body ??= "";
        var titleBytes = Encoding.UTF8.GetByteCount(title);
        var budget = Math.Max(0, maxBytes - titleBytes);
        if (Encoding.UTF8.GetByteCount(body) <= budget) return (title, body);

        var room = budget - Encoding.UTF8.GetByteCount(Ellipsis);
        if (room <= 0) return (title, "");
        var sb = new StringBuilder();
        var used = 0;
        var e = StringInfo.GetTextElementEnumerator(body);
        // Whole text elements (grapheme clusters) keep combining marks and emoji sequences together.
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            var n = Encoding.UTF8.GetByteCount(element);
            if (used + n > room) break;
            sb.Append(element);
            used += n;
        }
        return (title, sb.Append(Ellipsis).ToString());
    }

    private static string CutChars(string s, int max)
    {
        if (s.Length <= max) return s;
        var end = max;
        if (char.IsHighSurrogate(s[end - 1])) end--;
        return s[..end];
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
