namespace SPIC.WhatsApp.Models;

/// <summary>Outcome of a send. Never contains credentials.</summary>
public sealed class WhatsAppMessageResponse
{
    public bool Success { get; init; }

    /// <summary>The wamid returned by Meta.</summary>
    public string? MessageId { get; init; }

    public int? HttpStatusCode { get; init; }
    public int? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>The Meta fbtrace_id, useful when raising a support ticket.</summary>
    public string? TraceId { get; init; }

    /// <summary>True only when the connection to Meta never opened (DNS failure, TLS handshake failure, or connection refused), so
    /// nothing reached Meta and a retry cannot send twice. False for a timeout and for every other failure.</summary>
    public bool NotAttempted { get; init; }

    public static WhatsAppMessageResponse Ok(string? messageId, int status) =>
        new() { Success = true, MessageId = messageId, HttpStatusCode = status };

    public static WhatsAppMessageResponse Fail(string message, int? status = null, int? code = null, string? traceId = null) =>
        new() { Success = false, ErrorMessage = message, HttpStatusCode = status, ErrorCode = code, TraceId = traceId };
}
