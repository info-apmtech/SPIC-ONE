namespace SPIC.Core.Entities;

public enum NotificationChannelKind { Email = 1, Sms = 2, WhatsApp = 3, Fcm = 4, Apns = 5, WebPush = 6, Windows = 7 }

public enum NotificationStatus { Queued = 0, Sending = 1, Sent = 2, Delivered = 3, Read = 4, Failed = 5, NotSent = 6, Skipped = 7, Expired = 8, Unknown = 9 }

public enum NotificationPriority { Normal = 0, High = 1 }

public enum NotificationDevicePlatform { Android = 1, iOS = 2, MacCatalyst = 3, Web = 4, Windows = 5 }

[Flags]
public enum NotificationChannelFlags { None = 0, Email = 1, Sms = 2, WhatsApp = 4, Fcm = 8, Apns = 16, WebPush = 32, Windows = 64 }

/// <summary>One row per recipient per channel per device: the unit of delivery, retry and status (the outbox and the log).</summary>
public class NotificationMessage
{
    public Guid Id { get; set; }
    public NotificationChannelKind Channel { get; set; }
    /// <summary>Email address, E.164 phone, or device id.</summary>
    public string Recipient { get; set; } = "";
    public string? TargetUserId { get; set; }
    public int? DeviceId { get; set; }
    public string Title { get; set; } = "";
    /// <summary>Null when <see cref="Sensitive"/>.</summary>
    public string? Body { get; set; }
    public string? HtmlBody { get; set; }
    /// <summary>Route, data, reply-to, cc, WhatsApp template and parameters (jsonb).</summary>
    public string? PayloadJson { get; set; }
    public string SourceModule { get; set; } = "";
    public string? SourceKey { get; set; }
    public int? ClientId { get; set; }
    public NotificationStatus Status { get; set; }
    public NotificationPriority Priority { get; set; }
    public bool Sensitive { get; set; }
    public int AttemptCount { get; set; }
    /// <summary>Times the row was put back by a repeat enqueue or an admin resend.</summary>
    public int RequeueCount { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? LockedUntil { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public List<NotificationAttachment> Attachments { get; set; } = new();
}

public class NotificationAttachment
{
    public int Id { get; set; }
    public Guid MessageId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Content { get; set; } = Array.Empty<byte>();
}

public class NotificationDevice
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public NotificationDevicePlatform Platform { get; set; }
    /// <summary>FCM token, APNs token, web-push subscription JSON, or WNS channel URI.</summary>
    public string Token { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string? AppVersion { get; set; }
    public string? DeviceName { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public DateTime? DeactivatedAt { get; set; }
    public string? DeactivatedReason { get; set; }
}

public class NotificationApiClient
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string KeyHash { get; set; } = "";
    /// <summary>First 8 characters of the key, for display.</summary>
    public string KeyPrefix { get; set; } = "";
    public NotificationChannelFlags AllowedChannels { get; set; }
    public bool AllowUserTargeting { get; set; }
    public string? FixedAudienceRole { get; set; }
    public string? FixedAudiencePermission { get; set; }
    public int RateLimitPerMinute { get; set; } = 60;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>One row per administrator action on the notification service (message resend / cancel, client and device changes). Kept indefinitely.</summary>
public class NotificationAdminAction
{
    public long Id { get; set; }
    /// <summary>UTC.</summary>
    public DateTime At { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    /// <summary>One of NotificationAdminActionNames.</summary>
    public string Action { get; set; } = "";
    /// <summary>"Message" | "Client" | "Device".</summary>
    public string TargetType { get; set; } = "";
    /// <summary>Guid "D" or an int as text. No foreign key: the row survives retention and deletes.</summary>
    public string TargetId { get; set; } = "";
    /// <summary>For example "Failed -> Queued; expiry cleared".</summary>
    public string? Detail { get; set; }
}
