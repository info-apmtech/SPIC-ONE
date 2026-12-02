using System.Text.Json.Serialization;

namespace SPIC.WhatsApp.Models;

// ---- Raw Meta webhook JSON (only the fields we read) -------------------------------------------

public sealed class WhatsAppWebhookPayload
{
    [JsonPropertyName("object")] public string? Object { get; set; }
    [JsonPropertyName("entry")] public List<WhatsAppWebhookEntry>? Entry { get; set; }
}

public sealed class WhatsAppWebhookEntry
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("changes")] public List<WhatsAppWebhookChange>? Changes { get; set; }
}

public sealed class WhatsAppWebhookChange
{
    [JsonPropertyName("field")] public string? Field { get; set; }
    [JsonPropertyName("value")] public WhatsAppWebhookValue? Value { get; set; }
}

public sealed class WhatsAppWebhookValue
{
    [JsonPropertyName("messages")] public List<WhatsAppWebhookMessage>? Messages { get; set; }
    [JsonPropertyName("statuses")] public List<WhatsAppWebhookStatus>? Statuses { get; set; }
}

public sealed class WhatsAppWebhookMessage
{
    [JsonPropertyName("from")] public string? From { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("timestamp")] public string? Timestamp { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("text")] public WhatsAppWebhookText? Text { get; set; }
}

public sealed class WhatsAppWebhookText
{
    [JsonPropertyName("body")] public string? Body { get; set; }
}

public sealed class WhatsAppWebhookStatus
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("timestamp")] public string? Timestamp { get; set; }
    [JsonPropertyName("recipient_id")] public string? RecipientId { get; set; }
    [JsonPropertyName("errors")] public List<WhatsAppWebhookError>? Errors { get; set; }
}

public sealed class WhatsAppWebhookError
{
    [JsonPropertyName("code")] public int? Code { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}

// ---- Parsed, app-friendly events ---------------------------------------------------------------

public sealed record WhatsAppIncomingMessage(
    string MessageId,
    string From,
    string MessageType,
    DateTimeOffset? Timestamp,
    string? TextBody,
    bool IsSupported);

public enum WhatsAppDeliveryState { Sent, Delivered, Read, Failed, Other }

public sealed record WhatsAppStatusUpdate(
    string MessageId,
    string? RecipientId,
    WhatsAppDeliveryState State,
    DateTimeOffset? Timestamp,
    int? ErrorCode,
    string? ErrorMessage);

public enum WhatsAppWebhookOutcome { Processed, InvalidSignature, MalformedPayload, EmptyPayload }

public sealed class WhatsAppWebhookResult
{
    public WhatsAppWebhookOutcome Outcome { get; init; }
    public List<WhatsAppIncomingMessage> Messages { get; init; } = new();
    public List<WhatsAppStatusUpdate> Statuses { get; init; } = new();
    public int DuplicatesSkipped { get; init; }
    public bool Accepted => Outcome is WhatsAppWebhookOutcome.Processed or WhatsAppWebhookOutcome.EmptyPayload;
}

public sealed record WhatsAppVerificationResult(bool Success, string? Challenge);
