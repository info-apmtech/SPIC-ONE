using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace SpicAPI.Services
{
	/// <summary>
	/// Sends the Contact Us enquiry email through the same SMTP server and
	/// configuration section (Alerts:Email) that SPIC.Ifms.Automation uses for its
	/// alert email. Only the message content differs — Contact Us paths the
	/// enquiry to its own recipients, subject and body — the connection settings,
	/// credentials and environment-variable secret pattern are shared, so there is
	/// no second SMTP configuration to maintain.
	///
	/// This is deliberately NOT EmailAlertSink: it is a small, standalone MailKit
	/// adapter so the automation's alert flow is never referenced or affected.
	/// </summary>
	public sealed class ContactUsMailService : IContactUsMailService
	{
		private readonly ContactUsMailOptions _options;
		private readonly ILogger<ContactUsMailService> _logger;

		public ContactUsMailService(
			IOptions<ContactUsMailOptions> options,
			ILogger<ContactUsMailService> logger)
		{
			_options = options.Value;
			_logger = logger;
		}

		public async Task SendAsync(
			string replyToEmail,
			string replyToName,
			string subject,
			string htmlBody,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(_options.Host))
			{
				throw new InvalidOperationException(
					"Alerts:Email:Host is not configured. Set it in appsettings.json " +
					"or via the Alerts__Email__Host environment variable.");
			}

			if (_options.To.Count == 0 || _options.To.All(string.IsNullOrWhiteSpace))
			{
				throw new InvalidOperationException(
					"Alerts:Email:To is empty. Add the Contact Us recipient so the " +
					"enquiry has somewhere to go.");
			}

			var message = BuildContactUsMessage(_options, replyToEmail, replyToName, subject, htmlBody);

			using var client = new SmtpClient();

			var security = _options.UseStartTls
				? SecureSocketOptions.StartTls
				: SecureSocketOptions.Auto;

			await client.ConnectAsync(_options.Host, _options.Port, security, cancellationToken);

			if (!string.IsNullOrWhiteSpace(_options.UserName))
				await client.AuthenticateAsync(_options.UserName, _options.Password, cancellationToken);

			await client.SendAsync(message, cancellationToken);
			await client.DisconnectAsync(true, cancellationToken);

			_logger.LogInformation(
				"Contact Us enquiry emailed to {Recipients}.",
				string.Join(", ", _options.To));
		}

		public async Task SendWithAttachmentAsync(
			string to,
			string? cc,
			string subject,
			string htmlBody,
			string attachmentFileName,
			byte[] attachmentContent,
			string attachmentContentType,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(_options.Host))
			{
				throw new InvalidOperationException(
					"Alerts:Email:Host is not configured. Set it in appsettings.json " +
					"or via the Alerts__Email__Host environment variable.");
			}

			if (string.IsNullOrWhiteSpace(to))
			throw new InvalidOperationException("No recipient was supplied for the email.");

			var message = BuildReportMessage(
				_options, to, cc, subject, htmlBody,
				attachmentFileName, attachmentContent, attachmentContentType);

			using var client = new SmtpClient();

			var security = _options.UseStartTls
				? SecureSocketOptions.StartTls
				: SecureSocketOptions.Auto;

			await client.ConnectAsync(_options.Host, _options.Port, security, cancellationToken);

			if (!string.IsNullOrWhiteSpace(_options.UserName))
				await client.AuthenticateAsync(_options.UserName, _options.Password, cancellationToken);

			await client.SendAsync(message, cancellationToken);
			await client.DisconnectAsync(true, cancellationToken);

			_logger.LogInformation(
				"Mail with attachment '{Attachment}' sent to {Recipients}.",
				attachmentFileName,
				string.Join(", ", SplitAddresses(to)));
		}

		/// <summary>
		/// The Contact Us message exactly as <see cref="SendAsync"/> sends it. Kept as one method so the
		/// notification library's copy of the message can be compared with it.
		/// </summary>
		internal static MimeMessage BuildContactUsMessage(
			ContactUsMailOptions options,
			string replyToEmail,
			string replyToName,
			string subject,
			string htmlBody)
		{
			var message = new MimeMessage();
			message.From.Add(new MailboxAddress(
				string.IsNullOrWhiteSpace(options.FromName) ? "SPIC" : options.FromName,
				options.FromAddress));

			if (!string.IsNullOrWhiteSpace(replyToEmail))
				message.ReplyTo.Add(new MailboxAddress(
					string.IsNullOrWhiteSpace(replyToName) ? replyToEmail : replyToName,
					replyToEmail));

			foreach (var to in options.To.Where(a => !string.IsNullOrWhiteSpace(a)))
				message.To.Add(MailboxAddress.Parse(to.Trim()));

			message.Subject = subject;
			message.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();
			return message;
		}

		/// <summary>The message exactly as <see cref="SendWithAttachmentAsync"/> sends it.</summary>
		internal static MimeMessage BuildReportMessage(
			ContactUsMailOptions options,
			string to,
			string? cc,
			string subject,
			string htmlBody,
			string attachmentFileName,
			byte[] attachmentContent,
			string attachmentContentType)
		{
			var message = new MimeMessage();
			message.From.Add(new MailboxAddress(
				string.IsNullOrWhiteSpace(options.FromName) ? "SPIC" : options.FromName,
				options.FromAddress));

			foreach (var address in SplitAddresses(to))
				message.To.Add(MailboxAddress.Parse(address));

			foreach (var address in SplitAddresses(cc))
				message.Cc.Add(MailboxAddress.Parse(address));

			message.Subject = subject;

			var bodyBuilder = new BodyBuilder { HtmlBody = htmlBody };

			if (!string.IsNullOrWhiteSpace(attachmentFileName) && attachmentContent is { Length: > 0 })
			{
				bodyBuilder.Attachments.Add(
					attachmentFileName,
					attachmentContent,
					BuildContentType(attachmentContentType));
			}

			message.Body = bodyBuilder.ToMessageBody();
			return message;
		}

		/// <summary>Semicolon, comma or newline separated addresses become one address each.</summary>
		internal static IEnumerable<string> SplitAddresses(string? raw) =>
			(raw ?? string.Empty)
				.Split(new[] { ';', ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
				.Select(address => address.Trim())
				.Where(address => address.Length > 0);

		/// <summary>"application/vnd...sheet" becomes a MimeKit content type.</summary>
		internal static ContentType BuildContentType(string? raw)
		{
			var value = (raw ?? string.Empty).Trim();

			if (value.Length == 0)
				return new ContentType("application", "octet-stream");

			var separator = value.IndexOf('/');
			if (separator <= 0 || separator == value.Length - 1)
				return new ContentType("application", "octet-stream");

			return new ContentType(value[..separator].Trim(), value[(separator + 1)..].Trim());
		}
	}
}