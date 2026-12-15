using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Channels.Email;

public sealed class EmailChannel(IOptionsMonitor<EmailOptions> options, IEmailTransport transport) : INotificationChannel
{
    public NotificationChannelKind Kind => NotificationChannelKind.Email;
    public bool IsConfigured => IsSet(options.CurrentValue);
    public bool ResendAfterCrash => true;

    private static bool IsSet(EmailOptions o) =>
        !string.IsNullOrWhiteSpace(o.Host) && !string.IsNullOrWhiteSpace(o.FromAddress);

    public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!IsSet(opts))
            return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured",
                ErrorMessage: "Alerts:Email Host or FromAddress is empty.");

        var recipient = delivery.Recipient?.Trim() ?? "";
        if (!recipient.Contains('@') || !MailboxAddress.TryParse(recipient, out var to))
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "InvalidAddress",
                ErrorMessage: "Recipient is not a valid email address.");

        MimeMessage message;
        try
        {
            message = Build(delivery, opts, to);
        }
        catch (Exception ex) when (ex is FormatException or ParseException or ArgumentException)
        {
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "BuildFailed",
                ErrorMessage: Scrub(ex.Message, opts));
        }

        try
        {
            await transport.SendAsync(message, opts, ct);
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: message.MessageId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthenticationException ex)
        {
            return Retryable("AuthFailed", ex, opts);
        }
        catch (SmtpCommandException ex)
        {
            var status = (int)ex.StatusCode;
            // 530/534/535/538 are authentication refusals: a config problem, retry once fixed.
            if (status >= 500 && status is not (530 or 534 or 535 or 538))
                return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "Smtp" + status,
                    ErrorMessage: Scrub(ex.Message, opts));
            return Retryable("Smtp" + status, ex, opts);
        }
        catch (TimeoutException ex)
        {
            return Retryable("Timeout", ex, opts);
        }
        catch (Exception ex)
        {
            return Retryable(ex.GetType().Name, ex, opts);
        }
    }

    private static ChannelSendResult Retryable(string code, Exception ex, EmailOptions opts) =>
        new(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Scrub(ex.Message, opts));

    private static string Scrub(string text, EmailOptions opts)
    {
        if (!string.IsNullOrEmpty(opts.Password)) text = text.Replace(opts.Password, "***");
        return text.Length > 500 ? text[..500] : text;
    }

    private static MimeMessage Build(NotificationDelivery d, EmailOptions opts, MailboxAddress to)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(opts.FromName) ? "SPIC" : opts.FromName, opts.FromAddress));
        message.To.Add(to);

        foreach (var also in d.Payload.AlsoTo.Where(a => !string.IsNullOrWhiteSpace(a)))
            if (also.Contains('@') && MailboxAddress.TryParse(also.Trim(), out var alsoAddr)) message.To.Add(alsoAddr);

        foreach (var cc in d.Payload.Cc.Where(c => !string.IsNullOrWhiteSpace(c)))
            if (cc.Contains('@') && MailboxAddress.TryParse(cc.Trim(), out var ccAddr)) message.Cc.Add(ccAddr);

        if (!string.IsNullOrWhiteSpace(d.Payload.ReplyToEmail))
            message.ReplyTo.Add(new MailboxAddress(
                string.IsNullOrWhiteSpace(d.Payload.ReplyToName) ? d.Payload.ReplyToEmail : d.Payload.ReplyToName,
                d.Payload.ReplyToEmail));

        message.Subject = d.Message.Title;

        var builder = new BodyBuilder();
        if (!string.IsNullOrWhiteSpace(d.Message.HtmlBody)) builder.HtmlBody = d.Message.HtmlBody;
        else builder.TextBody = d.Message.Body ?? "";
        foreach (var a in d.Attachments)
            builder.Attachments.Add(a.FileName, a.Content, ContentType.Parse(string.IsNullOrWhiteSpace(a.ContentType) ? "application/octet-stream" : a.ContentType));
        message.Body = builder.ToMessageBody();
        return message;
    }
}
