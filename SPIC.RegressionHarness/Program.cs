namespace SPIC.RegressionHarness;

internal static class Program
{
	private static int Main()
	{
		AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
		Console.WriteLine("SPIC regression harness");
		Console.WriteLine("========================");
		Console.WriteLine();

		// Every importer routes its master matching through these two types, so they
		// are the highest-leverage checks in the repository: a regression here silently
		// reappears in all eleven bulk upload flows at once.
		MasterNormalizerTests.Run();
		Console.WriteLine();
		MissingMasterCollectorTests.Run();
		Console.WriteLine();
		IfmsDealerIdentityAndDuplicateTests.Run();
		Console.WriteLine();

		// Role -> authorization model, the bypass sets and the OpenAccess list: pure
		// data, so the Designation-based access rules can be asserted without a server.
		PageAuthorizationTests.Run();
		Console.WriteLine();

		// Data Explorer access rule shared by the UI and the API.
		DataExplorerAuthorizationTests.Run();
		Console.WriteLine();

		// Guest House single and multi-record inventory availability, holding windows,
		// serialization detection, cancellations, check-in, check-out and allocations.
		GuestHouseInventoryTests.Run();
		Console.WriteLine();

		// Guest House Master / Book a Room / My Bookings: independent permissions, route mapping,
		// menu visibility and the server-side filter on the booking API.
		GuestHousePermissionTests.Run();
		Console.WriteLine();

		// Receptionist state scope on the booking API (houses / availability / rooms / book).
		GuestHouseReceptionistScopeTests.Run();
		Console.WriteLine();

		// Room number is shown only once assigned at check-in (Booking Preview, My Bookings, Booking Details).
		GuestHouseRoomNumberDisplayTests.Run();
		Console.WriteLine();

		// Employee Stay shows "Booked"; Dealer Paid / Pending / Failed / Refunded unchanged (display only).
		GuestHousePaymentBadgeTests.Run();
		Console.WriteLine();

		// My Bookings: Cancel Booking hidden once CheckedIn / Completed / Cancelled.
		GuestHouseMyBookingsCancelButtonTests.Run();
		Console.WriteLine();

		// One booking = one room = one bill: real controller actions on an InMemory database
		// with a stubbed Razorpay service (no real payment, no real database).
		GuestHouseSingleRoomBookingTests.Run();
		Console.WriteLine();

		// Guest House Instant Cancellation and Manual Refund safeguards:
		// immediate room release, zero refund for unpaid/complimentary, pending manual refund for paid,
		// Razorpay race protection, and strict SDWA Admin manual refund completion.
		GuestHouseInstantCancellationAndRefundTests.Run();
		Console.WriteLine();

		// SDWA Guest House WhatsApp notifications: booking confirmation (Pay After Stay + Razorpay verify) and
		// Tirupathi / T-Nagar cancellation alerts to the SDWA Admin; once-only, failure-safe.
		GuestHouseWhatsAppNotificationTests.Run();
		Console.WriteLine();

		// SDWA Welfare Scheme WhatsApp notifications (shared notification table): submitted, pending RM / SM / DGM-MD&CS,
		// SDWA Admin and the final dealer approval message; recipients, templates, cycles, duplicates and failures.
		WelfareWhatsAppNotificationTests.Run();
		Console.WriteLine();

		// Late check-out grace period + extra-day charge, payment gate, invoice line, overdue-room protection.
		GuestHouseLateCheckOutTests.Run();
		Console.WriteLine();

		// Front Office Booking Details: current + future Confirmed/CheckedIn bookings, one row per booking.
		GuestHouseFrontOfficeBookingListTests.Run();
		Console.WriteLine();

		// SDWA remaining corrections: free rooms, multiple food bills, Credit settlement, bill-only guest/GST edit, FO cancel.
		GuestHouseSdwaCorrectionsTests.Run();
		Console.WriteLine();

		// GPS Settings entity, DTOs, controller authorization, and role access.
		GpsSettingsTests.Run();
		Console.WriteLine();
		ComplianceTests.Run();
		Console.WriteLine();
		NotificationModelTests.Run();
		Console.WriteLine();
		NotificationEnqueueTests.Run();
		Console.WriteLine();
		NotificationAdminTests.Run();
		Console.WriteLine();
		NotificationDispatchTests.Run();
		Console.WriteLine();
		NotificationEmailChannelTests.Run();
		Console.WriteLine();
		NotificationSmsChannelTests.Run();
		Console.WriteLine();
		NotificationWhatsAppChannelTests.Run();
		Console.WriteLine();
		NotificationPushBaseTests.Run();
		Console.WriteLine();
		NotificationFcmChannelTests.Run();
		NotificationApnsChannelTests.Run();
		Console.WriteLine();
		NotificationWebPushChannelTests.Run();
		Console.WriteLine();
		NotificationWnsChannelTests.Run();
		Console.WriteLine();
		NotificationPushWiringTests.Run();
		Console.WriteLine();
		NotificationReceiptPostgresTests.Run();
		Console.WriteLine();
		NotificationQueuePostgresTests.Run();
		Console.WriteLine();
		NotificationRecipientPostgresTests.Run();
		Console.WriteLine();
		NotificationAdminPostgresTests.Run();
		Console.WriteLine();
		NotificationOutsideApiTests.Run();
		Console.WriteLine();
		NotificationAdminApiTests.Run();
		Console.WriteLine();
		NotificationAdminUiTests.Run();
		Console.WriteLine();
		NotificationDeviceTests.Run();
		Console.WriteLine();
		NotificationWiringTests.Run();
		Console.WriteLine();
		ModuleMoveEmailTests.Run();
		Console.WriteLine();
		ModuleMoveComplianceTests.Run();
		Console.WriteLine();
		ModuleMoveGuestHouseTests.Run();
		Console.WriteLine();
		ModuleMoveWelfareTests.Run();
		Console.WriteLine();
		ModuleMoveFarmerOtpTests.Run();
		Console.WriteLine();
		ModuleMoveIfmsTests.Run();
		Console.WriteLine();
		ModuleMoveWiringTests.Run();
		Console.WriteLine();
		MultiRegionHqTests.Run();
		SessionClockTests.Run();
		Console.WriteLine();

		// PageGuard's route decision (RouteAccess), shared with the Help Desk.
		RouteAccessTests.Run();
		Console.WriteLine();

		// Help Desk: guide format, library, visibility, coverage, translation, voice, review.
		HelpParserTests.Run();
		HelpLibraryTests.Run();
		HelpCatalogTests.Run();
		HelpCoverageTests.Run();
		HelpTranslationTests.Run();
		HelpSpeechTests.Run();
		HelpReviewStatusTests.Run();
		HelpReviewApplierTests.Run();
		HelpImportTests.Run();
		HelpParserV2Tests.Run();
		HelpBlocksTests.Run();
		HelpV2TranslationTests.Run();
		HelpMarkdownTests.Run();
		HelpPathsTests.Run();
		HelpCoverageV2Tests.Run();
		HelpFeedbackTests.Run();
		HelpCatalogV2Tests.Run();
		HelpReviewFixTests.Run();
		Console.WriteLine();

		// Farmer portal (docs/farmer-portal.md): OTP sign-in rules and the farmer profile.
		FarmerPortalAuthTests.Run();
		FarmerPortalRouteTests.Run();
		FarmerPortalUiTests.Run();
		FarmerPortalConnectTests.Run();
		FarmerPortalTrendsTests.Run();
		FarmerPortalFertilizerTests.Run();
		FarmerPortalAssistantTests.Run();
		FarmerPortalLeafCheckTests.Run();
		FarmerPortalYieldTests.Run();
		FarmerPortalHardeningTests.Run();
		FarmerPortalRecheckTests.Run();
		Console.WriteLine();

		// Brochure languages (V47): language master, one PDF per language, legacy single-PDF mirror.
		LibraryBrochureLanguageTests.Run();
		FarmerPortalSignupTests.Run();
		FarmerOtpApmGatewayTests.Run();

		// WhatsApp Cloud API integration (SPIC.WhatsApp): webhook verify / signature / events and sending.
		WhatsAppTests.Run();
		Console.WriteLine();

		// Usage Summary + Developer Metrics (V45_MetricsAnalytics): percentiles, histograms, rollups, active users.
		MetricsAnalyticsTests.Run();
		Console.WriteLine();

		// Publicity "Support All Locations in One Request" on isolated PostgreSQL.
		PublicityMultiLocationTests.Run();
		Console.WriteLine();

		// Publicity Note Approval visibility & Conditional Damaged Condition proof upload.
		PublicityTrackingSecurityTests.Run();
		Console.WriteLine();

		// SDWA Generate Bill invoice column order, room description cleanup, late checkout merge, discount display.
		GuestHouseInvoiceConsolidationTests.Run();
		Console.WriteLine();

		// Pannai Seithi per-subscriber Start Month bi-monthly scheduling (6 / 12 / 18 issues).
		PannaiSeithiIssueScheduleTests.Run();
		Console.WriteLine();

		IssueTrackerTests.Run();

		return Check.Report("Total");
	}
}
