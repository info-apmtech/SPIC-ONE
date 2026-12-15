using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Channels.WebPush;
using SPIC.Notifications.Channels.Windows;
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
		private const int MaxSourceKey = 200;       // NotificationMessages.SourceKey column
		private const int MaxRecipientLength = 200; // NotificationMessages.Recipient column
		private const int MaxDataEntries = 50;
		/// <summary>Listed email recipients x decoded attachment bytes allowed in one request (each email row keeps its own copy).</summary>
		public const long MaxAttachmentFanOutBytes = 50L * 1024 * 1024;
		private const string AttachmentFanOutMessage = "Attachments can be sent to a small number of listed addresses only.";
		/// <summary>Request body limit of send: the 10 MB attachment maximum is about 13.4 MB in base64, plus the rest of the JSON.</summary>
		public const int MaxSendRequestBytes = 16 * 1024 * 1024;

		private static readonly NotificationChannelKind[] PushKinds =
			{ NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows };

		private readonly INotificationService _notifications;
		private readonly AppDbContext _db;
		private readonly NotifyRateLimiter _limiter;
		private readonly IOptionsMonitor<NotificationOptions> _options;
		private readonly IOptionsMonitor<WebPushOptions> _webPush;
		private readonly IOptionsMonitor<WindowsPushOptions> _windows;

		public NotificationsController(INotificationService notifications, AppDbContext db, NotifyRateLimiter limiter, IOptionsMonitor<NotificationOptions> options,
			IOptionsMonitor<WebPushOptions> webPush, IOptionsMonitor<WindowsPushOptions> windows)
		{
			_notifications = notifications;
			_db = db;
			_limiter = limiter;
			_options = options;
			_webPush = webPush;
			_windows = windows;
		}

		/// <summary>
		/// The source module recorded for everything a client sends. Derived from the client id, never the name: names are not unique
		/// and outlive their client, and the module is also the idempotency namespace (SourceModule, SourceKey, Channel, Recipient).
		/// </summary>
		public static string SourceModuleFor(NotificationApiClient client) =>
			"ext:id:" + client.Id.ToString(CultureInfo.InvariantCulture);

		[HttpPost("send")]
		[Authorize(AuthenticationSchemes = NotifyKeys.Scheme)]
		[RequestSizeLimit(MaxSendRequestBytes)]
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

			if (!Enum.IsDefined(dto.Priority)) return Bad("Priority is not a known value.");
			DateTime? expiresAt = null;
			if (dto.ExpiresAt is { } requested)
			{
				// Kind Local is converted; Unspecified is taken as UTC (what a bare timestamp means for this API).
				expiresAt = requested.Kind == DateTimeKind.Local ? requested.ToUniversalTime() : DateTime.SpecifyKind(requested, DateTimeKind.Utc);
				if (expiresAt <= DateTime.UtcNow) return Bad("expiresAt must be in the future.");
			}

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

			// Each email row stores its own copy of the attachments, so the door bounds recipients x bytes. A user-id or
			// audience target cannot be counted here, so it may not carry attachments at all.
			if (attachments.Count > 0)
			{
				var totalBytes = attachments.Sum(a => (long)a.Content.Length);
				if (audience != null || userIds.Count > 0 || emails.Count * totalBytes > MaxAttachmentFanOutBytes)
					return Bad(AttachmentFanOutMessage);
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
				ExpiresAt = expiresAt,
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

			var row = await _db.NotificationMessages.AsNoTracking()
				.Where(m => m.Id == id && m.ClientId == client.Id)
				.Select(m => new { m.Id, m.Channel, m.Status, m.AttemptCount, m.CreatedAt, m.SentAt, m.DeliveredAt, m.ErrorCode })
				.FirstOrDefaultAsync(ct);
			// Another client's message is indistinguishable from a missing one.
			if (row == null) return NotFound();
			// The stored ErrorMessage is never returned here: it can hold provider text, host names, config keys or the
			// recipient's address. It stays in the table for the admin screen; outside callers get a fixed message by status.
			return Ok(new NotificationStatusDto
			{
				Id = row.Id,
				Channel = row.Channel.ToString(),
				Status = row.Status.ToString(),
				AttemptCount = row.AttemptCount,
				CreatedAt = row.CreatedAt,
				SentAt = row.SentAt,
				DeliveredAt = row.DeliveredAt,
				ErrorCode = row.ErrorCode,
				ErrorMessage = OutsideErrorMessage(row.Status),
			});
		}

		/// <summary>The fixed, generic error text an outside caller sees for a status; null for a status that is not an error.</summary>
		public static string? OutsideErrorMessage(NotificationStatus status) => status switch
		{
			NotificationStatus.Failed => "The message could not be delivered.",
			NotificationStatus.NotSent => "The message was not sent after all retries.",
			NotificationStatus.Skipped => "The channel is not available.",
			NotificationStatus.Expired => "The message expired before it could be sent.",
			NotificationStatus.Unknown => "Delivery could not be confirmed. Do not resend automatically.",
			_ => null,
		};

		// ---- device registration (signed-in app users, never the API key) ----------------------------

		public const int MaxDeviceToken = 8192;
		public const int MaxActiveDevicesPerUser = 10;
		private const int MaxAppVersion = 50;   // NotificationDevices.AppVersion column
		private const int MaxDeviceName = 200;  // NotificationDevices.DeviceName column

		/// <summary>
		/// The VAPID public key a browser needs to subscribe. Anonymous because the key is public by design (and a signed-out page
		/// may subscribe after sign-in); 404 while the web push channel is off or lacks a valid key pair. Never returns the private key.
		/// The route is a literal, and the status route above constrains its id to a Guid, so the two never collide.
		/// </summary>
		[HttpGet("webpush/public-key")]
		[AllowAnonymous]
		public IActionResult GetWebPushPublicKey()
		{
			if (!_options.CurrentValue.IsChannelEnabled(NotificationChannelKind.WebPush)) return NotFound();
			if (!_webPush.CurrentValue.TryReadCredential(out var credential)) return NotFound();
			return Ok(new { publicKey = credential.PublicKey });
		}

		/// <summary>
		/// Registers or refreshes the caller's push token. The owner is always the token's user. A token already known is updated
		/// in place: the same user gets a fresh LastSeenAt, a different user takes the device over (one token never delivers to two users).
		/// </summary>
		[HttpPost("devices")]
		[Authorize]
		[FarmerAccess]
		[RequestSizeLimit(64 * 1024)]
		public async Task<IActionResult> RegisterDevice([FromBody] RegisterDeviceDto? dto, CancellationToken ct)
		{
			var userId = CurrentUserId();
			if (userId == null) return Unauthorized();
			if (dto == null) return Bad("A request body is required.");

			var platformText = dto.Platform?.Trim() ?? "";
			if (platformText.Length == 0 || char.IsDigit(platformText[0]) || platformText[0] == '-'
				|| !Enum.TryParse<NotificationDevicePlatform>(platformText, ignoreCase: true, out var platform) || !Enum.IsDefined(platform))
				return Bad("Platform must be one of: Android, iOS, MacCatalyst, Web, Windows.");
			if (string.IsNullOrWhiteSpace(dto.Token)) return Bad("Token is required.");
			if (dto.Token.Length > MaxDeviceToken) return Bad($"Token is longer than {MaxDeviceToken} characters.");
			// Shape and (web push, WNS) host allow-list per platform: a foreign endpoint must never be stored and later called by the server.
			// The message is fixed: the token is never echoed.
			if (PushTokenRules.Validate(platform, dto.Token, _webPush.CurrentValue.EffectiveAllowedEndpointHosts, _windows.CurrentValue.EffectiveAllowedHostSuffixes) != null)
				return Bad("Token is not a valid push token for this platform.");
			if (dto.AppVersion is { Length: > MaxAppVersion }) return Bad($"AppVersion is longer than {MaxAppVersion} characters.");
			if (dto.DeviceName is { Length: > MaxDeviceName }) return Bad($"DeviceName is longer than {MaxDeviceName} characters.");

			var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dto.Token))).ToLowerInvariant();
			var appVersion = NullIfBlank(dto.AppVersion);
			var deviceName = NullIfBlank(dto.DeviceName);

			var device = await _db.NotificationDevices.FirstOrDefaultAsync(d => d.TokenHash == hash, ct);
			if (device == null)
			{
				var now = DateTime.UtcNow;
				device = new NotificationDevice
				{
					UserId = userId, Platform = platform, Token = dto.Token, TokenHash = hash,
					AppVersion = appVersion, DeviceName = deviceName, IsActive = true, CreatedAt = now, LastSeenAt = now,
				};
				_db.NotificationDevices.Add(device);

				// A new token never takes a user past MaxActiveDevicesPerUser: the least recently seen device(s) are
				// deactivated in the same save. Re-registering a known token (below) never does this.
				var active = await _db.NotificationDevices
					.Where(d => d.UserId == userId && d.IsActive)
					.OrderBy(d => d.LastSeenAt).ThenBy(d => d.Id)
					.ToListAsync(ct);
				foreach (var old in active.Take(Math.Max(0, active.Count - (MaxActiveDevicesPerUser - 1))))
				{
					old.IsActive = false;
					old.DeactivatedAt = now;
					old.DeactivatedReason = "limit";
				}

				try
				{
					await _db.SaveChangesAsync(ct);
					return Ok(ToDto(device));
				}
				catch (DbUpdateException)
				{
					// Another request registered the same token between our read and our insert (unique TokenHash): take its row instead.
					// Nothing of this attempt is saved, the cap's deactivations included: the token is now a known one.
					_db.ChangeTracker.Clear();
					device = await _db.NotificationDevices.FirstOrDefaultAsync(d => d.TokenHash == hash, ct);
					if (device == null) throw;
				}
			}

			device.UserId = userId;
			device.Platform = platform;
			device.AppVersion = appVersion;
			device.DeviceName = deviceName;
			device.LastSeenAt = DateTime.UtcNow;
			device.IsActive = true;
			device.DeactivatedAt = null;
			device.DeactivatedReason = null;
			await _db.SaveChangesAsync(ct);
			return Ok(ToDto(device));
		}

		/// <summary>The caller's active devices. Never includes a token.</summary>
		[HttpGet("devices")]
		[Authorize]
		[FarmerAccess]
		public async Task<IActionResult> ListDevices(CancellationToken ct)
		{
			var userId = CurrentUserId();
			if (userId == null) return Unauthorized();
			var rows = await _db.NotificationDevices.AsNoTracking()
				.Where(d => d.UserId == userId && d.IsActive)
				.OrderByDescending(d => d.LastSeenAt)
				.Select(d => new { d.Id, d.Platform, d.DeviceName, d.LastSeenAt })
				.ToListAsync(ct);
			return Ok(rows.Select(d => new DeviceDto { Id = d.Id, Platform = d.Platform.ToString(), DeviceName = d.DeviceName, LastSeenAt = d.LastSeenAt }).ToList());
		}

		/// <summary>Deactivates one of the caller's own devices. Someone else's device is indistinguishable from a missing one (404).</summary>
		[HttpDelete("devices/{id:int}")]
		[Authorize]
		[FarmerAccess]
		public async Task<IActionResult> DeleteDevice(int id, CancellationToken ct)
		{
			var userId = CurrentUserId();
			if (userId == null) return Unauthorized();
			var device = await _db.NotificationDevices.FirstOrDefaultAsync(d => d.Id == id && d.UserId == userId, ct);
			if (device == null) return NotFound();
			if (device.IsActive)
			{
				device.IsActive = false;
				device.DeactivatedAt = DateTime.UtcNow;
				device.DeactivatedReason = "user";
				await _db.SaveChangesAsync(ct);
			}
			return NoContent();
		}

		private string? CurrentUserId()
		{
			var id = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
			return string.IsNullOrWhiteSpace(id) ? null : id;
		}

		private static DeviceDto ToDto(NotificationDevice d) =>
			new() { Id = d.Id, Platform = d.Platform.ToString(), DeviceName = d.DeviceName, LastSeenAt = d.LastSeenAt };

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
