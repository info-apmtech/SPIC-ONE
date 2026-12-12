using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

/// <summary>
/// The outside send request (POST api/notifications/send). Mirrors the service's request, minus what an outside caller may never set:
/// Sensitive, ClientId and AllowWhatsAppFreeText (WhatsApp from outside always needs a template). Attachments travel as base64.
/// </summary>
public sealed class NotificationSendDto
{
    public List<string>? UserIds { get; set; }
    public List<string>? EmailAddresses { get; set; }
    public List<string>? PhoneNumbers { get; set; }
    public NotificationAudienceDto? Audience { get; set; }
    /// <summary>Channel names: Email, Sms, WhatsApp, Fcm, Apns, WebPush, Windows.</summary>
    public List<string>? Channels { get; set; }
    public bool AllPushChannels { get; set; }
    public string? Title { get; set; }
    public string? Body { get; set; }
    public string? HtmlBody { get; set; }
    public string? Route { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? ReplyToEmail { get; set; }
    public string? ReplyToName { get; set; }
    public List<string>? Cc { get; set; }
    public List<NotificationAttachmentDto>? Attachments { get; set; }
    public NotificationWhatsAppTemplateDto? WhatsAppTemplate { get; set; }
    /// <summary>Accepted for shape compatibility and ignored: the source module is always "ext:id:" + the client's id.</summary>
    public string? SourceModule { get; set; }
    public string? SourceKey { get; set; }
    public NotificationPriority Priority { get; set; }
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Send to the audience fixed on this API client; replaces any recipients in the body.</summary>
    public bool ToMyAudience { get; set; }
}

public sealed class NotificationAudienceDto
{
    public string? Role { get; set; }
    public int? HqId { get; set; }
    public string? Permission { get; set; }
}

public sealed class NotificationAttachmentDto
{
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public string? ContentBase64 { get; set; }
}

public sealed class NotificationWhatsAppTemplateDto
{
    public string? TemplateName { get; set; }
    public string? LanguageCode { get; set; }
    public List<string>? BodyParameters { get; set; }
}

public sealed class NotificationSendResponseDto
{
    public List<Guid> MessageIds { get; set; } = new();
    public int Created { get; set; }
    public int Requeued { get; set; }
    public int AlreadyPresent { get; set; }
}

public sealed class NotificationStatusDto
{
    public Guid Id { get; set; }
    public string Channel { get; set; } = "";
    public string Status { get; set; } = "";
    public int AttemptCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public string? ErrorCode { get; set; }
    /// <summary>A fixed, generic text chosen by status (null when the status is not an error); never the stored provider text.</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>An app registering its push token (POST api/notifications/devices). The owner is always the signed-in user, never a field here.</summary>
public sealed class RegisterDeviceDto
{
    /// <summary>Android, iOS, MacCatalyst, Web or Windows.</summary>
    public string Platform { get; set; } = "";
    /// <summary>FCM token, APNs token, web-push subscription JSON or WNS channel URI. Never returned by any endpoint.</summary>
    public string Token { get; set; } = "";
    public string? AppVersion { get; set; }
    public string? DeviceName { get; set; }
}

/// <summary>A registered device as shown back to its owner. Deliberately carries no token.</summary>
public sealed class DeviceDto
{
    public int Id { get; set; }
    public string Platform { get; set; } = "";
    public string? DeviceName { get; set; }
    public DateTime LastSeenAt { get; set; }
}
