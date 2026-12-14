using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;

namespace SPIC.Notifications.Channels.WhatsApp;

/// <summary>
/// Sends through <see cref="IWhatsAppService"/> (scoped, so a scope is created per send; this class is a singleton).
/// Template when the payload has one, free text only when the payload allows it. Never resent after a crash.
/// </summary>
public sealed class WhatsAppChannel : INotificationChannel
{
    public const string NotAttemptedCode = "NotAttempted";

    // Meta Cloud API error codes, checked against Meta's error-code page on 2026-12-14.
    //   InvalidRecipient : 131026 message undeliverable (recipient not on WhatsApp or cannot receive),
    //                      131021 recipient cannot be the sender.
    //   Retryable        : a clear provider answer only: HTTP 429, and codes (checked first, whatever the HTTP status):
    //                      130429 throughput (rate) limit reached, 131056 too many messages to the same recipient pair,
    //                      131000 generic error, 133004 server temporarily unavailable,
    //                      131016 service unavailable, 2 API service temporarily down, 4 too many API calls,
    //                      80007 rate limit on the WhatsApp Business account.
    //                      131048 (spam rate limit) is NOT retryable: Meta gives no retry advice, it is a quality restriction.
    //                      131049 (ecosystem engagement) is NOT retryable: Meta says wait at least 24 hours, our schedule is faster.
    //   Not attempted    : the connection never opened: DNS failure, TLS handshake failure or connection refused (response.NotAttempted), or the sender could not be created:
    //                      nothing was sent, so it is retryable with code NotAttempted.
    //   No clear answer  : no HTTP status (timeout, network) or HTTP >= 500 without one of those codes: thrown, so the
    //                      row becomes Unknown and is never resent (the same rule as SMS).
    //   Permanent        : every other 4xx, including template errors 132000, 132001, 132005, 132007, 132012, 132015, 132016.
    private static readonly HashSet<int> InvalidRecipientCodes = new() { 131026, 131021 };
    private static readonly HashSet<int> RetryableCodes = new() { 130429, 131056, 131000, 133004, 131016, 2, 4, 80007 };

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<WhatsAppOptions> _options;
    private readonly ILogger<WhatsAppChannel> _logger;

    public WhatsAppChannel(IServiceScopeFactory scopes, IOptionsMonitor<WhatsAppOptions> options, ILogger<WhatsAppChannel> logger)
    {
        _scopes = scopes;
        _options = options;
        _logger = logger;
    }

    public NotificationChannelKind Kind => NotificationChannelKind.WhatsApp;
    public bool IsConfigured => _options.CurrentValue.CanSend;
    public bool ResendAfterCrash => false;

    public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        // The channel's own input guards run before the service, so a bad input is never retried and never sent.
        var to = (delivery.Recipient ?? "").Trim();
        if (!IsPlausibleNumber(to))
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "InvalidRecipient", ErrorMessage: "Recipient is not a valid phone number");

        var template = delivery.Payload.WhatsAppTemplate;
        if (template == null && !delivery.Payload.AllowWhatsAppFreeText)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "NoTemplate", ErrorMessage: "WhatsApp template required");
        if (template != null && string.IsNullOrWhiteSpace(template.TemplateName))
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "NoTemplate", ErrorMessage: "WhatsApp template name is empty");
        if (template == null && string.IsNullOrWhiteSpace(delivery.Message.Body))
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "NoBody", ErrorMessage: "WhatsApp message body is empty");

        // Creating the scope and resolving the service happen before any call, so a failure here means nothing was sent.
        IServiceScope scope;
        IWhatsAppService whatsApp;
        try
        {
            scope = _scopes.CreateScope();
            try
            {
                whatsApp = scope.ServiceProvider.GetRequiredService<IWhatsAppService>();
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("WhatsApp send for message {MessageId} could not create the sender: {ExceptionType}", delivery.Message.Id, ex.GetType().Name);
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: NotAttemptedCode, ErrorMessage: "WhatsApp sender could not be created.");
        }

        WhatsAppMessageResponse response;
        try
        {
            using var owned = scope;
            response = template != null
                ? await whatsApp.SendTemplateAsync(new WhatsAppTemplateMessageRequest
                {
                    To = to,
                    TemplateName = template.TemplateName,
                    LanguageCode = template.LanguageCode,
                    BodyParameters = new List<string>(template.BodyParameters ?? new List<string>()),
                }, ct)
                : await whatsApp.SendTextAsync(new WhatsAppTextMessageRequest { To = to, Body = delivery.Message.Body! }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Type only: an exception message can carry the request URL or number.
            _logger.LogWarning("WhatsApp send for message {MessageId} threw {ExceptionType}", delivery.Message.Id, ex.GetType().Name);
            throw NoClearAnswer();
        }

        if (response.Success)
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: response.MessageId);

        // The connection to Meta never opened: nothing was sent, so a retry cannot deliver twice.
        if (response.NotAttempted)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: NotAttemptedCode, ErrorMessage: "WhatsApp API could not be reached.");

        var outcome = Classify(response);
        return new ChannelSendResult(outcome, ErrorCode: response.ErrorCode?.ToString(), ErrorMessage: Truncate(response.ErrorMessage, 500));
    }

    // WhatsApp is never resent automatically. A timeout or network failure may have reached Meta, so the answer is
    // ambiguous: throwing makes the dispatcher mark the row Unknown (a channel with ResendAfterCrash false) instead of retrying.
    private static IOException NoClearAnswer() => new("WhatsApp send had no clear provider answer.");

    private static bool IsPlausibleNumber(string s)
    {
        if (s.StartsWith('+')) s = s[1..];
        // 8 to 15 digits, the same range WhatsAppService.NormalizePhoneNumber accepts.
        return s.Length is >= 8 and <= 15 && s.All(char.IsAsciiDigit);
    }

    private static string? Truncate(string? s, int max) => s is { Length: > 0 } && s.Length > max ? s[..max] : s;

    private static ChannelOutcome Classify(WhatsAppMessageResponse r)
    {
        if (r.ErrorCode is int code)
        {
            if (InvalidRecipientCodes.Contains(code)) return ChannelOutcome.InvalidRecipient;
            if (RetryableCodes.Contains(code)) return ChannelOutcome.RetryableFailure;
        }
        // No status, or a server error without one of the codes above: Meta may have accepted the message (as for SMS).
        if (r.HttpStatusCode is not int http || http >= 500) throw NoClearAnswer();
        if (http == 429) return ChannelOutcome.RetryableFailure;
        return ChannelOutcome.PermanentFailure;
    }
}
