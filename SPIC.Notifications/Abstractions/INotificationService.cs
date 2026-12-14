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
    /// <summary>Which address and number to read for <c>UserIds</c> and audience members. The default is the library's own rule.</summary>
    public NotificationContactRule ContactRule { get; set; } = NotificationContactRule.Default;
    /// <summary>How listed and looked-up phone numbers are normalised. The default is the Indian 10-digit rule.</summary>
    public NotificationPhoneFormat PhoneFormat { get; set; } = NotificationPhoneFormat.Indian;
    /// <summary>
    /// Email only, listed <c>EmailAddresses</c> only: one row and one message for all addresses (the first is the recipient, the
    /// others go on the To header). <see cref="ArgumentException"/> with <c>UserIds</c>, an <c>Audience</c>, no address or a non-Email channel.
    /// </summary>
    public bool EmailAsOneMessage { get; set; }
}

/// <summary>Where a user's email comes from: the Identity address, then (by default) the employee record's.</summary>
public enum NotificationEmailSource { IdentityThenEmployee = 0, IdentityOnly = 1 }

/// <summary>Where a user's phone comes from: the employee's official number, then (by default) the Identity phone.</summary>
public enum NotificationPhoneSource { OfficialThenIdentity = 0, OfficialOnly = 1 }

public sealed record NotificationContactRule(NotificationEmailSource Email, NotificationPhoneSource Phone)
{
    public static readonly NotificationContactRule Default = new(NotificationEmailSource.IdentityThenEmployee, NotificationPhoneSource.OfficialThenIdentity);
}

/// <summary>
/// Indian: 10 local digits (a leading 0 or the country code is removed), anything else is dropped.
/// International: the WhatsApp library's rule (8 to 15 digits, a 00 prefix removed, the default country code added to 10 digits).
/// </summary>
public enum NotificationPhoneFormat { Indian = 0, International = 1 }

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
