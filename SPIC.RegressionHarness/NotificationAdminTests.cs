using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Notifications;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;
using SpicAPI.Notifications;

namespace SPIC.RegressionHarness;

/// <summary>
/// The notification admin screen's core (plan 3, task 2): the status rules, who may use the page, the paged / filtered list,
/// counts, detail and the four message actions with their audit rows. In-memory database (no row locks: the race tests are
/// the PostgreSQL ones of task 3).
/// </summary>
internal static class NotificationAdminTests
{
	private static readonly NotificationStatus[] AllStatuses = Enum.GetValues<NotificationStatus>();

	public static void Run()
	{
		Console.WriteLine("Notification admin (queries, rules, actions)");

		Rules_Matrix();
		Access_Decide();
		Permission_AppendedAtEnd();
		AdminList_NewestFirstAndPaged();
		AdminList_Filters();
		AdminList_SensitiveSearchMatchesMaskedOnly();
		AdminCounts_IgnoreStatusFilter();
		AdminAction_AllowedAndRefused();
		AdminAction_SensitiveRefused();
		AdminAction_ResendUnknownNeedsConfirmation();
		AdminAction_ResendExpiredClearsPastExpiry();
		AdminDetail_HistoryAndNoAttachmentContent();
	}

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Fx
	{
		private readonly string _dbName = Guid.NewGuid().ToString();

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public NotificationAdminService NewService(AppDbContext db) =>
			new(db, new Monitor<NotificationOptions>(new NotificationOptions()), Array.Empty<INotificationChannel>(), NullLogger<NotificationAdminService>.Instance);

		public void Seed(params NotificationMessage[] rows) { using var db = NewDb(); db.NotificationMessages.AddRange(rows); db.SaveChanges(); }

		public T Query<T>(Func<AppDbContext, T> f) { using var db = NewDb(); return f(db); }

		public NotificationAdminActionResult Apply(Guid id, NotificationAdminMessageAction a, bool confirm = false)
		{
			using var db = NewDb();
			return NewService(db).ApplyAsync(id, a, confirm, "u1", "Admin One", CancellationToken.None).GetAwaiter().GetResult();
		}
	}

	private static NotificationMessage Msg(NotificationStatus status = NotificationStatus.Failed, DateTime? created = null, bool sensitive = false,
		string recipient = "a@x.in", string module = "Test", int? clientId = null, NotificationChannelKind channel = NotificationChannelKind.Email) => new()
	{
		Id = Guid.NewGuid(), Channel = channel, Recipient = recipient, Title = sensitive ? "Sensitive message" : "Hello", Body = sensitive ? null : "Body",
		SourceModule = module, ClientId = clientId, Status = status, Sensitive = sensitive,
		CreatedAt = created ?? DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow.AddHours(1), AttemptCount = 3, RequeueCount = 0,
		ErrorCode = "E", ErrorMessage = "boom", LockedUntil = status == NotificationStatus.Sending ? DateTime.UtcNow.AddMinutes(2) : null,
	};

	private static NotificationAdminQuery Q(Action<NotificationAdminQuery>? edit = null)
	{
		var q = new NotificationAdminQuery { PageSize = 100 };
		edit?.Invoke(q);
		return q;
	}

	private static PageResult<NotificationAdminMessageRowDto> List(Fx fx, NotificationAdminQuery q)
	{
		using var db = fx.NewDb();
		return fx.NewService(db).ListAsync(q, CancellationToken.None).GetAwaiter().GetResult();
	}

	private static NotificationMessageNames Expected(NotificationStatus s) => s switch
	{
		NotificationStatus.Failed or NotificationStatus.NotSent or NotificationStatus.Expired or NotificationStatus.Skipped => new("Resend"),
		NotificationStatus.Unknown => new("MarkSent", "ResendUnknown"),
		NotificationStatus.Queued => new("Cancel"),
		_ => new(),
	};

	private sealed class NotificationMessageNames(params string[] names)
	{
		public string[] Names { get; } = names;
	}

	private static void Rules_Matrix()
	{
		foreach (var s in AllStatuses)
		{
			var got = NotificationAdminRules.ActionsFor(s, false).Select(a => a.ToString()).OrderBy(x => x).ToArray();
			var want = Expected(s).Names.OrderBy(x => x).ToArray();
			Check.That($"Rules_Matrix: {s} -> [{string.Join(",", want)}]", got.SequenceEqual(want), $"got [{string.Join(",", got)}]");
			Check.That($"Rules_Matrix: {s} sensitive -> none", NotificationAdminRules.ActionsFor(s, true).Count == 0);
			foreach (var a in Enum.GetValues<NotificationAdminMessageAction>())
				Check.Equal($"Rules_Matrix: IsAllowed({a},{s})", want.Contains(a.ToString()), NotificationAdminRules.IsAllowed(a, s, false));
		}
		Check.Equal("Rules_Matrix: cancelled code", "CANCELLED", NotificationAdminRules.CancelledCode);
		Check.Equal("Rules_Matrix: marked sent code", "MARKED_SENT", NotificationAdminRules.MarkedSentCode);
		Check.Equal("Rules_Matrix: action name Cancel", "Cancel", NotificationAdminActionNames.Cancel);
		Check.Equal("Rules_Matrix: action name DeviceDeactivate", "DeviceDeactivate", NotificationAdminActionNames.DeviceDeactivate);
	}

	private static void Access_Decide()
	{
		const string grant = "NotificationAdmin.View";
		Check.That("Access_Decide: Admin, no designation", NotificationAdminAccess.Decide("Bearer", AppRole.Admin, null, false));
		Check.That("Access_Decide: SuperAdmin, no designation", NotificationAdminAccess.Decide("Bearer", AppRole.SuperAdmin, null, false));
		Check.That("Access_Decide: Farmer refused even with the grant", !NotificationAdminAccess.Decide("Bearer", AppRole.Farmer, grant, true));
		Check.That("Access_Decide: MDO with active grant", NotificationAdminAccess.Decide("Bearer", AppRole.MDO, grant, true));
		Check.That("Access_Decide: MDO without grant", !NotificationAdminAccess.Decide("Bearer", AppRole.MDO, "Metrics.View", true));
		Check.That("Access_Decide: MDO with inactive designation", !NotificationAdminAccess.Decide("Bearer", AppRole.MDO, grant, false));
		Check.That("Access_Decide: NotifyKey scheme refused even for Admin", !NotificationAdminAccess.Decide(NotifyKeys.Scheme, AppRole.Admin, grant, true));
		Check.That("Access_Decide: null role, no designation", !NotificationAdminAccess.Decide("Bearer", null, null, false));
	}

	private static void Permission_AppendedAtEnd()
	{
		var all = Enum.GetValues<PagePermission>();
		// The metrics pages (UsageSummary, DeveloperMetrics) were appended after it; its own value must not move.
		Check.That("Permission_AppendedAtEnd: only the metrics pages follow NotificationAdmin",
			all[^3] == PagePermission.NotificationAdmin && all[^2] == PagePermission.UsageSummary && all[^1] == PagePermission.DeveloperMetrics);
		Check.Equal("Permission_AppendedAtEnd: value follows ComplianceReports", (int)PagePermission.ComplianceReports + 1, (int)PagePermission.NotificationAdmin);
	}

	private static void AdminList_NewestFirstAndPaged()
	{
		var fx = new Fx();
		var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
		var rows = Enumerable.Range(0, 30).Select(i => Msg(created: start.AddMinutes(i), recipient: $"r{i}@x.in")).ToArray();
		fx.Seed(rows);
		var page = List(fx, new NotificationAdminQuery { Page = 2, PageSize = 10 });
		Check.Equal("AdminList_NewestFirstAndPaged: total", 30, page.Total);
		Check.Equal("AdminList_NewestFirstAndPaged: page size", 10, page.Items.Count);
		// newest first: index 29 is page 1 first; page 2 holds indexes 19..10 (rows 11..20 by rank)
		var want = Enumerable.Range(10, 10).Reverse().Select(i => $"r{i}@x.in").ToArray();
		Check.That("AdminList_NewestFirstAndPaged: page 2 rows 11..20 newest-first", page.Items.Select(r => r.Recipient).SequenceEqual(want),
			string.Join(",", page.Items.Select(r => r.Recipient)));
		Check.That("AdminList_NewestFirstAndPaged: has more", page.HasMore);
		var bad = List(fx, new NotificationAdminQuery { Page = -4, PageSize = 0 });
		Check.That("AdminList_NewestFirstAndPaged: page and size clamped", bad.Page == 1 && bad.PageSize == 1 && bad.Items.Count == 1);
	}

	private static void AdminList_Filters()
	{
		var fx = new Fx();
		var d = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
		using (var db = fx.NewDb())
		{
			db.NotificationApiClients.Add(new NotificationApiClient { Id = 7, Name = "Weather Co", KeyHash = "h", KeyPrefix = "ntf_aaaa", CreatedAt = d });
			db.SaveChanges();
		}
		var a = Msg(NotificationStatus.Failed, d, channel: NotificationChannelKind.Email, module: "Alpha");
		var b = Msg(NotificationStatus.Sent, d.AddDays(1), channel: NotificationChannelKind.Sms, module: "Beta", clientId: 7);
		var c = Msg(NotificationStatus.Failed, d.AddDays(2), channel: NotificationChannelKind.Sms, module: "ext:id:9");
		fx.Seed(a, b, c);
		Check.Equal("AdminList_Filters: status", 2, List(fx, Q(q => q.Status = NotificationStatus.Failed)).Total);
		Check.Equal("AdminList_Filters: channel", 2, List(fx, Q(q => q.Channel = NotificationChannelKind.Sms)).Total);
		Check.Equal("AdminList_Filters: module exact", 1, List(fx, Q(q => q.SourceModule = "Alpha")).Total);
		Check.Equal("AdminList_Filters: module exact, no prefix match", 0, List(fx, Q(q => q.SourceModule = "Alph")).Total);
		Check.Equal("AdminList_Filters: client id", 1, List(fx, Q(q => q.ClientId = 7)).Total);
		Check.Equal("AdminList_Filters: from inclusive", 2, List(fx, Q(q => q.FromUtc = d.AddDays(1))).Total);
		Check.Equal("AdminList_Filters: to exclusive", 1, List(fx, Q(q => q.ToUtc = d.AddDays(1))).Total);
		Check.Equal("AdminList_Filters: range", 1, List(fx, Q(q => { q.FromUtc = d.AddDays(1); q.ToUtc = d.AddDays(2); })).Total);
		Check.Equal("AdminList_Filters: PageSize 1000 clamps to 100", 100, List(fx, new NotificationAdminQuery { PageSize = 1000 }).PageSize);
		Check.Equal("AdminList_Filters: recipient case-insensitive contains", 3, List(fx, Q(q => q.Recipient = "  A@X ")).Total);
		Check.Equal("AdminList_Filters: blank recipient ignored", 3, List(fx, Q(q => q.Recipient = "   ")).Total);
		var rows = List(fx, Q()).Items;
		Check.Equal("AdminList_Filters: source label is the client name", "Weather Co", rows.First(r => r.Id == b.Id).SourceLabel);
		Check.Equal("AdminList_Filters: deleted client label", "Deleted client 9", rows.First(r => r.Id == c.Id).SourceLabel);
		Check.That("AdminList_Filters: no label for a plain module", rows.First(r => r.Id == a.Id).SourceLabel is null);
		Check.That("AdminList_Filters: row carries action names", rows.First(r => r.Id == a.Id).Actions.SequenceEqual(new[] { "Resend" }));
	}

	private static void AdminList_SensitiveSearchMatchesMaskedOnly()
	{
		var fx = new Fx();
		fx.Seed(Msg(NotificationStatus.Sent, sensitive: true, recipient: "******3210", channel: NotificationChannelKind.Sms));
		Check.Equal("AdminList_SensitiveSearch: full number finds nothing", 0, List(fx, Q(q => q.Recipient = "+919876543210")).Total);
		Check.Equal("AdminList_SensitiveSearch: last four digits find it", 1, List(fx, Q(q => q.Recipient = "3210")).Total);
		var row = List(fx, Q()).Items.Single();
		Check.That("AdminList_SensitiveSearch: sensitive row flagged, no actions", row.Sensitive && row.Actions.Count == 0);
	}

	private static void AdminCounts_IgnoreStatusFilter()
	{
		var fx = new Fx();
		fx.Seed(Msg(NotificationStatus.Failed), Msg(NotificationStatus.Failed), Msg(NotificationStatus.Sent), Msg(NotificationStatus.Sent, channel: NotificationChannelKind.Sms));
		using var db = fx.NewDb();
		var counts = fx.NewService(db).CountsAsync(Q(q => q.Status = NotificationStatus.Failed), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("AdminCounts: Email Failed", 2, counts.Single(c => c.Channel == NotificationChannelKind.Email && c.Status == NotificationStatus.Failed).Count);
		Check.Equal("AdminCounts: Email Sent still counted", 1, counts.Single(c => c.Channel == NotificationChannelKind.Email && c.Status == NotificationStatus.Sent).Count);
		Check.Equal("AdminCounts: Sms Sent counted", 1, counts.Single(c => c.Channel == NotificationChannelKind.Sms).Count);
		var smsOnly = fx.NewService(db).CountsAsync(Q(q => q.Channel = NotificationChannelKind.Sms), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("AdminCounts: channel filter still applies", 1, smsOnly.Count);
		var modules = fx.NewService(db).ModulesAsync(CancellationToken.None).GetAwaiter().GetResult();
		Check.That("AdminCounts: modules distinct", modules.SequenceEqual(new[] { "Test" }));
	}

	private static void AdminAction_AllowedAndRefused()
	{
		foreach (var status in AllStatuses)
		foreach (var action in Enum.GetValues<NotificationAdminMessageAction>())
		{
			var fx = new Fx();
			var row = Msg(status);
			row.ProviderMessageId = "prov-123";
			row.Attachments.Add(new NotificationAttachment { FileName = "a.pdf", ContentType = "application/pdf", Content = new byte[] { 1, 2, 3 } });
			fx.Seed(row);
			var res = fx.Apply(row.Id, action, confirm: true);
			var name = $"AdminAction {action} on {status}";
			var after = fx.Query(db => db.NotificationMessages.Include(m => m.Attachments).AsNoTracking().Single());
			var audits = fx.Query(db => db.NotificationAdminActions.AsNoTracking().ToList());
			if (NotificationAdminRules.IsAllowed(action, status, false))
			{
				Check.That($"{name}: succeeds", res.Success && res.Outcome == NotificationAdminOutcome.Ok, res.Message);
				Check.That($"{name}: result carries fresh detail", res.Row is not null && res.Row.Id == row.Id);
				Check.Equal($"{name}: one audit row", 1, audits.Count);
				Check.That($"{name}: audit names user, action and target", audits[0].UserId == "u1" && audits[0].UserName == "Admin One"
					&& audits[0].Action == action.ToString() && audits[0].TargetType == "Message" && audits[0].TargetId == row.Id.ToString("D")
					&& audits[0].Detail!.StartsWith($"{status} -> "), audits[0].Detail);
				Check.That($"{name}: lock cleared", after.LockedUntil is null);
				switch (action)
				{
					case NotificationAdminMessageAction.Resend:
					case NotificationAdminMessageAction.ResendUnknown:
						Check.That($"{name}: requeued", after.Status == NotificationStatus.Queued && after.AttemptCount == 0 && after.RequeueCount == 1
							&& after.ErrorCode is null && after.ErrorMessage is null && after.NextAttemptAt <= DateTime.UtcNow.AddSeconds(5));
						Check.That($"{name}: provider id cleared", after.ProviderMessageId is null);
						Check.Equal($"{name}: attachments kept", 3, after.Attachments.Single().Content.Length);
						break;
					case NotificationAdminMessageAction.MarkSent:
						Check.That($"{name}: marked sent", after.Status == NotificationStatus.Sent && after.ErrorCode == NotificationAdminRules.MarkedSentCode
							&& after.ErrorMessage == NotificationAdminRules.MarkedSentMessage && after.SentAt is null);
						Check.Equal($"{name}: provider id kept", "prov-123", after.ProviderMessageId);
						Check.Equal($"{name}: attachment content emptied", 0, after.Attachments.Single().Content.Length);
						break;
					case NotificationAdminMessageAction.Cancel:
						Check.That($"{name}: cancelled", after.Status == NotificationStatus.Skipped && after.ErrorCode == NotificationAdminRules.CancelledCode
							&& after.ErrorMessage == NotificationAdminRules.CancelledMessage);
						Check.Equal($"{name}: attachment content emptied", 0, after.Attachments.Single().Content.Length);
						break;
				}
			}
			else
			{
				Check.That($"{name}: refused with Conflict", !res.Success && res.Outcome == NotificationAdminOutcome.Conflict, res.Message);
				Check.Equal($"{name}: message", status == NotificationStatus.Sending
					? "This message is being sent right now. Try again in a minute."
					: $"This action is not available for a {status} message.", res.Message);
				Check.That($"{name}: nothing changed", after.Status == status && after.RequeueCount == 0 && after.AttemptCount == 3 && after.ErrorCode == "E");
				Check.Equal($"{name}: no audit row", 0, audits.Count);
			}
		}
		var fx2 = new Fx();
		var nf = fx2.Apply(Guid.NewGuid(), NotificationAdminMessageAction.Resend);
		Check.That("AdminAction: unknown id is NotFound", !nf.Success && nf.Outcome == NotificationAdminOutcome.NotFound && nf.Message == "Message not found.");
	}

	private static void AdminAction_SensitiveRefused()
	{
		foreach (var action in Enum.GetValues<NotificationAdminMessageAction>())
		{
			var fx = new Fx();
			var row = Msg(NotificationStatus.Failed, sensitive: true, recipient: "******3210");
			fx.Seed(row);
			var res = fx.Apply(row.Id, action, confirm: true);
			Check.That($"AdminAction_SensitiveRefused: {action} is BadRequest", !res.Success && res.Outcome == NotificationAdminOutcome.BadRequest
				&& res.Message == "Sensitive messages cannot be changed.", res.Message);
			var after = fx.Query(db => db.NotificationMessages.AsNoTracking().Single());
			Check.That($"AdminAction_SensitiveRefused: {action} leaves row and audit alone",
				after.Status == NotificationStatus.Failed && after.RequeueCount == 0 && fx.Query(db => db.NotificationAdminActions.Count()) == 0);
		}
	}

	private static void AdminAction_ResendUnknownNeedsConfirmation()
	{
		var fx = new Fx();
		var row = Msg(NotificationStatus.Unknown);
		fx.Seed(row);
		var no = fx.Apply(row.Id, NotificationAdminMessageAction.ResendUnknown, confirm: false);
		Check.That("AdminAction_ResendUnknown: without confirm is BadRequest", !no.Success && no.Outcome == NotificationAdminOutcome.BadRequest
			&& no.Message == "Confirm that the recipient may get this message twice.", no.Message);
		Check.That("AdminAction_ResendUnknown: unchanged", fx.Query(db => db.NotificationMessages.AsNoTracking().Single()).Status == NotificationStatus.Unknown);
		var yes = fx.Apply(row.Id, NotificationAdminMessageAction.ResendUnknown, confirm: true);
		var after = fx.Query(db => db.NotificationMessages.AsNoTracking().Single());
		Check.That("AdminAction_ResendUnknown: with confirm requeues", yes.Success && after.Status == NotificationStatus.Queued && after.RequeueCount == 1);
		// A non-Unknown row is refused by the rule before the confirmation check.
		var failed = Msg(NotificationStatus.Failed);
		fx.Seed(failed);
		var r = fx.Apply(failed.Id, NotificationAdminMessageAction.ResendUnknown, confirm: false);
		Check.That("AdminAction_ResendUnknown: on a Failed row refused as Conflict", r.Outcome == NotificationAdminOutcome.Conflict, r.Message);
	}

	private static void AdminAction_ResendExpiredClearsPastExpiry()
	{
		var fx = new Fx();
		var expired = Msg(NotificationStatus.Expired);
		expired.ExpiresAt = DateTime.UtcNow.AddHours(-2);
		var failed = Msg(NotificationStatus.Failed);
		var future = DateTime.UtcNow.AddHours(5);
		failed.ExpiresAt = future;
		fx.Seed(expired, failed);
		Check.That("AdminAction_ResendExpired: expired resend succeeds", fx.Apply(expired.Id, NotificationAdminMessageAction.Resend).Success);
		Check.That("AdminAction_ResendFailed: failed resend succeeds", fx.Apply(failed.Id, NotificationAdminMessageAction.Resend).Success);
		var rows = fx.Query(db => db.NotificationMessages.AsNoTracking().ToList());
		var e = rows.Single(r => r.Id == expired.Id);
		var f = rows.Single(r => r.Id == failed.Id);
		Check.That("AdminAction_ResendExpired: queued and expiry cleared", e.Status == NotificationStatus.Queued && e.ExpiresAt is null);
		var audits = fx.Query(db => db.NotificationAdminActions.AsNoTracking().ToList());
		Check.That("AdminAction_ResendExpired: audit says expiry cleared", audits.Single(a => a.TargetId == expired.Id.ToString("D")).Detail!.Contains("expiry cleared"));
		Check.That("AdminAction_ResendExpired: future expiry kept", f.ExpiresAt == future);
		Check.That("AdminAction_ResendExpired: no expiry note for the failed row", !audits.Single(a => a.TargetId == failed.Id.ToString("D")).Detail!.Contains("expiry cleared"));
	}

	private static void AdminDetail_HistoryAndNoAttachmentContent()
	{
		var fx = new Fx();
		var row = Msg(NotificationStatus.Failed);
		row.Attachments.Add(new NotificationAttachment { FileName = "bill.pdf", ContentType = "application/pdf", Content = new byte[2048] });
		row.PayloadJson = "{\"route\":\"/x\"}";
		fx.Seed(row);
		Check.That("AdminDetail: resend succeeds", fx.Apply(row.Id, NotificationAdminMessageAction.Resend).Success);
		using var db = fx.NewDb();
		var svc = fx.NewService(db);
		var detail = svc.DetailAsync(row.Id, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("AdminDetail: found", detail is not null);
		Check.Equal("AdminDetail: one history entry", 1, detail!.History.Count);
		Check.Equal("AdminDetail: history user name", "Admin One", detail.History[0].UserName);
		Check.Equal("AdminDetail: history action", "Resend", detail.History[0].Action);
		var att = detail.Attachments.Single();
		Check.That("AdminDetail: attachment shows name, type and size", att.FileName == "bill.pdf" && att.ContentType == "application/pdf" && att.SizeBytes == 2048);
		Check.That("AdminDetail: attachment DTO has no content property", typeof(NotificationAdminAttachmentDto).GetProperty("Content") is null);
		Check.That("AdminDetail: body and payload present for a normal row", detail.Body == "Body" && detail.PayloadJson is not null);
		Check.That("AdminDetail: detail carries the new action list", detail.Actions.SequenceEqual(new[] { "Cancel" }));
		Check.That("AdminDetail: unknown id is null", svc.DetailAsync(Guid.NewGuid(), CancellationToken.None).GetAwaiter().GetResult() is null);
	}
}
