using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;

namespace SPIC.WhatsApp.Services;

/// <summary>
/// GET verification handshake and POST event processing for Meta WhatsApp webhooks.
/// No HTTP response handling and no database: the host controller maps results to status codes,
/// and persistence (if any) is done by an <see cref="IWhatsAppEventHandler"/>.
/// </summary>
public sealed class WhatsAppWebhookService : IWhatsAppWebhookService
{
    private const int MaxRememberedMessageIds = 10_000;
    private const string SignaturePrefix = "sha256=";

    private readonly IOptionsMonitor<WhatsAppOptions> _options;
    private readonly IWhatsAppEventHandler _handler;
    private readonly ILogger<WhatsAppWebhookService> _logger;

    // Meta retries deliveries, so remember recent message ids to skip duplicates. In-memory and
    // bounded: enough to absorb retries without introducing a table.
    private readonly ConcurrentDictionary<string, byte> _seen = new();
    private readonly ConcurrentQueue<string> _seenOrder = new();

    public WhatsAppWebhookService(
        IOptionsMonitor<WhatsAppOptions> options,
        IWhatsAppEventHandler handler,
        ILogger<WhatsAppWebhookService> logger)
    {
        _options = options;
        _handler = handler;
        _logger = logger;
    }

    public WhatsAppVerificationResult Verify(string? mode, string? verifyToken, string? challenge)
    {
        var configured = _options.CurrentValue.WebhookVerifyToken;

        if (string.Equals(mode, "subscribe", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(configured)
            && verifyToken != null
            && FixedTimeEquals(verifyToken, configured)
            && !string.IsNullOrWhiteSpace(challenge))
        {
            _logger.LogInformation("WhatsApp webhook verified successfully.");
            return new WhatsAppVerificationResult(true, challenge);
        }

        _logger.LogWarning("WhatsApp webhook verification failed.");
        return new WhatsAppVerificationResult(false, null);
    }

    public async Task<WhatsAppWebhookResult> ProcessAsync(string rawBody, string? signatureHeader, CancellationToken cancellationToken = default)
    {
        var appSecret = _options.CurrentValue.AppSecret;
        if (!string.IsNullOrWhiteSpace(appSecret) && !IsSignatureValid(rawBody ?? "", signatureHeader, appSecret))
        {
            _logger.LogWarning("WhatsApp webhook rejected: missing or invalid X-Hub-Signature-256.");
            return new WhatsAppWebhookResult { Outcome = WhatsAppWebhookOutcome.InvalidSignature };
        }

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            _logger.LogInformation("WhatsApp webhook received an empty body.");
            return new WhatsAppWebhookResult { Outcome = WhatsAppWebhookOutcome.EmptyPayload };
        }

        WhatsAppWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<WhatsAppWebhookPayload>(rawBody);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "WhatsApp webhook body is not valid JSON.");
            return new WhatsAppWebhookResult { Outcome = WhatsAppWebhookOutcome.MalformedPayload };
        }

        if (payload?.Entry == null)
        {
            _logger.LogInformation("WhatsApp webhook contained no entries.");
            return new WhatsAppWebhookResult { Outcome = WhatsAppWebhookOutcome.EmptyPayload };
        }

        var messages = new List<WhatsAppIncomingMessage>();
        var statuses = new List<WhatsAppStatusUpdate>();
        var duplicates = 0;

        foreach (var value in payload.Entry
                     .Where(e => e?.Changes != null).SelectMany(e => e.Changes!)
                     .Select(c => c?.Value).Where(v => v != null))
        {
            foreach (var m in value!.Messages ?? new())
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Id)) continue;
                if (!Remember(m.Id)) { duplicates++; continue; }

                var type = string.IsNullOrWhiteSpace(m.Type) ? "unknown" : m.Type!;
                var isText = string.Equals(type, "text", StringComparison.OrdinalIgnoreCase);
                if (!isText)
                    _logger.LogInformation("WhatsApp message {MessageId} has unsupported type {MessageType}; acknowledged without processing.", m.Id, type);
                messages.Add(new WhatsAppIncomingMessage(m.Id!, m.From ?? "", type, ParseTimestamp(m.Timestamp), isText ? m.Text?.Body : null, isText));
            }

            foreach (var s in value.Statuses ?? new())
            {
                if (s == null || string.IsNullOrWhiteSpace(s.Id)) continue;
                var error = s.Errors?.FirstOrDefault();
                statuses.Add(new WhatsAppStatusUpdate(
                    s.Id!, s.RecipientId, ParseState(s.Status), ParseTimestamp(s.Timestamp),
                    error?.Code, error?.Message ?? error?.Title));
            }
        }

        // A throwing handler is the host's bug: let it surface (the controller logs and returns 500
        // so Meta retries) instead of silently swallowing it.
        foreach (var m in messages.Where(x => x.IsSupported))
            await _handler.OnMessageReceivedAsync(m, cancellationToken).ConfigureAwait(false);
        foreach (var s in statuses)
            await _handler.OnStatusUpdatedAsync(s, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "WhatsApp webhook processed: {Messages} message(s), {Statuses} status update(s), {Duplicates} duplicate(s) skipped.",
            messages.Count, statuses.Count, duplicates);

        var outcome = messages.Count + statuses.Count + duplicates == 0 ? WhatsAppWebhookOutcome.EmptyPayload : WhatsAppWebhookOutcome.Processed;
        return new WhatsAppWebhookResult { Outcome = outcome, Messages = messages, Statuses = statuses, DuplicatesSkipped = duplicates };
    }

    /// <summary>HMAC-SHA256 of the raw body, hex, compared in constant time with the header value.</summary>
    public static bool IsSignatureValid(string rawBody, string? signatureHeader, string appSecret)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader)
            || !signatureHeader.StartsWith(SignaturePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var provided = signatureHeader.Substring(SignaturePrefix.Length).Trim();
        var expected = ComputeSignature(rawBody, appSecret);
        return FixedTimeEquals(provided.ToLowerInvariant(), expected);
    }

    public static string ComputeSignature(string rawBody, string appSecret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(appSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private bool Remember(string messageId)
    {
        if (!_seen.TryAdd(messageId, 0)) return false;
        _seenOrder.Enqueue(messageId);
        while (_seenOrder.Count > MaxRememberedMessageIds && _seenOrder.TryDequeue(out var old))
            _seen.TryRemove(old, out _);
        return true;
    }

    private static DateTimeOffset? ParseTimestamp(string? unixSeconds) =>
        long.TryParse(unixSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s)
            : null;

    private static WhatsAppDeliveryState ParseState(string? status) => status?.ToLowerInvariant() switch
    {
        "sent" => WhatsAppDeliveryState.Sent,
        "delivered" => WhatsAppDeliveryState.Delivered,
        "read" => WhatsAppDeliveryState.Read,
        "failed" => WhatsAppDeliveryState.Failed,
        _ => WhatsAppDeliveryState.Other
    };
}

/// <summary>Default handler: logs only. Replace it in the host to persist or react to events.</summary>
public sealed class LoggingWhatsAppEventHandler : IWhatsAppEventHandler
{
    private readonly ILogger<LoggingWhatsAppEventHandler> _logger;

    public LoggingWhatsAppEventHandler(ILogger<LoggingWhatsAppEventHandler> logger) => _logger = logger;

    public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken)
    {
        // Message text is user content: log ids and type only.
        _logger.LogInformation("WhatsApp message {MessageId} ({MessageType}) received.", message.MessageId, message.MessageType);
        return Task.CompletedTask;
    }

    public Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken)
    {
        if (status.State == WhatsAppDeliveryState.Failed)
            _logger.LogWarning("WhatsApp message {MessageId} delivery failed (code {ErrorCode}): {ErrorMessage}", status.MessageId, status.ErrorCode, status.ErrorMessage);
        else
            _logger.LogInformation("WhatsApp message {MessageId} is now {State}.", status.MessageId, status.State);
        return Task.CompletedTask;
    }
}
