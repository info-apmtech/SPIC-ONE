using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;
using SpicAPI.Notifications;

namespace SpicAPI.Controllers
{
	/// <summary>
	/// The outside door of the notification service. Callers are other systems holding an API key (X-Notify-Key); the key's
	/// scheme is not the default, so these endpoints are the only place a key is accepted and a staff JWT is never accepted here.
	/// A client may use only its allowed channels, may target users only if allowed, and may read only messages it created.
	/// </summary>
	[ApiController]
	[Route("api/notifications")]
	public class NotificationsController : ControllerBase
	{
		public const int MaxRecipients = 100;
		public const int MaxTitle = 200;
		public const int MaxBody = 4000;
		public const int MaxHtmlBody = 200_000;
		private const int MaxSourceModule = 50;     // NotificationMessages.SourceModule column
		private const int MaxSourceKey = 200;       // NotificationMessages.SourceKey column
		private const int MaxRecipientLength = 200; // NotificationMessages.Recipient column
		private const int MaxDataEntries = 50;

		private static readonly NotificationChannelKind[] PushKinds =
			{ NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows };

		private readonly INotificationService _notifications;
		private readonly AppDbContext _db;
		private readonly NotifyRateLimiter _limiter;
		private readonly IOptionsMonitor<NotificationOptions> _options;

		public NotificationsController(INotificationService notifications, AppDbContext db, NotifyRateLimiter limiter, IOptionsMonitor<NotificationOptions> options)
		{
			_notifications = notifications;
			_db = db;
			_limiter = limiter;
			_options = options;
		}

		/// <summary>The source module recorded for everything a client sends (truncated to the column length).</summary>
		public static string SourceModuleFor(NotificationApiClient client)
		{
			var s = "ext:" + client.Name;
			return s.Length <= MaxSourceModule ? s : s[..MaxSourceModule];
		}

		[HttpPost("send")]
		[Authorize(AuthenticationSchemes = NotifyKeys.Scheme)]
		[RequestSizeLimit(12 * 1024 * 1024)]
		public async Task<IActionResult> Send([FromBody] NotificationSendDto? dto, CancellationToken ct)
		{
			var client = await LoadClientAsync(ct);
			if (client == null) return Unauthorized();

			// Every authenticated call counts, valid or not.
			if (!_limiter.TryAcquire(client.Id, client.RateLimitPerMinute))
			{
				Response.Headers["Retry-After"] = "60";
				return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Rate limit exceeded. Try again in a minute." });
			}

			if (dto == null) return Bad("A request body is required.");

			var (kinds, channelError) = ParseChannels(dto);
			if (channelError != null) return Bad(channelError);

			var shapeError = ValidateShape(dto, client);
			if (shapeError != null) return Bad(shapeError);

			var allowed = client.AllowedChannels;
			foreach (var kind in kinds)
			{
				if (!allowed.HasFlag(ToFlag(kind)))
					return StatusCode(StatusCodes.Status403Forbidden, new { message = $"This API client may not use the {kind} channel." });
			}

			var userIds = Clean(dto.UserIds);
			var emails = Clean(dto.EmailAddresses);
			var phones = Clean(dto.PhoneNumbers);
			var cc = Clean(dto.Cc);
			NotificationAudience? audience = null;

			if (dto.ToMyAudience)
			{
				if (string.IsNullOrWhiteSpace(client.FixedAudienceRole) && string.IsNullOrWhiteSpace(client.FixedAudiencePermission))
					return Bad("This API client has no fixed audience.");
				audience = new NotificationAudience(NullIfBlank(client.FixedAudienceRole), null, NullIfBlank(client.FixedAudiencePermission));
				userIds.Clear(); emails.Clear(); phones.Clear(); cc.Clear();
			}
			else
			{
				if (dto.Audience != null) audience = new NotificationAudience(NullIfBlank(dto.Audience.Role), dto.Audience.HqId, NullIfBlank(dto.Audience.Permission));
				if ((userIds.Count > 0 || audience != null) && !client.AllowUserTargeting)
					return StatusCode(StatusCodes.Status403Forbidden, new { message = "This API client may not target users or audiences." });
			}

			if (dto.WhatsAppTemplate == null && kinds.Contains(NotificationChannelKind.WhatsApp))
				return Bad("WhatsApp needs a template.");

			var attachments = new List<NotificationAttachmentInput>();
			foreach (var a in dto.Attachments ?? new())
			{
				try { attachments.Add(new NotificationAttachmentInput(a.FileName!.Trim(), a.ContentType!.Trim(), Convert.FromBase64String(a.ContentBase64!))); }
				catch (FormatException) { return Bad("An attachment is not valid base64."); }
			}

			var request = new NotificationRequest
			{
				UserIds = userIds,
				EmailAddresses = emails,
				PhoneNumbers = phones,
				Audience = audience,
				Channels = kinds.Where(k => !(dto.AllPushChannels && PushKinds.Contains(k))).ToList(),
				AllPushChannels = dto.AllPushChannels,
				Title = dto.Title!.Trim(),
				Body = dto.Body,
				HtmlBody = dto.HtmlBody,
				Route = dto.Route,
				Data = dto.Data,
				ReplyToEmail = dto.ReplyToEmail,
				ReplyToName = dto.ReplyToName,
				Cc = cc,
				Attachments = attachments,
				WhatsAppTemplate = dto.WhatsAppTemplate == null ? null
					: new WhatsAppTemplateInput(dto.WhatsAppTemplate.TemplateName!.Trim(), dto.WhatsAppTemplate.LanguageCode!.Trim(), dto.WhatsAppTemplate.BodyParameters ?? new()),
				AllowWhatsAppFreeText = false,
				SourceModule = SourceModuleFor(client),
				SourceKey = string.IsNullOrWhiteSpace(dto.SourceKey) ? null : dto.SourceKey.Trim(),
				Priority = dto.Priority,
				ExpiresAt = dto.ExpiresAt,
				Sensitive = false,
				ClientId = client.Id,
			};

			try
			{
				var receipt = await _notifications.EnqueueAsync(request, null, ct);
				return Ok(new NotificationSendResponseDto
				{
					MessageIds = receipt.MessageIds.ToList(),
					Created = receipt.Created,
					Requeued = receipt.Requeued,
					AlreadyPresent = receipt.AlreadyPresent,
				});
			}
			catch (ArgumentException ex)
			{
				// The service's own validation (missing title, no recipient, ...). Storage errors are not caught: they are 500s.
				return Bad(ex.Message);
			}
		}

		[HttpGet("{id:guid}")]
		[Authorize(AuthenticationSchemes = NotifyKeys.Scheme)]
		public async Task<IActionResult> Status(Guid id, CancellationToken ct)
		{
			var client = await LoadClientAsync(ct);
			if (client == null) return Unauthorized();

			var module = SourceModuleFor(client);
			var row = await _db.NotificationMessages.AsNoTracking()
				.Where(m => m.Id == id && m.SourceModule == module && (m.ClientId == null || m.ClientId == client.Id))
				.Select(m => new NotificationStatusDto
				{
					Id = m.Id,
					Channel = m.Channel.ToString(),
					Status = m.Status.ToString(),
					AttemptCount = m.AttemptCount,
					CreatedAt = m.CreatedAt,
					SentAt = m.SentAt,
					DeliveredAt = m.DeliveredAt,
					ErrorCode = m.ErrorCode,
					ErrorMessage = m.ErrorMessage,
				})
				.FirstOrDefaultAsync(ct);
			// Another client's message is indistinguishable from a missing one.
			return row == null ? NotFound() : Ok(row);
		}

		// ---- helpers ---------------------------------------------------------------------------

		private async Task<NotificationApiClient?> LoadClientAsync(CancellationToken ct)
		{
			var claim = User.FindFirst(NotifyKeys.ClientIdClaim)?.Value;
			if (!int.TryParse(claim, NumberStyles.None, CultureInfo.InvariantCulture, out var clientId)) return null;
			var client = await _db.NotificationApiClients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clientId, ct);
			return client is { IsActive: true, RevokedAt: null } ? client : null;
		}

		private BadRequestObjectResult Bad(string message) => BadRequest(new { message });

		private static List<string> Clean(List<string>? list) =>
			(list ?? new()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();

		private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

		private static NotificationChannelFlags ToFlag(NotificationChannelKind kind) => kind switch
		{
			NotificationChannelKind.Email => NotificationChannelFlags.Email,
			NotificationChannelKind.Sms => NotificationChannelFlags.Sms,
			NotificationChannelKind.WhatsApp => NotificationChannelFlags.WhatsApp,
			NotificationChannelKind.Fcm => NotificationChannelFlags.Fcm,
			NotificationChannelKind.Apns => NotificationChannelFlags.Apns,
			NotificationChannelKind.WebPush => NotificationChannelFlags.WebPush,
			NotificationChannelKind.Windows => NotificationChannelFlags.Windows,
			_ => NotificationChannelFlags.None,
		};

		/// <summary>The channels asked for, named channels parsed (a number or unknown name is refused) plus the push set when asked.</summary>
		private static (List<NotificationChannelKind> Kinds, string? Error) ParseChannels(NotificationSendDto dto)
		{
			var kinds = new List<NotificationChannelKind>();
			foreach (var name in dto.Channels ?? new())
			{
				var n = name?.Trim() ?? "";
				if (n.Length == 0 || char.IsDigit(n[0]) || n[0] == '-' || !Enum.TryParse<NotificationChannelKind>(n, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
					return (kinds, $"Unknown channel '{(n.Length > 30 ? n[..30] : n)}'.");
				kinds.Add(kind);
			}
			if (dto.AllPushChannels) kinds.AddRange(PushKinds);
			kinds = kinds.Distinct().ToList();
			return (kinds, kinds.Count == 0 ? "At least one channel is required." : null);
		}

		private string? ValidateShape(NotificationSendDto dto, NotificationApiClient client)
		{
			if (string.IsNullOrWhiteSpace(dto.Title)) return "Title is required.";
			if (dto.Title.Length > MaxTitle) return $"Title is longer than {MaxTitle} characters.";
			if (dto.Body is { Length: > MaxBody }) return $"Body is longer than {MaxBody} characters.";
			if (dto.HtmlBody is { Length: > MaxHtmlBody }) return $"HtmlBody is longer than {MaxHtmlBody} characters.";
			if (dto.SourceKey is { Length: > MaxSourceKey }) return $"SourceKey is longer than {MaxSourceKey} characters.";
			if (dto.Data is { Count: > MaxDataEntries }) return $"Data has more than {MaxDataEntries} entries.";

			var recipients = (dto.UserIds?.Count ?? 0) + (dto.EmailAddresses?.Count ?? 0) + (dto.PhoneNumbers?.Count ?? 0) + (dto.Cc?.Count ?? 0);
			if (recipients > MaxRecipients) return $"At most {MaxRecipients} recipients are allowed in one request.";
			foreach (var r in (dto.EmailAddresses ?? new()).Concat(dto.PhoneNumbers ?? new()).Concat(dto.Cc ?? new()))
				if (r != null && r.Length > MaxRecipientLength) return $"A recipient is longer than {MaxRecipientLength} characters.";

			if (dto.WhatsAppTemplate != null
				&& (string.IsNullOrWhiteSpace(dto.WhatsAppTemplate.TemplateName) || string.IsNullOrWhiteSpace(dto.WhatsAppTemplate.LanguageCode)))
				return "The WhatsApp template needs a name and a language code.";

			var max = _options.CurrentValue.MaxAttachmentBytes;
			long estimated = 0;
			foreach (var a in dto.Attachments ?? new())
			{
				if (a == null || string.IsNullOrWhiteSpace(a.FileName) || string.IsNullOrWhiteSpace(a.ContentType) || string.IsNullOrEmpty(a.ContentBase64))
					return "Each attachment needs FileName, ContentType and ContentBase64.";
				if (a.FileName.Length > 255 || a.ContentType.Length > 100) return "An attachment name or content type is too long.";
				// Checked on the encoded length so an oversized file is refused before it is decoded.
				estimated += (long)a.ContentBase64.Length / 4 * 3;
				if (estimated - 2 > max) return $"Attachments are larger than the limit of {max} bytes.";
			}
			return null;
		}
	}
}
