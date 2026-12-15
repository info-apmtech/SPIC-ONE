using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Modules;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using SpicAPI.Notifications.Modules;

namespace SpicAPI.Services;

/// <summary>
/// Guest House WhatsApp notifications (booking confirmation, cancellation and check-out, all to the
/// guest's own phone) over the shared SPIC.WhatsApp library and the already registered Meta templates.
///
/// Rules every method follows:
///  - call it only AFTER the booking / cancellation transaction has committed (it re-reads the committed
///    state and refuses to send unless the booking really is Confirmed / Cancelled);
///  - requires valid, non-withdrawn WhatsApp opt-in consent on the booking (GuestHouseWhatsAppConsents) -
///    this applies uniformly to every Guest House message type, not only the newer SDWA templates: a
///    guest who never opted in (or who later opted out) receives no Guest House WhatsApp message at all.
///    Scoped to this module only - Welfare and every other SPIC module's WhatsApp notifications are
///    independent and have no consent requirement;
///  - once per booking and type: the unique row in GuestHouseWhatsAppNotifications is claimed first, so
///    a concurrent or repeated call finds the claim and sends nothing;
///  - it NEVER throws and never touches the booking, payment, allocation or refund data - a WhatsApp
///    problem is only recorded on the notification row and logged.
/// </summary>
public interface IGuestHouseWhatsAppNotifier
{
	/// <summary>Sends room_booking_confirmation for a booking that has just become Confirmed.</summary>
	Task NotifyBookingConfirmedAsync(int bookingId);

	/// <summary>Sends the cancellation message (Tirupathi / T-Nagar template) to the guest phone of a booking the customer just cancelled.</summary>
	Task NotifyBookingCancelledAsync(int bookingId);

	/// <summary>Sends checkout_room (thank-you) to the guest for a booking whose Front Office Check-Out has just been committed.</summary>
	Task NotifyCheckedOutAsync(int bookingId);

	/// <summary>Sends checkin_welcome to the guest for a booking whose Front Office Check-In has just been committed.</summary>
	Task NotifyCheckedInAsync(int bookingId);

	/// <summary>Sends checkout_reminder to the guest ~2 hours before a still-CheckedIn booking's scheduled
	/// Check-Out. Intended to be called from a periodic sweep, not a single user action - claim-once still
	/// guarantees it is only ever sent a single time per booking.</summary>
	Task NotifyCheckOutReminderAsync(int bookingId);
}

public sealed class GuestHouseWhatsAppNotifier : IGuestHouseWhatsAppNotifier
{
	internal const string CheckInDateFormat = "dd-MM-yyyy";

	private readonly AppDbContext _db;
	private readonly IWhatsAppService _whatsApp;
	private readonly IOptionsMonitor<GuestHouseWhatsAppOptions> _options;
	private readonly ILogger<GuestHouseWhatsAppNotifier> _logger;
	private readonly INotificationService _notifications;
	private readonly INotificationModuleSwitch _moduleSwitch;
	private readonly IOptionsMonitor<WhatsAppOptions> _whatsAppOptions;

	public GuestHouseWhatsAppNotifier(
		AppDbContext db,
		IWhatsAppService whatsApp,
		IOptionsMonitor<GuestHouseWhatsAppOptions> options,
		ILogger<GuestHouseWhatsAppNotifier> logger,
		INotificationService notifications,
		INotificationModuleSwitch moduleSwitch,
		IOptionsMonitor<WhatsAppOptions> whatsAppOptions)
	{
		_db = db;
		_whatsApp = whatsApp;
		_options = options;
		_logger = logger;
		_notifications = notifications;
		_moduleSwitch = moduleSwitch;
		_whatsAppOptions = whatsAppOptions;
	}

	public async Task NotifyBookingConfirmedAsync(int bookingId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var b = await LoadAsync(bookingId);
			if (b == null) return;
			if (!await HasValidConsentAsync(bookingId)) return;
			// Confirmation must have really happened (PendingPayment / Cancelled never notify).
			if (b.BookingStatus != GuestHouseBookingStatus.Confirmed)
			{
				_logger.LogInformation("Guest House WhatsApp confirmation skipped for booking {BookingId}: status is {Status}.", bookingId, b.BookingStatus);
				return;
			}
			if (b.CheckInDate == null)
			{
				_logger.LogWarning("Guest House WhatsApp confirmation skipped for booking {BookingId}: no check-in date.", bookingId);
				return;
			}

			var template = options.BookingConfirmation;
			if (!IsConfigured(template, "BookingConfirmation", bookingId)) return;

			await DeliverAsync(bookingId, GuestHouseWhatsAppNotificationType.BookingConfirmation, template, b.GuestPhone,
				new List<string>
				{
					CleanParameter(b.GuestName, "Guest"),                                          // {{1}} guest name (exactly two variables: no room number)
					b.CheckInDate.Value.ToString(CheckInDateFormat, CultureInfo.InvariantCulture)  // {{2}} check-in date
				});
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp booking confirmation for booking {BookingId} failed unexpectedly; the booking is unaffected.", bookingId);
		}
	}

	public async Task NotifyBookingCancelledAsync(int bookingId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var b = await LoadAsync(bookingId);
			if (b == null) return;
			if (!await HasValidConsentAsync(bookingId)) return;
			// Only a booking that is really Cancelled with an approved cancellation record (never a pending,
			// rejected or failed request).
			if (b.BookingStatus != GuestHouseBookingStatus.Cancelled || b.CancellationApproval != GuestHouseCancellationApprovalStatus.Approved)
			{
				_logger.LogInformation("Guest House WhatsApp cancellation message skipped for booking {BookingId}: not a successfully cancelled booking.", bookingId);
				return;
			}

			var kind = ClassifyGuestHouse(b.GuestHouseName);
			if (kind == null)
			{
				_logger.LogWarning("Guest House WhatsApp cancellation alert skipped for booking {BookingId}: guest house {GuestHouse} is neither Tirupathi nor T-Nagar.", bookingId, b.GuestHouseName);
				return;
			}

			var template = kind == GuestHouseKind.Tirupathi ? options.CancellationTirupathi : options.CancellationTNagar;
			if (!IsConfigured(template, kind == GuestHouseKind.Tirupathi ? "CancellationTirupathi" : "CancellationTNagar", bookingId)) return;
			// The recipient is the cancelling customer's registered guest phone (GuestHouseBookingGuest.PhoneNumber),
			// never an admin number. Without one there is nobody to message: skip, the cancellation is unaffected.
			if (string.IsNullOrWhiteSpace(b.GuestPhone))
			{
				_logger.LogWarning("Guest House WhatsApp cancellation message skipped for booking {BookingId}: the booking has no guest phone number.", bookingId);
				return;
			}

			await DeliverAsync(bookingId, GuestHouseWhatsAppNotificationType.CancellationNotice, template, b.GuestPhone,
				new List<string> { CleanParameter(b.BookingReference, bookingId.ToString(CultureInfo.InvariantCulture)) }); // {{1}} booking id
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp cancellation alert for booking {BookingId} failed unexpectedly; the cancellation is unaffected.", bookingId);
		}
	}

	public async Task NotifyCheckedOutAsync(int bookingId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var b = await LoadAsync(bookingId);
			if (b == null) return;
			if (!await HasValidConsentAsync(bookingId)) return;
			// Check-Out must really be committed: only a Completed booking (never CheckedIn / Confirmed / Cancelled).
			if (b.BookingStatus != GuestHouseBookingStatus.Completed)
			{
				_logger.LogInformation("Guest House WhatsApp checkout message skipped for booking {BookingId}: status is {Status}.", bookingId, b.BookingStatus);
				return;
			}

			var template = options.CheckOutRoom;
			if (!IsConfigured(template, "CheckOutRoom", bookingId)) return;

			// Recipient is the guest's own PhoneNumber (GuestHouseBookingGuest), never the booker / admin.
			await DeliverAsync(bookingId, GuestHouseWhatsAppNotificationType.CheckOutThankYou, template, b.GuestPhone,
				new List<string> { CleanParameter(b.GuestName, "Guest") }); // {{1}} guest name
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp checkout message for booking {BookingId} failed unexpectedly; the check-out is unaffected.", bookingId);
		}
	}

	public async Task NotifyCheckedInAsync(int bookingId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var b = await LoadAsync(bookingId);
			if (b == null) return;
			if (!await HasValidConsentAsync(bookingId)) return;
			// Check-In must really be committed: only a CheckedIn booking (never Confirmed / Completed / Cancelled).
			if (b.BookingStatus != GuestHouseBookingStatus.CheckedIn)
			{
				_logger.LogInformation("Guest House WhatsApp check-in message skipped for booking {BookingId}: status is {Status}.", bookingId, b.BookingStatus);
				return;
			}

			var template = options.CheckInWelcome;
			if (!IsConfigured(template, "CheckInWelcome", bookingId)) return;

			// Recipient is the guest's own PhoneNumber (GuestHouseBookingGuest), never the booker / admin.
			await DeliverAsync(bookingId, GuestHouseWhatsAppNotificationType.CheckInWelcome, template, b.GuestPhone,
				new List<string> { CleanParameter(b.GuestName, "Guest") }); // {{1}} guest name
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp check-in message for booking {BookingId} failed unexpectedly; the check-in is unaffected.", bookingId);
		}
	}

	public async Task NotifyCheckOutReminderAsync(int bookingId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var b = await LoadAsync(bookingId);
			if (b == null) return;
			if (!await HasValidConsentAsync(bookingId)) return;
			// Only while genuinely still Checked-In - never after an actual Check-Out or a Cancellation,
			// and never for a booking that merely looks eligible from stale caller-side data.
			if (b.BookingStatus != GuestHouseBookingStatus.CheckedIn)
			{
				_logger.LogInformation("Guest House WhatsApp checkout reminder skipped for booking {BookingId}: status is {Status}.", bookingId, b.BookingStatus);
				return;
			}

			var template = options.CheckOutReminder;
			if (!IsConfigured(template, "CheckOutReminder", bookingId)) return;

			// Recipient is the guest's own PhoneNumber (GuestHouseBookingGuest), never the booker / admin.
			await DeliverAsync(bookingId, GuestHouseWhatsAppNotificationType.CheckOutReminder, template, b.GuestPhone,
				new List<string> { CleanParameter(b.GuestName, "Guest") }); // {{1}} guest name
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp checkout reminder for booking {BookingId} failed unexpectedly; the booking is unaffected.", bookingId);
		}
	}

	// ---- the switch -------------------------------------------------------------------------------

	/// <summary>
	/// The last step, after the business rules: who, which template, language and parameters are decided above.
	/// Switch off (Notifications:Modules:GuestHouse absent or false): the old path, unless the outbox already owns this
	/// message (it was queued or sent while the switch was on). Switch on: the notification library, unless the old path
	/// already sent it or is sending it, or the library cannot reproduce the message exactly (then the old path sends it).
	/// </summary>
	private async Task DeliverAsync(int bookingId, GuestHouseWhatsAppNotificationType type, GuestHouseWhatsAppTemplate template, string? recipient, List<string> parameters)
	{
		if (_moduleSwitch.IsOn(NotificationModules.GuestHouse) && await TryQueueAsync(bookingId, type, template, recipient, parameters))
			return;
		await SendOldPathAsync(bookingId, type, template, recipient, parameters);
	}

	private async Task SendOldPathAsync(int bookingId, GuestHouseWhatsAppNotificationType type, GuestHouseWhatsAppTemplate template, string? recipient, List<string> parameters)
	{
		var key = WhatsAppMoveGuard.GuestHouseKey(bookingId, type.ToString());
		if (await WhatsAppMoveGuard.OutboxHasAsync(_db, NotificationModules.GuestHouse, key, null, _logger, CancellationToken.None))
		{
			_logger.LogInformation("Guest House WhatsApp {Type} for booking {BookingId} is already in the notification outbox; not sent again.", type, bookingId);
			return;
		}
		await SendOnceAsync(bookingId, type, template, recipient, parameters);
	}

	/// <summary>
	/// True when the event is handled by the switched-on path: queued (or requeued after a Failed / NotSent row, the
	/// library's rule), already present, skipped because the old path owns it, or not queued because the outbox could not
	/// be reached (logged; never sent twice). False when the old path must send this one message: the library cannot hand
	/// Meta the same number, or it rejects the request. Never throws.
	/// </summary>
	private async Task<bool> TryQueueAsync(int bookingId, GuestHouseWhatsAppNotificationType type, GuestHouseWhatsAppTemplate template, string? recipient, List<string> parameters)
	{
		try
		{
			var old = await _db.GuestHouseWhatsAppNotifications.AsNoTracking()
				.Where(n => n.GuestHouseBookingId == bookingId && n.NotificationType == type)
				.Select(n => (GuestHouseWhatsAppNotificationStatus?)n.Status)
				.FirstOrDefaultAsync();
			// Sent, or Sending (in flight, or a crash mid-call: the old path never resends it either).
			if (old != null && old != GuestHouseWhatsAppNotificationStatus.Failed)
			{
				_logger.LogInformation("Guest House WhatsApp {Type} for booking {BookingId} was already sent by the old path; not queued.", type, bookingId);
				return true;
			}
		}
		catch (Exception ex)
		{
			// Without this answer a queued message could repeat one the old path sent: nothing is sent.
			_logger.LogWarning("Guest House WhatsApp {Type} for booking {BookingId} not queued: the old notification table could not be read ({ExceptionType}).", type, bookingId, ex.GetType().Name);
			return true;
		}

		// The old path hands Meta WhatsAppService.NormalizePhoneNumber(raw) once. The library stores that same value and the
		// service normalises it again, which only changes a number that still starts with "00" (typed "0000..."): such a
		// message goes by the old path so Meta gets the same digits.
		var countryCode = _whatsAppOptions.CurrentValue.DefaultCountryCode;
		var normalised = WhatsAppService.NormalizePhoneNumber(recipient, countryCode);
		if (normalised != null && WhatsAppService.NormalizePhoneNumber(normalised, countryCode) != normalised)
		{
			_logger.LogWarning("Guest House WhatsApp {Type} for booking {BookingId} cannot be queued with the same number; it is sent directly.", type, bookingId);
			return false;
		}

		var request = new NotificationRequest
		{
			PhoneNumbers = new() { recipient ?? "" },
			PhoneFormat = NotificationPhoneFormat.International,
			Channels = new() { NotificationChannelKind.WhatsApp },
			WhatsAppTemplate = new WhatsAppTemplateInput(template.TemplateName, template.LanguageCode, new List<string>(parameters)),
			Title = "Guest House: " + type,
			SourceModule = NotificationModules.GuestHouse,
			SourceKey = WhatsAppMoveGuard.GuestHouseKey(bookingId, type.ToString()),
		};
		try
		{
			// No db argument: the library's own scope saves at once; the unique (module, key, channel, recipient) index
			// makes a concurrent second enqueue a no-op. The old table is not written.
			var receipt = await _notifications.EnqueueAsync(request, null, CancellationToken.None);
			if (receipt.Created + receipt.Requeued + receipt.AlreadyPresent == 0)
				_logger.LogWarning("Guest House WhatsApp {Type} for booking {BookingId} not queued: the guest phone number is not usable.", type, bookingId);
			return true;
		}
		catch (ArgumentException ex)
		{
			_logger.LogWarning("Guest House WhatsApp {Type} for booking {BookingId} was rejected by the notification library ({ExceptionType}); it is sent directly.", type, bookingId, ex.GetType().Name);
			return false;
		}
		catch (Exception ex)
		{
			// It may have been stored before the failure: the old path does not send it as well.
			_logger.LogError("Guest House WhatsApp {Type} for booking {BookingId} could not be queued ({ExceptionType}); the booking is unaffected.", type, bookingId, ex.GetType().Name);
			return true;
		}
	}

	// ---- claim, send, record (the old path) --------------------------------------------------------

	private async Task SendOnceAsync(int bookingId, GuestHouseWhatsAppNotificationType type, GuestHouseWhatsAppTemplate template, string? recipient, List<string> parameters)
	{
		var row = await ClaimAsync(bookingId, type, template.TemplateName, recipient);
		if (row == null) return; // already sent / being sent by someone else

		WhatsAppMessageResponse result;
		try
		{
			// CancellationToken.None on purpose: a client disconnect must not abandon a claimed send half-way.
			result = await _whatsApp.SendTemplateAsync(new WhatsAppTemplateMessageRequest
			{
				To = recipient ?? "",
				TemplateName = template.TemplateName,
				LanguageCode = template.LanguageCode,
				BodyParameters = parameters
			}, CancellationToken.None);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Guest House WhatsApp {Type} send for booking {BookingId} threw.", type, bookingId);
			result = WhatsAppMessageResponse.Fail("The WhatsApp send failed unexpectedly.");
		}

		row.AttemptCount += 1;
		row.UpdatedAt = DateTime.Now;
		if (result.Success)
		{
			row.Status = GuestHouseWhatsAppNotificationStatus.Sent;
			row.MessageId = result.MessageId;
			row.SentAt = DateTime.Now;
			row.ErrorMessage = null;
			row.ErrorCode = null;
		}
		else
		{
			row.Status = GuestHouseWhatsAppNotificationStatus.Failed;
			row.ErrorMessage = Truncate(result.ErrorMessage ?? "WhatsApp send failed.", 1000);
			row.ErrorCode = result.ErrorCode;
			_logger.LogWarning("Guest House WhatsApp {Type} for booking {BookingId} was not sent: {Error}", type, bookingId, row.ErrorMessage);
		}

		try
		{
			await _db.SaveChangesAsync();
		}
		catch (Exception ex)
		{
			// The message may already be with Meta; the row stays Sending (never auto-resent) rather than risking a duplicate.
			_logger.LogError(ex, "Could not record the outcome of Guest House WhatsApp {Type} for booking {BookingId}.", type, bookingId);
		}
		finally
		{
			_db.Entry(row).State = EntityState.Detached;
		}
	}

	/// <summary>
	/// Claims the right to send. Returns the (tracked, Sending) row for the single winner, or null for everyone
	/// else. The unique (booking, type) index makes the INSERT the atomic claim; a Failed row is re-claimed with
	/// a single conditional UPDATE so two retries cannot both win.
	/// </summary>
	private async Task<GuestHouseWhatsAppNotification?> ClaimAsync(int bookingId, GuestHouseWhatsAppNotificationType type, string templateName, string? recipient)
	{
		var existing = await _db.GuestHouseWhatsAppNotifications.AsNoTracking()
			.Where(n => n.GuestHouseBookingId == bookingId && n.NotificationType == type)
			.Select(n => new { n.Id, n.Status })
			.FirstOrDefaultAsync();

		if (existing != null)
		{
			if (existing.Status != GuestHouseWhatsAppNotificationStatus.Failed)
				return null; // Sent, or another request is sending it right now

			var won = await _db.GuestHouseWhatsAppNotifications
				.Where(n => n.Id == existing.Id && n.Status == GuestHouseWhatsAppNotificationStatus.Failed)
				.ExecuteUpdateAsync(s => s
					.SetProperty(n => n.Status, GuestHouseWhatsAppNotificationStatus.Sending)
					.SetProperty(n => n.TemplateName, templateName)
					.SetProperty(n => n.Recipient, Truncate(recipient, 40))
					.SetProperty(n => n.UpdatedAt, DateTime.Now));
			return won == 1 ? await _db.GuestHouseWhatsAppNotifications.FirstAsync(n => n.Id == existing.Id) : null;
		}

		var row = new GuestHouseWhatsAppNotification
		{
			GuestHouseBookingId = bookingId,
			NotificationType = type,
			TemplateName = templateName,
			Recipient = Truncate(recipient, 40),
			Status = GuestHouseWhatsAppNotificationStatus.Sending,
			CreatedAt = DateTime.Now,
			UpdatedAt = DateTime.Now
		};
		_db.GuestHouseWhatsAppNotifications.Add(row);
		try
		{
			await _db.SaveChangesAsync();
			return row;
		}
		catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
		{
			// A concurrent request claimed it between our check and insert.
			_db.Entry(row).State = EntityState.Detached;
			return null;
		}
		catch
		{
			_db.Entry(row).State = EntityState.Detached;
			throw;
		}
	}

	// ---- helpers ---------------------------------------------------------------------------------

	private sealed record CommittedBooking(
		GuestHouseBookingStatus BookingStatus, string? BookingReference, DateTime? CheckInDate, string? GuestName, string? GuestPhone,
		string GuestHouseName, GuestHouseCancellationApprovalStatus? CancellationApproval);

	// Re-read the committed state (no tracking, so nothing the controller has in memory can mislead it).
	private async Task<CommittedBooking?> LoadAsync(int bookingId)
	{
		var b = await _db.GuestHouseBookings.AsNoTracking()
			.Where(x => x.Id == bookingId)
			.Select(x => new CommittedBooking(
				x.BookingStatus,
				x.BookingReference,
				x.CheckInDate,
				x.Guests.OrderBy(g => g.Id).Select(g => g.GuestName).FirstOrDefault(),
				x.Guests.OrderBy(g => g.Id).Select(g => g.PhoneNumber).FirstOrDefault(),
				x.GuestHouse != null ? x.GuestHouse.Name : "",
				x.Cancellation != null ? x.Cancellation.ApprovalStatus : (GuestHouseCancellationApprovalStatus?)null))
			.FirstOrDefaultAsync();
		if (b == null)
			_logger.LogWarning("Guest House WhatsApp notification skipped: booking {BookingId} not found.", bookingId);
		return b;
	}

	private async Task<bool> HasValidConsentAsync(int bookingId)
	{
		try
		{
			var hasConsent = await _db.GuestHouseWhatsAppConsents.AsNoTracking()
				.AnyAsync(c => c.GuestHouseBookingId == bookingId && c.ConsentGiven && c.OptedOutAt == null);
			if (!hasConsent)
				_logger.LogInformation("Guest House WhatsApp notification skipped for booking {BookingId}: valid opt-in consent is absent or withdrawn.", bookingId);
			return hasConsent;
		}
		catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
		{
			_logger.LogWarning("Guest House WhatsApp notification skipped for booking {BookingId}: GuestHouseWhatsAppConsents table is not migrated yet.", bookingId);
			return false;
		}
	}

	private bool IsConfigured(GuestHouseWhatsAppTemplate template, string key, int bookingId)
	{
		if (!string.IsNullOrWhiteSpace(template.TemplateName) && !string.IsNullOrWhiteSpace(template.LanguageCode))
			return true;
		_logger.LogWarning("Guest House WhatsApp notification skipped for booking {BookingId}: GuestHouseWhatsApp:{Key} needs both TemplateName and the exact registered LanguageCode.", bookingId, key);
		return false;
	}

	internal enum GuestHouseKind { Tirupathi, TNagar }

	/// <summary>Guest house names are master data ("Tirupathi Guest House", "T-Nagar Guest House"); matched ignoring case and punctuation.</summary>
	internal static GuestHouseKind? ClassifyGuestHouse(string? name)
	{
		var n = Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]", "");
		if (n.Contains("tirupathi") || n.Contains("tirupati")) return GuestHouseKind.Tirupathi;
		if (n.Contains("tnagar")) return GuestHouseKind.TNagar;
		return null;
	}

	/// <summary>Meta rejects empty parameters and parameters with line breaks / tabs / runs of spaces.</summary>
	internal static string CleanParameter(string? value, string fallback)
	{
		var cleaned = Regex.Replace(value ?? "", @"\s+", " ").Trim();
		return cleaned.Length == 0 ? fallback : Truncate(cleaned, 100)!;
	}

	private static string? Truncate(string? value, int max) =>
		value == null || value.Length <= max ? value : value.Substring(0, max);
}
