using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;

namespace SPIC.RegressionHarness;

/// <summary>Email channel against a recording transport. No test opens a network connection; MailKitEmailTransport is covered by reading only.</summary>
internal static class NotificationEmailChannelTests
{
	private const string Secret = "s3cr3t-pw-xyz";

	public static void Run()
	{
		Console.WriteLine("Notification email channel");

		Email_NotConfigured_WhenHostEmpty();
		Email_BuildsMessage_SubjectHtmlReplyToCcAttachment();
		Email_PlainBodyWhenNoHtml();
		EmailChannel_AlsoTo_AllOnToHeader_CcKept();
		EmailChannel_NoAlsoTo_Unchanged();
		Email_BadAddress_IsInvalidRecipient();
		Email_Smtp550_IsPermanent();
		Email_Smtp451_IsRetryable();
		Email_Timeout_IsRetryable();
		Email_AuthFailure_IsRetryable();
		Email_NeverPutsPasswordInError();
		Email_Metadata();
		Email_CallerCancellation_IsRethrown();
		EmailTransport_DisconnectFailureAfterSend_IsIgnored();
	}

	private sealed class Monitor(EmailOptions value) : IOptionsMonitor<EmailOptions>
	{
		public EmailOptions CurrentValue { get; } = value;
		public EmailOptions Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<EmailOptions, string?> listener) => null;
	}

	private sealed class Transport : IEmailTransport
	{
		public MimeMessage? Last;
		public Exception? Throw;
		public Task SendAsync(MimeMessage message, EmailOptions options, CancellationToken ct)
		{
			if (Throw != null) throw Throw;
			Last = message;
			return Task.CompletedTask;
		}
	}

	private static EmailOptions Configured() => new()
	{
		Host = "smtp.test", FromAddress = "from@spic.test", FromName = "SPIC Test", Password = Secret, UserName = "u"
	};

	private static NotificationDelivery Delivery(string recipient = "user@example.com", string? html = "<b>hi</b>", string? body = "plain",
		NotificationPayload? payload = null, params NotificationAttachment[] attachments) =>
		new(new NotificationMessage { Title = "Subject line", Body = body, HtmlBody = html, Recipient = "masked@x" },
			recipient, payload ?? new NotificationPayload(), attachments, null);

	private static ChannelSendResult Send(EmailOptions o, Transport t, NotificationDelivery d) =>
		new EmailChannel(new Monitor(o), t).SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static void Email_NotConfigured_WhenHostEmpty()
	{
		var o = Configured(); o.Host = "";
		var t = new Transport();
		var ch = new EmailChannel(new Monitor(o), t);
		var r = ch.SendAsync(Delivery(), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("Email_NotConfigured_WhenHostEmpty outcome", ChannelOutcome.NotConfigured, r.Outcome);
		Check.That("Email_NotConfigured_WhenHostEmpty IsConfigured false", !ch.IsConfigured);
		Check.That("Email_NotConfigured_WhenHostEmpty nothing sent", t.Last == null);
		var o2 = Configured(); o2.FromAddress = " ";
		Check.Equal("Email_NotConfigured_WhenFromEmpty", ChannelOutcome.NotConfigured, Send(o2, t, Delivery()).Outcome);
	}

	private static void Email_BuildsMessage_SubjectHtmlReplyToCcAttachment()
	{
		var t = new Transport();
		var payload = new NotificationPayload { ReplyToEmail = "reply@x.com", ReplyToName = "Replier", Cc = { "cc1@x.com", "bad-cc" } };
		var att = new NotificationAttachment { FileName = "a.pdf", ContentType = "application/pdf", Content = new byte[] { 1, 2, 3 } };
		var r = Send(Configured(), t, Delivery(payload: payload, attachments: att));
		Check.Equal("Email_Builds outcome", ChannelOutcome.Sent, r.Outcome);
		var m = t.Last!;
		Check.Equal("Email_Builds subject", "Subject line", m.Subject);
		Check.Equal("Email_Builds To is delivery recipient", "user@example.com", ((MailboxAddress)m.To[0]).Address);
		Check.Equal("Email_Builds From", "from@spic.test", ((MailboxAddress)m.From[0]).Address);
		Check.Equal("Email_Builds From name", "SPIC Test", ((MailboxAddress)m.From[0]).Name);
		Check.Equal("Email_Builds ReplyTo", "reply@x.com", ((MailboxAddress)m.ReplyTo[0]).Address);
		Check.Equal("Email_Builds ReplyTo name", "Replier", ((MailboxAddress)m.ReplyTo[0]).Name);
		Check.Equal("Email_Builds Cc count (bad cc skipped)", 1, m.Cc.Count);
		Check.That("Email_Builds html body", m.HtmlBody == "<b>hi</b>");
		Check.That("Email_Builds attachment", m.Attachments.Count() == 1 && ((MimePart)m.Attachments.First()).FileName == "a.pdf");
	}

	private static void Email_PlainBodyWhenNoHtml()
	{
		var t = new Transport();
		Send(Configured(), t, Delivery(html: null, body: "just text"));
		Check.That("Email_PlainBody text", t.Last!.TextBody == "just text");
		Check.That("Email_PlainBody no html", t.Last.HtmlBody == null);
	}

	private static void EmailChannel_AlsoTo_AllOnToHeader_CcKept()
	{
		var t = new Transport();
		var payload = new NotificationPayload { Cc = { "cc1@x.com" }, AlsoTo = { "second@x.com", " Third Person <third@x.com> ", "not-an-address", "" } };
		var r = Send(Configured(), t, Delivery("first@x.com", payload: payload));
		Check.Equal("AlsoTo outcome", ChannelOutcome.Sent, r.Outcome);
		var m = t.Last!;
		Check.Equal("AlsoTo To header: recipient first, then AlsoTo in order (bad entries skipped)", "first@x.com,second@x.com,third@x.com",
			string.Join(",", m.To.Mailboxes.Select(a => a.Address)));
		Check.Equal("AlsoTo Cc unchanged", "cc1@x.com", string.Join(",", m.Cc.Mailboxes.Select(a => a.Address)));
		Check.That("AlsoTo: one message handed to the transport", t.Last != null);
	}

	private static void EmailChannel_NoAlsoTo_Unchanged()
	{
		var t = new Transport();
		Send(Configured(), t, Delivery("only@x.com", payload: new NotificationPayload { Cc = { "cc1@x.com" } }));
		Check.Equal("NoAlsoTo To has just the recipient", "only@x.com", string.Join(",", t.Last!.To.Mailboxes.Select(a => a.Address)));
		Check.Equal("NoAlsoTo Cc", "cc1@x.com", string.Join(",", t.Last.Cc.Mailboxes.Select(a => a.Address)));
		var legacy = System.Text.Json.JsonSerializer.Deserialize<NotificationPayload>("{\"Cc\":[\"cc1@x.com\"]}")!;
		Check.Equal("NoAlsoTo: a stored payload without AlsoTo reads as empty", 0, legacy.AlsoTo.Count);
	}

	private static void Email_BadAddress_IsInvalidRecipient()
	{
		var t = new Transport();
		Check.Equal("Email_BadAddress not-an-email", ChannelOutcome.InvalidRecipient, Send(Configured(), t, Delivery("not-an-email")).Outcome);
		Check.Equal("Email_BadAddress empty", ChannelOutcome.InvalidRecipient, Send(Configured(), t, Delivery("")).Outcome);
		Check.That("Email_BadAddress nothing sent", t.Last == null);
	}

	private static ChannelOutcome Fail(Exception ex) => Send(Configured(), new Transport { Throw = ex }, Delivery()).Outcome;

	private static void Email_Smtp550_IsPermanent() =>
		Check.Equal("Email_Smtp550_IsPermanent", ChannelOutcome.PermanentFailure,
			Fail(new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable, "550 no such user")));

	private static void Email_Smtp451_IsRetryable() =>
		Check.Equal("Email_Smtp451_IsRetryable", ChannelOutcome.RetryableFailure,
			Fail(new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, SmtpStatusCode.ErrorInProcessing, "451 try later")));

	private static void Email_Timeout_IsRetryable()
	{
		Check.Equal("Email_Timeout_IsRetryable timeout", ChannelOutcome.RetryableFailure, Fail(new TimeoutException("timed out")));
		Check.Equal("Email_Timeout_IsRetryable io", ChannelOutcome.RetryableFailure, Fail(new IOException("connection reset")));
	}

	private static void Email_AuthFailure_IsRetryable()
	{
		Check.Equal("Email_AuthFailure authentication exception", ChannelOutcome.RetryableFailure, Fail(new AuthenticationException("bad login")));
		Check.Equal("Email_AuthFailure 535 command exception", ChannelOutcome.RetryableFailure,
			Fail(new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, SmtpStatusCode.AuthenticationInvalidCredentials, "535 rejected")));
	}

	private static void Email_NeverPutsPasswordInError()
	{
		var r = Send(Configured(), new Transport { Throw = new InvalidOperationException("login failed for pw " + Secret) }, Delivery());
		Check.Equal("Email_NeverPutsPasswordInError outcome", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.That("Email_NeverPutsPasswordInError message", r.ErrorMessage != null && !r.ErrorMessage.Contains(Secret));
		Check.That("Email_NeverPutsPasswordInError code", r.ErrorCode == null || !r.ErrorCode.Contains(Secret));
		var r2 = Send(Configured(), new Transport { Throw = new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "554 " + Secret) }, Delivery());
		Check.That("Email_NeverPutsPasswordInError permanent message", r2.ErrorMessage != null && !r2.ErrorMessage.Contains(Secret));
	}

	private static void Email_Metadata()
	{
		var ch = new EmailChannel(new Monitor(Configured()), new Transport());
		Check.Equal("Email kind", NotificationChannelKind.Email, ch.Kind);
		Check.That("Email ResendAfterCrash", ch.ResendAfterCrash);
		Check.That("Email IsConfigured", ch.IsConfigured);
	}

	private static void Email_CallerCancellation_IsRethrown()
	{
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		var ch = new EmailChannel(new Monitor(Configured()), new Transport { Throw = new OperationCanceledException(cts.Token) });
		Check.Throws<OperationCanceledException>("Email_CallerCancellation_IsRethrown",
			() => ch.SendAsync(Delivery(), cts.Token).GetAwaiter().GetResult());
	}

	private static void EmailTransport_DisconnectFailureAfterSend_IsIgnored()
	{
		var threw = false;
		try { MailKitEmailTransport.QuietlyAsync(() => throw new IOException("QUIT failed")).GetAwaiter().GetResult(); }
		catch { threw = true; }
		Check.That("EmailTransport_DisconnectFailureAfterSend_IsIgnored sync throw", !threw);
		try { MailKitEmailTransport.QuietlyAsync(() => Task.FromCanceled(new CancellationToken(true))).GetAwaiter().GetResult(); }
		catch { threw = true; }
		Check.That("EmailTransport_DisconnectFailureAfterSend_IsIgnored cancellation", !threw);
	}
}
