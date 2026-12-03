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

	/// <summary>SDWA Admin WhatsApp mobile number that receives the cancellation alerts. Empty = alerts are skipped.</summary>
	public string AdminWhatsAppNumber { get; set; } = "";

	/// <summary>Guest booking confirmation. Body (exactly two variables): {{1}} guest name, {{2}} check-in date dd-MM-yyyy.</summary>
	public GuestHouseWhatsAppTemplate BookingConfirmation { get; set; } = new() { TemplateName = "room_booking_confirmation" };

	/// <summary>Admin alert for a cancelled Tirupathi booking. Body: {{1}} booking id.</summary>
	public GuestHouseWhatsAppTemplate CancellationTirupathi { get; set; } = new() { TemplateName = "room_cancellation_tirupathi" };

	/// <summary>Admin alert for a cancelled T-Nagar booking. Body: {{1}} booking id.</summary>
	public GuestHouseWhatsAppTemplate CancellationTNagar { get; set; } = new() { TemplateName = "room_cancellation_tnagar" };

	/// <summary>Guest thank-you after Check-Out. Body: {{1}} guest name.</summary>
	public GuestHouseWhatsAppTemplate CheckOutRoom { get; set; } = new() { TemplateName = "checkout_room" };
}

/// <summary>A registered Meta template. The language code must match the one registered in WhatsApp Manager exactly.</summary>
public sealed class GuestHouseWhatsAppTemplate
{
	public string TemplateName { get; set; } = "";

	/// <summary>Exact registered language code (e.g. "en", "en_US"). Deliberately has no default: it is not guessed.</summary>
	public string LanguageCode { get; set; } = "";
}
