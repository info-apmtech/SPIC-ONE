using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Abstractions;

public sealed class NotificationRequest
{
    public List<string> UserIds { get; set; } = new();
    public List<string> EmailAddresses { get; set; } = new();
    public List<string> PhoneNumbers { get; set; } = new();
    public NotificationAudience? Audience { get; set; }
    public List<NotificationChannelKind> Channels { get; set; } = new();
    /// <summary>The spec's "Push" shorthand.</summary>
    public bool AllPushChannels { get; set; }
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public string? HtmlBody { get; set; }
    public string? Route { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? ReplyToEmail { get; set; }
    public string? ReplyToName { get; set; }
    public List<string> Cc { get; set; } = new();
    public List<NotificationAttachmentInput> Attachments { get; set; } = new();
    public WhatsAppTemplateInput? WhatsAppTemplate { get; set; }
    public bool AllowWhatsAppFreeText { get; set; }
    public string SourceModule { get; set; } = "";
    public string? SourceKey { get; set; }
    public NotificationPriority Priority { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public bool Sensitive { get; set; }
    public int? ClientId { get; set; }
}

public sealed record NotificationAudience(string? Role, int? HqId, string? Permission);

public sealed record NotificationAttachmentInput(string FileName, string ContentType, byte[] Content);

public sealed record WhatsAppTemplateInput(string TemplateName, string LanguageCode, List<string> BodyParameters);

public sealed record NotificationReceipt(IReadOnlyList<Guid> MessageIds, int Created, int Requeued, int AlreadyPresent);

public sealed record NotificationSendResult(Guid MessageId, bool Success, string? Error, string? ProviderGeneratedCode);

public interface INotificationService
{
    Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default);

    Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default);
}
