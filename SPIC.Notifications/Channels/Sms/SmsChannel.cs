using Microsoft.Extensions.Hosting;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Recipients;

namespace SPIC.Notifications.Channels.Sms;

/// <summary>
/// SMS plug-in over the existing <see cref="ISmsSender"/> (Sms:Provider). A row with a secret is an OTP and goes
/// through <c>SendOtpAsync</c>; anything else is a general text through <c>SendTextAsync</c> with the template id
/// in <c>Payload.Data["smsTemplateId"]</c>. Never resent after a crash: a repeated SMS is a second message.
/// Nothing here logs or returns a full number, the code or a key.
/// </summary>
public sealed class SmsChannel(ISmsSender sender, IHostEnvironment environment) : INotificationChannel
{
    public const string TemplateIdKey = "smsTemplateId";
    public const string AmbiguousMessage = "SMS send had no clear provider answer.";

    public NotificationChannelKind Kind => NotificationChannelKind.Sms;

    /// <summary>The development Log provider never reaches a real phone, so it must not count as configured in Production.</summary>
    public bool IsConfigured => sender.DeliversRealSms || !environment.IsProduction();

    public bool ResendAfterCrash => false;

    public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        var local = ToLocalNumber(delivery.Recipient);
        if (local is null)
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "InvalidPhone",
                ErrorMessage: "The phone number is not a 10-digit Indian mobile.");

        SmsSendResult result;
        if (!string.IsNullOrEmpty(delivery.SecretText))
        {
            result = await sender.SendOtpAsync(local, delivery.SecretText, ct);
        }
        else
        {
            var data = delivery.Payload.Data;
            string? templateId = null;
            if (data is not null && data.TryGetValue(TemplateIdKey, out var t) && !string.IsNullOrWhiteSpace(t)) templateId = t;
            result = await sender.SendTextAsync(local, delivery.Message.Body ?? "", templateId, data, ct);
        }

        if (result.Success)
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderGeneratedCode: result.ProviderGeneratedCode);

        // A failure the provider may already have acted on must never be retried (a second SMS is a second message).
        // For a channel that is not resent after a crash, NotificationProcessor turns an exception into an Unknown
        // row that is never retried, so an ambiguous answer throws. The message carries nothing about the send.
        ct.ThrowIfCancellationRequested();
        switch (result.FailureKind)
        {
            case SmsFailureKind.Refused:
            case SmsFailureKind.Rejected:
                return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: result.FailureKind == SmsFailureKind.Refused ? "SmsRefused" : "SmsRejected",
                    ErrorMessage: result.Error ?? "SMS could not be sent.");
            case SmsFailureKind.NotConfigured:
                return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "SmsNotConfigured", ErrorMessage: result.Error ?? "SMS is not set up yet.");
            case SmsFailureKind.RateLimited:
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "SmsRateLimited", ErrorMessage: result.Error ?? "SMS provider is rate limiting.");
            case SmsFailureKind.NotAttempted:
                // The connection never opened, so the provider has nothing: the one unclear failure that is safe to retry.
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "SmsNotAttempted", ErrorMessage: result.Error ?? "SMS provider could not be reached.");
            default:
                throw new IOException(AmbiguousMessage);
        }
    }

    /// <summary>"919876543210" gives "9876543210"; null for anything else (the sender expects bare 10 digits).</summary>
    private static string? ToLocalNumber(string? recipient)
    {
        var normalized = PhoneNumbers.Normalize(recipient);
        return normalized is { Length: 12 } ? normalized[2..] : null;
    }
}
