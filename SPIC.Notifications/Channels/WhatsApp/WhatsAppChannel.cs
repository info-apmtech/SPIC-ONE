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
    // Meta Cloud API error codes. These come from the plan, NOT from a live read of Meta's error-code reference:
    // re-check them against https://developers.facebook.com/docs/whatsapp/cloud-api/support/error-codes before go-live.
    //   InvalidRecipient : 131026 message undeliverable (recipient not on WhatsApp or cannot receive),
    //                      131021 recipient cannot be the sender.
    //   Retryable        : HTTP 429, HTTP >= 500, no HTTP status (network, timeout), and codes
    //                      130429 rate limit, 131048 spam rate limit, 131056 pair rate limit,
    //                      131000 generic error, 133004 server temporarily unavailable.
    //   Permanent        : every other 4xx, including template errors 132000, 132001, 132005, 132007, 132012, 132015, 132016.
    private static readonly HashSet<int> InvalidRecipientCodes = new() { 131026, 131021 };
    private static readonly HashSet<int> RetryableCodes = new() { 130429, 131048, 131056, 131000, 133004 };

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
        var template = delivery.Payload.WhatsAppTemplate;
        if (template == null && !delivery.Payload.AllowWhatsAppFreeText)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "NoTemplate", ErrorMessage: "WhatsApp template required");

        WhatsAppMessageResponse response;
        try
        {
            using var scope = _scopes.CreateScope();
            var whatsApp = scope.ServiceProvider.GetRequiredService<IWhatsAppService>();
            response = template != null
                ? await whatsApp.SendTemplateAsync(new WhatsAppTemplateMessageRequest
                {
                    To = delivery.Recipient,
                    TemplateName = template.TemplateName,
                    LanguageCode = template.LanguageCode,
                    BodyParameters = new List<string>(template.BodyParameters ?? new List<string>()),
                }, ct)
                : await whatsApp.SendTextAsync(new WhatsAppTextMessageRequest { To = delivery.Recipient, Body = delivery.Message.Body ?? "" }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Type only: an exception message can carry the request URL or number.
            _logger.LogWarning("WhatsApp send for message {MessageId} threw {ExceptionType}", delivery.Message.Id, ex.GetType().Name);
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "Exception", ErrorMessage: ex.GetType().Name);
        }

        if (response.Success)
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: response.MessageId);

        return new ChannelSendResult(Classify(response), ErrorCode: response.ErrorCode?.ToString(), ErrorMessage: response.ErrorMessage);
    }

    private static ChannelOutcome Classify(WhatsAppMessageResponse r)
    {
        if (r.ErrorCode is int code)
        {
            if (InvalidRecipientCodes.Contains(code)) return ChannelOutcome.InvalidRecipient;
            if (RetryableCodes.Contains(code)) return ChannelOutcome.RetryableFailure;
        }
        if (r.HttpStatusCode is not int http) return ChannelOutcome.RetryableFailure;
        if (http == 429 || http >= 500) return ChannelOutcome.RetryableFailure;
        return ChannelOutcome.PermanentFailure;
    }
}
