using SPIC.Core.Entities;

namespace SPIC.Notifications.Abstractions;

public enum ChannelOutcome { Sent, RetryableFailure, PermanentFailure, InvalidRecipient, NotConfigured }

public sealed record ChannelSendResult(
    ChannelOutcome Outcome,
    string? ProviderMessageId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? ProviderGeneratedCode = null,
    TimeSpan? RetryAfter = null);

/// <param name="Recipient">The real address to send to. Normally equals <c>Message.Recipient</c>; differs for OTP rows whose stored recipient is masked.</param>
public sealed record NotificationDelivery(
    NotificationMessage Message,
    string Recipient,
    NotificationPayload Payload,
    IReadOnlyList<NotificationAttachment> Attachments,
    string? SecretText);

/// <summary>Serialised into <c>NotificationMessage.PayloadJson</c>.</summary>
public sealed class NotificationPayload
{
    public string? Route { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? ReplyToEmail { get; set; }
    public string? ReplyToName { get; set; }
    public List<string> Cc { get; set; } = new();
    /// <summary>Further To addresses of a one-message email (<c>EmailAsOneMessage</c>); the row recipient comes first.</summary>
    public List<string> AlsoTo { get; set; } = new();
    public WhatsAppTemplateInput? WhatsAppTemplate { get; set; }
    public bool AllowWhatsAppFreeText { get; set; }
}

public interface INotificationChannel
{
    NotificationChannelKind Kind { get; }
    bool IsConfigured { get; }
    /// <summary>True: Email and push (a repeat is harmless). False: WhatsApp and SMS (never resent after a crash).</summary>
    bool ResendAfterCrash { get; }
    Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct);
}
