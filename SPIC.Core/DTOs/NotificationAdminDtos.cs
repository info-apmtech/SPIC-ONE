using System.Text.Json.Serialization;
using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

/// <summary>Filters of the administrator's message list (GET api/NotificationAdmin/messages). The list is a <see cref="PageResult{T}"/>.</summary>
public sealed class NotificationAdminQuery
{
    public NotificationStatus? Status { get; set; }
    public NotificationChannelKind? Channel { get; set; }
    public string? SourceModule { get; set; }
    public int? ClientId { get; set; }
    /// <summary>Inclusive.</summary>
    public DateTime? FromUtc { get; set; }
    /// <summary>Exclusive.</summary>
    public DateTime? ToUtc { get; set; }
    /// <summary>Case-insensitive contains on the stored recipient (masked for sensitive rows).</summary>
    public string? Recipient { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public class NotificationAdminMessageRowDto
{
    public Guid Id { get; set; }
    public NotificationChannelKind Channel { get; set; }
    public string Recipient { get; set; } = "";
    public string? TargetUserId { get; set; }
    public string Title { get; set; } = "";
    public string SourceModule { get; set; } = "";
    /// <summary>The API client's name, "Deleted client n", or null.</summary>
    public string? SourceLabel { get; set; }
    public NotificationStatus Status { get; set; }
    public bool Sensitive { get; set; }
    public int AttemptCount { get; set; }
    public int RequeueCount { get; set; }
    public string? ErrorCode { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    /// <summary>Names of NotificationAdminMessageAction values this row allows now.</summary>
    public List<string> Actions { get; set; } = new();
}

public sealed class NotificationAdminMessageDetailDto : NotificationAdminMessageRowDto
{
    public string? SourceKey { get; set; }
    public string? Body { get; set; }
    public string? HtmlBody { get; set; }
    public string? PayloadJson { get; set; }
    public int? ClientId { get; set; }
    public string? ClientName { get; set; }
    public int? DeviceId { get; set; }
    public string? DevicePlatform { get; set; }
    public string? DeviceName { get; set; }
    public string? TargetUserName { get; set; }
    public NotificationPriority Priority { get; set; }
    public string? ProviderMessageId { get; set; }
    /// <summary>Raw provider error text: shown to administrators only.</summary>
    public string? ErrorMessage { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public List<NotificationAdminAttachmentDto> Attachments { get; set; } = new();
    public List<NotificationAdminAuditDto> History { get; set; } = new();
}

public sealed class NotificationAdminAttachmentDto
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class NotificationAdminAuditDto
{
    public DateTime At { get; set; }
    public string UserName { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
}

public sealed class NotificationAdminCountDto
{
    public NotificationChannelKind Channel { get; set; }
    public NotificationStatus Status { get; set; }
    public int Count { get; set; }
}

public sealed class NotificationAdminActionRequest
{
    /// <summary>Required for "resend anyway" on an Unknown row: the recipient may get the message twice.</summary>
    public bool ConfirmDuplicate { get; set; }
}

/// <summary>How the controller maps an action result: 200 / 404 / 409 / 400.</summary>
public enum NotificationAdminOutcome { Ok, NotFound, Conflict, BadRequest }

public sealed class NotificationAdminActionResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public NotificationAdminMessageDetailDto? Row { get; set; }
    [JsonIgnore] public NotificationAdminOutcome Outcome { get; set; }
}
