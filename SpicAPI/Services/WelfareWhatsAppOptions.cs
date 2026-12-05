namespace SpicAPI.Services;

/// <summary>
/// Bound from the "WelfareWhatsApp" configuration section. Meta credentials live in the separate "WhatsApp"
/// section (SPIC.WhatsApp); this section only says WHICH registered templates to use. Nothing is hardcoded in
/// code: an empty template name or language code means "not configured" and that notification is skipped
/// (logged), never guessed.
/// </summary>
public sealed class WelfareWhatsAppOptions
{
	public const string SectionName = "WelfareWhatsApp";

	/// <summary>Master switch. False = no Welfare Scheme WhatsApp message is ever claimed or sent.</summary>
	public bool Enabled { get; set; } = true;

	/// <summary>Dealer WhatsApp number on a new submission or resubmission. Body: {{1}} scheme display name.</summary>
	public WelfareWhatsAppTemplate SchemeSubmitted { get; set; } = new() { TemplateName = "welfare_scheme_submitted" };

	/// <summary>RM official numbers after MO approval. No body parameters.</summary>
	public WelfareWhatsAppTemplate PendingRm { get; set; } = new() { TemplateName = "welfare_pending_rm" };

	/// <summary>SM/SMM official numbers after RM approval. No body parameters.</summary>
	public WelfareWhatsAppTemplate PendingSmm { get; set; } = new() { TemplateName = "welfare_pending_smm" };

	/// <summary>DGM-MD&amp;CS (SDWA permission holders) official numbers after SM approval. No body parameters.</summary>
	public WelfareWhatsAppTemplate PendingHodMdcs { get; set; } = new() { TemplateName = "welfare_pending_hod_mdcs" };

	/// <summary>SDWA Admin official numbers after DGM-MD&amp;CS approval. Body: {{1}} the recipient's name ("Dear {{1}}").</summary>
	public WelfareWhatsAppTemplate ApprovedSdwaAdmin { get; set; } = new() { TemplateName = "welfare_scheme_approved_sdwa_admin" };

	/// <summary>Dealer WhatsApp number after the FINAL SDWA Admin approval only. Body: {{1}} scheme display name.</summary>
	public WelfareWhatsAppTemplate SchemeApproved { get; set; } = new() { TemplateName = "welfare_scheme_approved" };

	/// <summary>Dealer WhatsApp number after a rejection by any approval level. Body: {{1}} scheme display name.</summary>
	public WelfareWhatsAppTemplate SchemeRejected { get; set; } = new() { TemplateName = "welfare_scheme_rejected" };
}

/// <summary>A registered Meta template. The language code must match the one registered in WhatsApp Manager exactly.</summary>
public sealed class WelfareWhatsAppTemplate
{
	public string TemplateName { get; set; } = "";

	/// <summary>Exact registered language code (e.g. "en", "en_US"). Deliberately has no default: it is not guessed.</summary>
	public string LanguageCode { get; set; } = "";
}
