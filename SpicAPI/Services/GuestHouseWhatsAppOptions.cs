namespace SpicAPI.Services;

/// <summary>
/// Bound from the "GuestHouseWhatsApp" configuration section. Meta credentials live in the separate
/// "WhatsApp" section (SPIC.WhatsApp); this section only says WHICH registered templates to use and WHO
/// the SDWA Admin is. Nothing here is hardcoded in code: an empty value means "not configured" and the
/// notification is skipped (logged), never guessed.
/// </summary>
public sealed class GuestHouseWhatsAppOptions
{
	public const string SectionName = "GuestHouseWhatsApp";

	/// <summary>Master switch. False = no Guest House WhatsApp message is ever claimed or sent.</summary>
	public bool Enabled { get; set; } = true;

	/// <summary>Explicit activation flag for GuestHouseCheckOutReminderSweepService (disabled by default).</summary>
	public bool CheckOutReminderSweepEnabled { get; set; } = false;

	/// <summary>Guest booking confirmation. Body (exactly two variables): {{1}} guest name, {{2}} check-in date dd-MM-yyyy.</summary>
	public GuestHouseWhatsAppTemplate BookingConfirmation { get; set; } = new() { TemplateName = "room_booking_confirmation" };

	/// <summary>Cancellation message to the guest for a cancelled Tirupathi booking. Body: {{1}} booking reference.</summary>
	public GuestHouseWhatsAppTemplate CancellationTirupathi { get; set; } = new() { TemplateName = "room_cancellation_tirupathi" };

	/// <summary>Cancellation message to the guest for a cancelled T-Nagar booking. Body: {{1}} booking reference.</summary>
	public GuestHouseWhatsAppTemplate CancellationTNagar { get; set; } = new() { TemplateName = "room_cancellation_tnagar" };

	/// <summary>Guest thank-you after Check-Out. Body: {{1}} guest name.</summary>
	public GuestHouseWhatsAppTemplate CheckOutRoom { get; set; } = new() { TemplateName = "checkout_room" };

	/// <summary>Guest welcome message after Front Office Check-In. Body: {{1}} guest name.</summary>
	public GuestHouseWhatsAppTemplate CheckInWelcome { get; set; } = new() { TemplateName = "checkin_welcome" };

	/// <summary>Guest reminder ~2 hours before scheduled Check-Out, sent once per booking while it is
	/// still Checked-In. Body: {{1}} guest name. NOT YET REGISTERED with Meta - LanguageCode is
	/// deliberately left empty (skips sending, same as any other unconfigured template here) until the
	/// real template is approved in WhatsApp Manager and this is configured.</summary>
	public GuestHouseWhatsAppTemplate CheckOutReminder { get; set; } = new() { TemplateName = "checkout_reminder" };
}

/// <summary>A registered Meta template. The language code must match the one registered in WhatsApp Manager exactly.</summary>
public sealed class GuestHouseWhatsAppTemplate
{
	public string TemplateName { get; set; } = "";

	/// <summary>Exact registered language code (e.g. "en", "en_US"). Deliberately has no default: it is not guessed.</summary>
	public string LanguageCode { get; set; } = "";
}
