using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Modules;
using SpicAPI.Notifications.Modules;
using SpicAPI.Services;

namespace SpicAPI.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	public class ContactUsController : ControllerBase
	{
		private readonly IContactUsMailService _mail;
		private readonly ILogger<ContactUsController> _logger;
		private readonly INotificationService _notifications;
		private readonly INotificationModuleSwitch _moduleSwitch;
		private readonly IOptions<ContactUsMailOptions> _mailOptions;
		private readonly IOptionsMonitor<EmailOptions> _emailOptions;

		public ContactUsController(
			IContactUsMailService mail,
			ILogger<ContactUsController> logger,
			INotificationService notifications,
			INotificationModuleSwitch moduleSwitch,
			IOptions<ContactUsMailOptions> mailOptions,
			IOptionsMonitor<EmailOptions> emailOptions)
		{
			_mail = mail;
			_logger = logger;
			_notifications = notifications;
			_moduleSwitch = moduleSwitch;
			_mailOptions = mailOptions;
			_emailOptions = emailOptions;
		}

		/// <summary>
		/// Sends a Contact Us enquiry email to the recipients configured under
		/// Alerts:Email. The enquiry form is public, so this endpoint is anonymous.
		/// </summary>
		[AllowAnonymous]
		[HttpPost("enquiry")]
		public async Task<IActionResult> SendEnquiry(
			[FromBody] ContactUsMessage? message,
			CancellationToken cancellationToken)
		{
			if (message is null)
				return BadRequest("A message is required.");

			if (string.IsNullOrWhiteSpace(message.FullName) ||
				string.IsNullOrWhiteSpace(message.EmailAddress) ||
				string.IsNullOrWhiteSpace(message.Subject) ||
				string.IsNullOrWhiteSpace(message.Message))
			{
				return BadRequest("Full name, email address, subject and message are all required.");
			}

			var enquiryType = message.EnquiryType?.ToString() ?? "General Enquiry";

			var subject =
				$"Contact Us Enquiry - {enquiryType} - {message.Subject}";

			var body =
				$"<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1f2328\">" +
				$"<h2 style=\"margin:0 0 8px\">Contact Us Enquiry</h2>" +
				$"<table cellspacing=\"0\" cellpadding=\"6\" style=\"border-collapse:collapse\">" +
				$"<tr><td style=\"color:#57606a;padding-right:16px\">Name</td><td>{Escape(message.FullName)}</td></tr>" +
				$"<tr><td style=\"color:#57606a;padding-right:16px\">Email</td><td>{Escape(message.EmailAddress)}</td></tr>" +
				$"<tr><td style=\"color:#57606a;padding-right:16px\">Enquiry Type</td><td>{Escape(enquiryType)}</td></tr>" +
				$"<tr><td style=\"color:#57606a;padding-right:16px\">Subject</td><td>{Escape(message.Subject)}</td></tr>" +
				$"<tr><td style=\"color:#57606a;padding-right:16px\">Message</td><td>{Escape(message.Message)}</td></tr>" +
				$"</table></div>";

			try
			{
				// Switch on: the enquiry is queued through the notification library (the old service is not used) unless the
				// library cannot reproduce this exact message, then it goes by the old service as before.
				if (!await TryQueueAsync(message, subject, body, cancellationToken))
				{
					await _mail.SendAsync(
						message.EmailAddress,
						message.FullName,
						subject,
						body,
						cancellationToken);
				}

				return Ok(new { sent = true });
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to send Contact Us enquiry email.");
				return StatusCode(500, "The enquiry could not be sent right now. Please try again later.");
			}
		}

		private async Task<bool> TryQueueAsync(
			ContactUsMessage message,
			string subject,
			string body,
			CancellationToken cancellationToken)
		{
			if (!_moduleSwitch.IsOn(NotificationModules.ContactUs))
				return false;

			var mail = _mailOptions.Value;
			var request = ModuleEmail.SenderMatches(mail, _emailOptions.CurrentValue)
				? ModuleEmail.ContactUs(mail, message.EmailAddress, message.FullName, subject, body)
				: null;

			if (request is null)
			{
				_logger.LogWarning("A Contact Us enquiry cannot be queued exactly as it is sent today; it is sent directly.");
				return false;
			}

			// An enqueue failure (including ArgumentException) reaches the caller's catch: the same 500 as a failed send.
			await _notifications.EnqueueAsync(request, null, cancellationToken);
			return true;
		}

		private static string Escape(string? value) =>
			string.IsNullOrEmpty(value)
				? string.Empty
				: value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
	}
}