using System.Globalization;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Components.NotificationAdmin;

/// <summary>Labels, tones and formatting shared by the notification admin screen. API times are UTC and show in the device's local time.</summary>
public static class NaText
{
    /// <summary>Order of the summary strip.</summary>
    public static readonly NotificationStatus[] StatusOrder =
    {
        NotificationStatus.Unknown, NotificationStatus.Failed, NotificationStatus.Queued, NotificationStatus.Sending,
        NotificationStatus.Sent, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.NotSent,
        NotificationStatus.Skipped, NotificationStatus.Expired
    };

    public static readonly NotificationChannelKind[] Channels = Enum.GetValues<NotificationChannelKind>();

    public static readonly NotificationDevicePlatform[] Platforms = Enum.GetValues<NotificationDevicePlatform>();

    public static string Status(NotificationStatus s) => s switch
    {
        NotificationStatus.NotSent => "Not sent",
        _ => s.ToString()
    };

    public static string StatusTone(NotificationStatus s) => s switch
    {
        NotificationStatus.Queued => "grey",
        NotificationStatus.Sending => "blue",
        NotificationStatus.Sent => "teal",
        NotificationStatus.Delivered => "green",
        NotificationStatus.Read => "green",
        NotificationStatus.Failed => "red",
        NotificationStatus.NotSent => "orange",
        NotificationStatus.Skipped => "grey",
        NotificationStatus.Expired => "grey",
        NotificationStatus.Unknown => "yellow",
        _ => "grey"
    };

    public static string Channel(NotificationChannelKind c) => c switch
    {
        NotificationChannelKind.Email => "Email",
        NotificationChannelKind.Sms => "SMS",
        NotificationChannelKind.WhatsApp => "WhatsApp",
        NotificationChannelKind.Fcm => "Android push (FCM)",
        NotificationChannelKind.Apns => "Apple push (APNs)",
        NotificationChannelKind.WebPush => "Web push",
        NotificationChannelKind.Windows => "Windows push",
        _ => c.ToString()
    };

    public static string ChannelShort(NotificationChannelKind c) => c switch
    {
        NotificationChannelKind.Fcm => "FCM",
        NotificationChannelKind.Apns => "APNs",
        NotificationChannelKind.WebPush => "Web push",
        NotificationChannelKind.Windows => "Windows",
        _ => Channel(c)
    };

    public static string ChannelIcon(NotificationChannelKind c) => c switch
    {
        NotificationChannelKind.Email => "bi-envelope",
        NotificationChannelKind.Sms => "bi-chat-dots",
        NotificationChannelKind.WhatsApp => "bi-whatsapp",
        NotificationChannelKind.Fcm => "bi-android2",
        NotificationChannelKind.Apns => "bi-apple",
        NotificationChannelKind.WebPush => "bi-globe2",
        NotificationChannelKind.Windows => "bi-windows",
        _ => "bi-bell"
    };

    public static string Platform(NotificationDevicePlatform p) => p switch
    {
        NotificationDevicePlatform.MacCatalyst => "Mac",
        NotificationDevicePlatform.iOS => "iOS",
        _ => p.ToString()
    };

    /// <summary>Health state text from the API to a pill tone.</summary>
    public static string HealthTone(string? state) => state switch
    {
        "Ready" => "green",
        "Switched off" => "grey",
        "Not configured" => "orange",
        "Not installed" => "grey",
        _ => "grey"
    };

    public static string Priority(NotificationPriority p) => p == NotificationPriority.High ? "High" : "Normal";

    // ---- times -----------------------------------------------------------------------------------------------------

    public static DateTime ToLocal(DateTime utc) =>
        (utc.Kind == DateTimeKind.Local ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToLocalTime();

    public static string Stamp(DateTime utc) => ToLocal(utc).ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture);
    public static string Stamp(DateTime? utc) => utc is { } v ? Stamp(v) : "–";

    /// <summary>"just now", "5 min ago", "3 h ago", "2 days ago", then the date.</summary>
    public static string Ago(DateTime utc)
    {
        var at = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var span = DateTime.UtcNow - at;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} min ago";
        if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours} h ago";
        if (span < TimeSpan.FromDays(7)) return (int)span.TotalDays == 1 ? "1 day ago" : $"{(int)span.TotalDays} days ago";
        return ToLocal(at).ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
    }

    public static string Ago(DateTime? utc) => utc is { } v ? Ago(v) : "never";

    /// <summary>Start of the chosen local day, as UTC (inclusive "from").</summary>
    public static DateTime? DayStartUtc(DateOnly? day) =>
        day is { } d ? new DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Local).ToUniversalTime() : null;

    /// <summary>Start of the NEXT local day, as UTC (exclusive "to"), so the whole chosen day is included.</summary>
    public static DateTime? NextDayStartUtc(DateOnly? day) =>
        day is { } d ? new DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Local).AddDays(1).ToUniversalTime() : null;

    public static DateOnly? ParseDay(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static string Num(int n) => n.ToString("N0", CultureInfo.GetCultureInfo("en-IN"));

    public static string Dash(string? s) => string.IsNullOrWhiteSpace(s) ? "–" : s;

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB"
    };

    public const string SensitiveSentence = "Sensitive message: content is not stored and it cannot be resent.";

    public const string DuplicateWarning =
        "This message may already have reached the recipient. Sending it again can deliver it twice. Send it again anyway?";
}
