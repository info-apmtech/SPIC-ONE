using SPIC.Core.Entities;
using SPIC.MauiBlazorApp.Shared.Components.NotificationAdmin;
using SPIC.MauiBlazorApp.Shared.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// The notification admin page's wiring (plan 3, task 5): the menu entry exists and is keyed to the NotificationAdmin
/// page, the route is guarded by that key, and the small text helpers behind the screen (labels, local-day to UTC)
/// say what the brief promises. The Razor components themselves are checked in the browser by the controller.
/// </summary>
internal static class NotificationAdminUiTests
{
	public static void Run()
	{
		Console.WriteLine("NotificationAdminUi");

		Nav_EntryRegistered();
		Route_GuardedByPermission();
		Text_Labels();
		Text_DayRangeIsUtcAndExclusive();
	}

	private static void Nav_EntryRegistered()
	{
		var entry = ShellNavigation.Find("NotificationAdmin");
		Check.That("Nav_EntryRegistered: ShellNavigation has the NotificationAdmin entry", entry is not null);
		if (entry is null) return;

		Check.Equal("Nav_EntryRegistered: href", "/NotificationAdmin", entry.Href);
		Check.Equal("Nav_EntryRegistered: keyed by the NotificationAdmin page", nameof(PagePermission.NotificationAdmin), entry.PermissionKey);
		Check.Equal("Nav_EntryRegistered: label", "Notifications", entry.Label);
		Check.Equal("Nav_EntryRegistered: icon", "bi-bell", entry.Icon);
		Check.That("Nav_EntryRegistered: never takes a tab-bar or rail slot", entry.MoreOnly);
		Check.Equal("Nav_EntryRegistered: the path highlights its own entry", "NotificationAdmin", ShellNavigation.ActiveKey("/NotificationAdmin?tab=clients"));

		var admin = TestLogin.As(AppRole.Admin, "Dashboard.View");
		Check.That("Nav_EntryRegistered: Admin sees it in the More sheet", ShellNavigation.MoreItems(admin).Any(t => t.Key == "NotificationAdmin"));
		var mdo = TestLogin.As(AppRole.MDO, "Dashboard.View");
		Check.That("Nav_EntryRegistered: an MDO without the key does not", !ShellNavigation.MoreItems(mdo).Any(t => t.Key == "NotificationAdmin"));
	}

	private static void Route_GuardedByPermission()
	{
		var without = RouteAccess.Decide(TestLogin.As(AppRole.MDO, "Dashboard.View"), "/NotificationAdmin", dataExplorerAuthorizedId: null);
		Check.That("Route_GuardedByPermission: an MDO whose designation lacks the key is turned away", !without.Allowed);
		Check.That("Route_GuardedByPermission: ... and sent somewhere else", !string.IsNullOrEmpty(without.RedirectTo) && !string.Equals(without.RedirectTo, "/NotificationAdmin", StringComparison.OrdinalIgnoreCase), without.RedirectTo ?? "(none)");

		var withKey = RouteAccess.Decide(TestLogin.As(AppRole.MDO, "NotificationAdmin.View"), "/NotificationAdmin", dataExplorerAuthorizedId: null);
		Check.That("Route_GuardedByPermission: NotificationAdmin.View opens it", withKey.Allowed);

		var withTab = RouteAccess.Decide(TestLogin.As(AppRole.MDO, "NotificationAdmin.View"), "/NotificationAdmin?tab=devices", dataExplorerAuthorizedId: null);
		Check.That("Route_GuardedByPermission: the ?tab= query does not change the decision", withTab.Allowed);

		var admin = RouteAccess.Decide(TestLogin.As(AppRole.Admin, "Dashboard.View"), "/NotificationAdmin", dataExplorerAuthorizedId: null);
		Check.That("Route_GuardedByPermission: Admin opens it", admin.Allowed);

		var superAdmin = RouteAccess.Decide(TestLogin.As(AppRole.SuperAdmin, ""), "/NotificationAdmin", dataExplorerAuthorizedId: null);
		Check.That("Route_GuardedByPermission: SuperAdmin opens it", superAdmin.Allowed);

		var open = TestLogin.As(AppRole.MDO, "NotificationAdmin.View");
		Check.That("Route_GuardedByPermission: the page's own access check (CanAccess) agrees", open.CanAccess(PagePermission.NotificationAdmin));
		Check.That("Route_GuardedByPermission: ... and refuses without the key", !TestLogin.As(AppRole.MDO, "Dashboard.View").CanAccess(PagePermission.NotificationAdmin));
	}

	private static void Text_Labels()
	{
		Check.Equal("Text_Labels: NotSent reads Not sent", "Not sent", NaText.Status(NotificationStatus.NotSent));
		Check.Equal("Text_Labels: Unknown stays Unknown", "Unknown", NaText.Status(NotificationStatus.Unknown));
		Check.Equal("Text_Labels: SMS", "SMS", NaText.Channel(NotificationChannelKind.Sms));
		Check.That("Text_Labels: every channel has its own label", NaText.Channels.Select(NaText.Channel).Distinct().Count() == NaText.Channels.Length);
		Check.That("Text_Labels: the strip lists every status", Enum.GetValues<NotificationStatus>().All(s => NaText.StatusOrder.Contains(s)));
		Check.Equal("Text_Labels: the sensitive sentence is fixed", "Sensitive message: content is not stored and it cannot be resent.", NaText.SensitiveSentence);
		Check.Equal("Text_Labels: the duplicate warning is fixed",
			"This message may already have reached the recipient. Sending it again can deliver it twice. Send it again anyway?", NaText.DuplicateWarning);
	}

	private static void Text_DayRangeIsUtcAndExclusive()
	{
		var day = new DateOnly(2026, 12, 13);
		var from = NaText.DayStartUtc(day);
		var to = NaText.NextDayStartUtc(day);
		Check.That("Text_DayRange: both are UTC", from?.Kind == DateTimeKind.Utc && to?.Kind == DateTimeKind.Utc);
		Check.That("Text_DayRange: 'to' is the start of the next local day (exclusive)", from is { } f && to is { } t && t - f >= TimeSpan.FromHours(23) && t - f <= TimeSpan.FromHours(25));
		Check.That("Text_DayRange: no day gives no bound", NaText.DayStartUtc(null) is null && NaText.NextDayStartUtc(null) is null);
		Check.Equal("Text_DayRange: an <input type=date> value parses", new DateOnly(2026, 12, 13), NaText.ParseDay("2026-12-13"));
		Check.That("Text_DayRange: junk does not", NaText.ParseDay("13/12/2026") is null && NaText.ParseDay("") is null);
	}
}
