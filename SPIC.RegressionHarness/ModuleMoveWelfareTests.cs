using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SpicAPI.Services;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 9 of plan 4: Welfare WhatsApp behind its module switch, per recipient. The real controllers and the real notifier
/// run on EF InMemory with a fake <see cref="IWhatsAppService"/>. With the switch on, the real <see cref="NotificationService"/>
/// stores the rows on the same database, and the "same message" tests send the STORED rows and payloads through the real
/// <see cref="WhatsAppChannel"/> to the same kind of fake, so the comparison is made on what was stored. Nothing is sent.
///
/// Both paths hand the fake an already-normalised number and the real service normalises it again, so "same number" is
/// judged on what Meta would receive: <c>WhatsAppService.NormalizePhoneNumber(To, "91")</c> of both sides.
/// </summary>
internal static class ModuleMoveWelfareTests
{
	private const string Country = "91";
	private const string DealerWhatsApp = "98000 11111";
	private const string DealerNumber = "919800011111";

	public static void Run()
	{
		Console.WriteLine("Module move: Welfare WhatsApp");

		Step("Welfare_SwitchOff_OldPathUnchanged", Welfare_SwitchOff_OldPathUnchanged);
		Step("Welfare_SwitchOn_SameRecipientsTemplatesParameters", Welfare_SwitchOn_SameRecipientsTemplatesParameters);
		Step("Welfare_SwitchOn_StaffWithoutOfficialPhone_GetsNothing", Welfare_SwitchOn_StaffWithoutOfficialPhone_GetsNothing);
		Step("Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain", Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain);
		Step("Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient", Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient);
		Step("Welfare_OnThenOff_OldPathSkips", Welfare_OnThenOff_OldPathSkips);
		Step("Welfare_OffThenOn_NewPathSkips", Welfare_OffThenOn_NewPathSkips);
		Step("Welfare_SwitchOff_OutboxCheckThrows_StillSends", Welfare_SwitchOff_OutboxCheckThrows_StillSends);
		Step("Welfare_SwitchOn_OneRecipientEnqueueThrows_OthersStillQueued", Welfare_SwitchOn_OneRecipientEnqueueThrows_OthersStillQueued);
		Step("Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath", Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath);
		Step("Welfare_SwitchOn_OldTableUnreadable_SendsNothing", Welfare_SwitchOn_OldTableUnreadable_SendsNothing);
	}

	private static void Step(string name, Func<Task> body)
	{
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	// ---- fakes ------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Switch : INotificationModuleSwitch
	{
		public bool On;
		public bool IsOn(string module) => On && module == NotificationModules.Welfare;
	}

	private sealed class FakeWhatsApp : IWhatsAppService
	{
		public readonly List<WhatsAppTemplateMessageRequest> Sent = new();
		public WhatsAppMessageResponse Result = WhatsAppMessageResponse.Ok("wamid.TEST", 200);
		public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default) =>
			throw new InvalidOperationException("Welfare never sends free text.");
		public Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
		{
			Sent.Add(request);
			return Task.FromResult(Result);
		}
	}

	/// <summary>Records every request; throws for one number, else hands the request to the real service (when given).</summary>
	private sealed class SpyNotifications(INotificationService? inner = null) : INotificationService
	{
		public readonly List<NotificationRequest> Requests = new();
		public string? ThrowFor;
		public Exception? Throw;
		public async Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default)
		{
			Requests.Add(request);
			if (Throw != null && (ThrowFor == null || request.PhoneNumbers.Contains(ThrowFor))) throw Throw;
			return inner != null ? await inner.EnqueueAsync(request, db, ct) : new NotificationReceipt(new[] { Guid.NewGuid() }, 1, 0, 0);
		}
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("Welfare never calls SendNowAsync.");
	}

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	/// <summary>The database "briefly failing" for the outbox only: any query on NotificationMessages throws.</summary>
	private sealed class OutboxDownDb(DbContextOptions<AppDbContext> options) : AppDbContext(options)
	{
		public override DbSet<TEntity> Set<TEntity>() =>
			typeof(TEntity) == typeof(NotificationMessage) ? throw new InvalidOperationException("outbox table missing") : base.Set<TEntity>();
	}

	/// <summary>The old notification table cannot be read (any query on it throws); everything else works.</summary>
	private sealed class OldTableDownDb : AppDbContext
	{
		public OldTableDownDb(DbContextOptions<AppDbContext> options) : base(options) { GuestHouseWhatsAppNotifications = null!; }
	}

	private sealed class StubEnv : IWebHostEnvironment
	{
		public string ApplicationName { get; set; } = "test";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		public string ContentRootPath { get; set; } = Path.GetTempPath();
		public string EnvironmentName { get; set; } = "Test";
		public string WebRootPath { get; set; } = Path.GetTempPath();
		public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
	}

	private static WelfareWhatsAppOptions FullOptions() => new()
	{
		Enabled = true,
		SchemeSubmitted = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_submitted", LanguageCode = "en" },
		PendingRm = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_rm", LanguageCode = "en_US" },
		PendingSmm = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_smm", LanguageCode = "ta" },
		PendingHodMdcs = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_hod_mdcs", LanguageCode = "en" },
		ApprovedSdwaAdmin = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_approved_sdwa_admin", LanguageCode = "en" },
		SchemeApproved = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_approved", LanguageCode = "en" },
		SchemeRejected = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_rejected", LanguageCode = "en_GB" }
	};

	private static readonly string[] SevenTemplates =
	{
		"welfare_scheme_submitted", "welfare_pending_rm", "welfare_pending_smm", "welfare_pending_hod_mdcs",
		"welfare_scheme_approved_sdwa_admin", "welfare_scheme_approved", "welfare_scheme_rejected",
	};

	private static WhatsAppOptions MetaOptions() => new() { AccessToken = "tok", PhoneNumberId = "123", ApiVersion = "v21.0", DefaultCountryCode = Country };

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Fx : IDisposable
	{
		private readonly string _dbName = Guid.NewGuid().ToString();
		private readonly Monitor<WhatsAppOptions> _meta = new(MetaOptions());
		private int _infoId;
		public readonly FakeWhatsApp Meta = new();
		public readonly Switch Switch = new();
		public readonly ServiceProvider Services;
		public readonly AppDbContext Db;
		public readonly INotificationService Notifications;
		public readonly WelfareWhatsAppNotifier Notifier;
		public readonly WhatsAppChannel Channel;

		public Fx(bool on, Func<INotificationService, INotificationService>? wrap = null, bool outboxDown = false)
		{
			Switch.On = on;
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			services.AddScoped<IWhatsAppService>(_ => Meta);
			Services = services.BuildServiceProvider();
			var scopes = Services.GetRequiredService<IServiceScopeFactory>();

			Db = outboxDown ? new OutboxDownDb(DbOptions()) : new AppDbContext(DbOptions());
			INotificationService real = new NotificationService(scopes, new NoAudience(), new NotificationContactResolver(_meta), _meta,
				new Monitor<NotificationOptions>(new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance);
			Notifications = wrap != null ? wrap(real) : real;
			Notifier = MakeNotifier(Db);
			Channel = new WhatsAppChannel(scopes, _meta, NullLogger<WhatsAppChannel>.Instance);
			SeedCommon();
		}

		public WelfareWhatsAppNotifier MakeNotifier(AppDbContext db) =>
			new(db, Meta, new Monitor<WelfareWhatsAppOptions>(FullOptions()), _meta, NullLogger<WelfareWhatsAppNotifier>.Instance, Notifications, Switch);

		public DbContextOptions<AppDbContext> DbOptions() => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;

		public AppDbContext NewDb() => new(DbOptions());

		private void SeedCommon()
		{
			Db.Designations.Add(new Designation { Id = 1, Name = "DGM-MD CS", RoleAccess = "SDWA.Entry,SchemeApproval.View", IsActive = true });
			Db.Designations.Add(new Designation { Id = 2, Name = "SDWA Admin", RoleAccess = "SDWAAdmin.Entry,SchemeApproval.View", IsActive = true });
			Db.Users.Add(new UserInfo { Id = "u-dealer", UserName = "dealer.one", Name = "Dealer One", PhoneNumber = "9555500000", Role = AppRole.Dealer, IsActive = true, Password = "x", UpdatedBy = "test" });
			Db.DealerRegistrations.Add(new DealerRegistration
			{
				Id = 1, UserTableId = "u-dealer", FirmName = "Dealer One Traders", StateId = 2, Region = 3, HQ = 5, DealerCode = "D1",
				OfficialContactNumber = "9444400000", WhatsAppNumber = DealerWhatsApp,
				AccountHolderName = "x", AccountNumber = "1", Branch = "b", CreatedBy = "test", UpdatedBy = "test", IFSC = "IFSC0000001",
				PinCode = "600001", ShopNoORRoomNoOrBlockNo = "1", Village = "v"
			});
			Db.SaveChanges();
		}

		public void AddEmployee(string userId, AppRole role, string name, string official, int region = 0, int state = 0, int hq = 0, int? designationId = null, string? userPhone = "9777777777")
		{
			_infoId++;
			Db.EmployeeInformation.Add(new EmployeeInformation
			{
				Id = _infoId, EmployeeCode = "E" + _infoId, Name = name, OfficialPhoneNumber = official, PersonalPhoneNumber = "9199999999", Email = userId + "@x.in", CreatedBy = "test"
			});
			Db.Users.Add(new UserInfo { Id = userId, UserName = userId, Name = name, PhoneNumber = userPhone, Role = role, DesignationId = designationId, IsActive = true, Password = "x", UpdatedBy = "test" });
			Db.Employeelogins.Add(new Employeelogin { UserId = userId, Role = role, RegionId = region, StateId = state, HeadquartersId = hq, IsActive = true, EmployeeInformationID = _infoId });
			Db.SaveChanges();
		}

		public void AddStandardChain()
		{
			AddEmployee("u-mo", AppRole.MO, "Mohan MO", "9000000010", hq: 5, region: 3, state: 2);
			AddEmployee("u-rm1", AppRole.RM, "Ravi RM", "9100000001", region: 3, state: 2);
			AddEmployee("u-smm1", AppRole.SMM, "Suresh SM", "9200000001", state: 2);
			AddEmployee("u-dgm1", AppRole.CommonRole, "Divya DGM", "9300000001", designationId: 1);
			AddEmployee("u-adm1", AppRole.CommonRole, "Anita Admin", "9400000001", designationId: 2);
		}

		private static ClaimsPrincipal Principal(string userId, AppRole role, int hq = 0, int region = 0, int state = 0) =>
			new(new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.NameIdentifier, userId),
				new Claim(ClaimTypes.Name, userId),
				new Claim(ClaimTypes.Role, role.ToString()),
				new Claim("spic:hq_id", hq.ToString()), new Claim("spic:region_id", region.ToString()), new Claim("spic:state_id", state.ToString())
			}, "test", ClaimTypes.Name, ClaimTypes.Role));

		public WelfareApplicationController Dealer() =>
			new(Db, new StubEnv(), Notifier)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal("u-dealer", AppRole.Dealer) } }
			};

		private WelfareSchemeApprovalController Approver(string userId, AppRole role, int hq = 0, int region = 0, int state = 0) =>
			new(Db, new StubEnv(), NullLogger<WelfareSchemeApprovalController>.Instance, Notifier)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(userId, role, hq, region, state) } }
			};

		public async Task<int> SubmitAsync()
		{
			await Dealer().SubmitApplication(new WelfareApplicationSubmitDto { SchemeName = "Wedding", IsDeclarationConfirmed = true }, new List<IFormFile>(), new List<string>());
			return await Db.WelfareApplications.AsNoTracking().OrderByDescending(a => a.Id).Select(a => a.Id).FirstAsync();
		}

		public Task ResubmitAsync(int id) =>
			Dealer().ResubmitApplication(id, new WelfareApplicationSubmitDto { SchemeName = "Wedding", IsDeclarationConfirmed = true }, new List<IFormFile>(), new List<string>(), null);

		public Task MoApprove(int id) => Approver("u-mo", AppRole.MO, hq: 5, region: 3, state: 2).Approve(id,
			new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Information verified and eligible for approval" });
		public Task MoReject(int id) => Approver("u-mo", AppRole.MO, hq: 5, region: 3, state: 2).Reject(id,
			new WelfareApprovalActionRequest { Remarks = "Documents incomplete or not valid", Recommendation = "Rejected", Comment = "Documents incomplete or not valid" });
		public Task RmApprove(int id) => Approver("u-rm1", AppRole.RM, region: 3, state: 2).Approve(id,
			new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Verified and recommended as a genuine dealer" });
		public Task SmmApprove(int id) => Approver("u-smm1", AppRole.SMM, state: 2).Approve(id,
			new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Recommended for management approval" });
		public Task DgmApprove(int id) => Approver("u-dgm1", AppRole.CommonRole).Approve(id,
			new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Verified and approved for final release" });
		public Task AdminApprove(int id) =>
			Approver("u-adm1", AppRole.CommonRole).SdwaAdminApprove(id, "CHQ-1", "1000", null, "Verified and approved for final release by SDWA Admin", "Verified");

		public List<GuestHouseWhatsAppNotification> OldRows() { using var db = NewDb(); return db.GuestHouseWhatsAppNotifications.AsNoTracking().OrderBy(n => n.Id).ToList(); }
		public List<NotificationMessage> Outbox() { using var db = NewDb(); return db.NotificationMessages.AsNoTracking().OrderBy(m => m.CreatedAt).ToList(); }

		public void SetOutboxStatus(NotificationStatus status)
		{
			using var db = NewDb();
			foreach (var m in db.NotificationMessages) m.Status = status;
			db.SaveChanges();
		}

		public void SetOldRowStatus(GuestHouseWhatsAppNotificationStatus status)
		{
			using var db = NewDb();
			foreach (var n in db.GuestHouseWhatsAppNotifications) n.Status = status;
			db.SaveChanges();
		}

		/// <summary>Sends every Queued WhatsApp row from what was STORED (row and PayloadJson) through the real channel.</summary>
		public async Task DispatchAsync()
		{
			using var db = NewDb();
			foreach (var row in db.NotificationMessages.Where(m => m.Status == NotificationStatus.Queued && m.Channel == NotificationChannelKind.WhatsApp).ToList())
			{
				var payload = row.PayloadJson == null ? new NotificationPayload() : JsonSerializer.Deserialize<NotificationPayload>(row.PayloadJson)!;
				var result = await Channel.SendAsync(new NotificationDelivery(row, row.Recipient, payload, new List<NotificationAttachment>(), null), CancellationToken.None);
				row.Status = result.Outcome == ChannelOutcome.Sent ? NotificationStatus.Sent : NotificationStatus.Failed;
				row.ProviderMessageId = result.ProviderMessageId;
			}
			await db.SaveChangesAsync();
		}

		public void Dispose()
		{
			Db.Dispose();
			Services.Dispose();
		}
	}

	private static string? Digits(string? to) => WhatsAppService.NormalizePhoneNumber(to, Country);

	/// <summary>What Meta would receive, as one comparable line per message.</summary>
	private static string Line(WhatsAppTemplateMessageRequest r) => $"{Digits(r.To)}|{r.TemplateName}|{r.LanguageCode}|{string.Join("^", r.BodyParameters)}";

	private static List<string> Multiset(IEnumerable<WhatsAppTemplateMessageRequest> sent) => sent.Select(Line).OrderBy(x => x, StringComparer.Ordinal).ToList();

	/// <summary>
	/// Every one of the seven templates: application 1 through the full approval chain (two RMs, two DGM-MD&amp;CS holders
	/// sharing one number written differently, two SDWA Admins with their own names), application 2 rejected by the MO.
	/// </summary>
	private static async Task RunAllSevenAsync(Fx fx)
	{
		fx.AddStandardChain();
		fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
		fx.AddEmployee("u-dgm2", AppRole.CommonRole, "Shared Number DGM", "+91 93000 00001", designationId: 1);
		fx.AddEmployee("u-adm2", AppRole.CommonRole, "Bala  Admin", "9400000002", designationId: 2);
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		await fx.RmApprove(id);
		await fx.SmmApprove(id);
		await fx.DgmApprove(id);
		await fx.AdminApprove(id);
		var id2 = await fx.SubmitAsync();
		await fx.MoReject(id2);
		await fx.DispatchAsync();
	}

	// ---- tests ------------------------------------------------------------------------------------

	private static async Task Welfare_SwitchOff_OldPathUnchanged()
	{
		SpyNotifications? spy = null;
		using var fx = new Fx(on: false, wrap: real => spy = new SpyNotifications(real));
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: two old sends", 2, fx.Meta.Sent.Count);
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: dealer number as today (normalised)", DealerNumber, fx.Meta.Sent[0].To);
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: submitted parameters as today", "Wedding Gift", string.Join("|", fx.Meta.Sent[0].BodyParameters));
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: RM official number as today", "919100000001", fx.Meta.Sent[1].To);
		var rows = fx.OldRows();
		Check.That("Welfare_SwitchOff_OldPathUnchanged: old table rows written as Sent", rows.Count == 2 && rows.All(r => r.Status == GuestHouseWhatsAppNotificationStatus.Sent && r.WelfareApplicationId == id));
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: the library is never called", 0, spy!.Requests.Count);
		Check.Equal("Welfare_SwitchOff_OldPathUnchanged: nothing in NotificationMessages", 0, fx.Outbox().Count);
	}

	private static async Task Welfare_SwitchOn_SameRecipientsTemplatesParameters()
	{
		using var off = new Fx(on: false);
		await RunAllSevenAsync(off);
		using var on = new Fx(on: true);
		await RunAllSevenAsync(on);

		var old = Multiset(off.Meta.Sent);
		var neu = Multiset(on.Meta.Sent);
		const string name = "Welfare_SwitchOn_SameRecipientsTemplatesParameters";
		Check.Equal($"{name}: old path sent ten messages", 10, old.Count);
		Check.Equal($"{name}: same multiset of (number, template, language, parameters)", string.Join(" ; ", old), string.Join(" ; ", neu));
		foreach (var t in SevenTemplates)
			Check.That($"{name}: {t} sent by both paths", off.Meta.Sent.Any(s => s.TemplateName == t) && on.Meta.Sent.Any(s => s.TemplateName == t));
		Check.Equal($"{name}: two staff sharing one number get one message", 1, on.Meta.Sent.Count(s => s.TemplateName == "welfare_pending_hod_mdcs"));
		var admins = on.Meta.Sent.Where(s => s.TemplateName == "welfare_scheme_approved_sdwa_admin").ToList();
		Check.That($"{name}: each SDWA Admin gets their own name",
			admins.Count == 2 && admins.Single(a => Digits(a.To) == "919400000001").BodyParameters.SequenceEqual(new[] { "Anita Admin" })
			&& admins.Single(a => Digits(a.To) == "919400000002").BodyParameters.SequenceEqual(new[] { "Bala Admin" }));
		Check.That($"{name}: every number is a real number", on.Meta.Sent.All(s => Digits(s.To) != null));

		var rows = on.Outbox();
		Check.Equal($"{name}: one outbox row per message", 10, rows.Count);
		Check.That($"{name}: all Welfare / WhatsApp, Sent, no TargetUserId",
			rows.All(r => r.SourceModule == "Welfare" && r.Channel == NotificationChannelKind.WhatsApp && r.Status == NotificationStatus.Sent && r.TargetUserId == null));
		int id;
		using (var db = on.NewDb()) id = db.WelfareApplications.OrderBy(a => a.Id).First().Id;
		var rm = rows.Where(r => r.SourceKey == $"app:{id}:WelfarePendingRm:c1").ToList();
		Check.Equal($"{name}: one row per RM under the same key", 2, rm.Count);
		Check.That($"{name}: RM rows' recipients and title", rm.Select(r => r.Recipient).OrderBy(x => x).SequenceEqual(new[] { "919100000001", "919100000002" })
			&& rm.All(r => r.Title == "Welfare: WelfarePendingRm"));
		Check.Equal($"{name}: the old table is not written", 0, on.OldRows().Count);
	}

	private static async Task Welfare_SwitchOn_StaffWithoutOfficialPhone_GetsNothing()
	{
		foreach (var on in new[] { false, true })
		{
			using var fx = new Fx(on);
			fx.AddEmployee("u-mo", AppRole.MO, "Mohan MO", "9000000010", hq: 5, region: 3, state: 2);
			// Identity phone and personal phone filled, official number empty.
			fx.AddEmployee("u-rm1", AppRole.RM, "Ravi RM", "", region: 3, state: 2, userPhone: "9100000077");
			var id = await fx.SubmitAsync();
			await fx.MoApprove(id);
			await fx.DispatchAsync();
			var label = $"Welfare_SwitchOn_StaffWithoutOfficialPhone_GetsNothing (switch {(on ? "on" : "off")})";
			Check.Equal($"{label}: no RM message", 0, fx.Meta.Sent.Count(s => s.TemplateName == "welfare_pending_rm"));
			Check.That($"{label}: the Identity / personal number is never used", !fx.Meta.Sent.Any(s => s.To.EndsWith("9100000077") || s.To.EndsWith("9199999999")));
			Check.Equal($"{label}: no RM outbox row", 0, fx.Outbox().Count(r => r.SourceKey!.Contains("WelfarePendingRm")));
			Check.Equal($"{label}: the dealer was still told", 1, fx.Meta.Sent.Count(s => s.TemplateName == "welfare_scheme_submitted"));
		}
	}

	private static async Task Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain()
	{
		using var fx = new Fx(on: true);
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoReject(id);
		await fx.ResubmitAsync(id);
		var submitted = fx.Outbox().Where(r => r.SourceKey!.Contains(":WelfareSubmitted:")).Select(r => r.SourceKey).OrderBy(x => x).ToList();
		Check.That("Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain: two submitted rows, one per cycle",
			submitted.SequenceEqual(new[] { $"app:{id}:WelfareSubmitted:c1", $"app:{id}:WelfareSubmitted:c3" }), string.Join(",", submitted));
		Check.Equal("Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain: rejection queued for its own cycle", $"app:{id}:WelfareRejected:c2",
			fx.Outbox().Single(r => r.SourceKey!.Contains(":WelfareRejected:")).SourceKey);
		await fx.DispatchAsync();
		Check.Equal("Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain: the dealer is told again", 2, fx.Meta.Sent.Count(s => s.TemplateName == "welfare_scheme_submitted"));
	}

	private static async Task Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient()
	{
		using var fx = new Fx(on: true);
		fx.AddStandardChain();
		fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
		var rm = fx.Outbox().Where(r => r.SourceKey == $"app:{id}:WelfarePendingRm:c1").ToList();
		Check.Equal("Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient: one row per RM after three events", 2, rm.Count);
		Check.Equal("Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient: distinct recipients", 2, rm.Select(r => r.Recipient).Distinct().Count());
		await fx.DispatchAsync();
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
		await fx.DispatchAsync();
		Check.Equal("Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient: still two rows after they were sent", 2, fx.Outbox().Count(r => r.SourceKey == $"app:{id}:WelfarePendingRm:c1"));
		Check.Equal("Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient: each RM got one message", 2, fx.Meta.Sent.Count(s => s.TemplateName == "welfare_pending_rm"));
	}

	private static async Task Welfare_OnThenOff_OldPathSkips()
	{
		using (var fx = new Fx(on: true))
		{
			fx.AddStandardChain();
			fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
			var id = await fx.SubmitAsync();
			await fx.MoApprove(id);
			await fx.DispatchAsync();
			Check.Equal("Welfare_OnThenOff_OldPathSkips: three messages sent by the new path", 3, fx.Meta.Sent.Count);
			fx.Switch.On = false;
			await fx.Notifier.NotifySubmittedAsync(id);
			await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
			Check.Equal("Welfare_OnThenOff_OldPathSkips: no second call", 3, fx.Meta.Sent.Count);
			Check.Equal("Welfare_OnThenOff_OldPathSkips: old table not written", 0, fx.OldRows().Count);

			// A third RM, added after the switch went off: only that recipient is new, so only it goes by the old path.
			fx.AddEmployee("u-rm3", AppRole.RM, "Third RM", "9100000003", region: 3, state: 2);
			await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
			Check.Equal("Welfare_OnThenOff_OldPathSkips: only the new RM is sent by the old path", 4, fx.Meta.Sent.Count);
			Check.Equal("Welfare_OnThenOff_OldPathSkips: to the new RM", "919100000003", fx.Meta.Sent[3].To);
			Check.Equal("Welfare_OnThenOff_OldPathSkips: one old row (the new RM)", "919100000003", fx.OldRows().Single().Recipient);
		}

		// Queued (not yet dispatched) also belongs to the outbox.
		using (var queued = new Fx(on: true))
		{
			queued.AddStandardChain();
			var id = await queued.SubmitAsync();
			queued.Switch.On = false;
			await queued.Notifier.NotifySubmittedAsync(id);
			Check.Equal("Welfare_OnThenOff_OldPathSkips (Queued): the old path does not send", 0, queued.Meta.Sent.Count);
		}

		// An outbox row that Failed does not own the message: the old path sends, as after a failure today.
		using (var failed = new Fx(on: true))
		{
			failed.AddStandardChain();
			var id = await failed.SubmitAsync();
			failed.SetOutboxStatus(NotificationStatus.Failed);
			failed.Switch.On = false;
			await failed.Notifier.NotifySubmittedAsync(id);
			Check.Equal("Welfare_OnThenOff_OldPathSkips (outbox Failed): the old path sends", 1, failed.Meta.Sent.Count);
			Check.Equal("Welfare_OnThenOff_OldPathSkips (outbox Failed): old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, failed.OldRows().Single().Status);
		}
	}

	private static async Task Welfare_OffThenOn_NewPathSkips()
	{
		using (var fx = new Fx(on: false))
		{
			fx.AddStandardChain();
			fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
			var id = await fx.SubmitAsync();
			await fx.MoApprove(id);
			Check.Equal("Welfare_OffThenOn_NewPathSkips: three old rows Sent", 3, fx.OldRows().Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Sent));
			fx.Switch.On = true;
			await fx.Notifier.NotifySubmittedAsync(id);
			await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
			await fx.DispatchAsync();
			Check.Equal("Welfare_OffThenOn_NewPathSkips: nothing queued", 0, fx.Outbox().Count);
			Check.Equal("Welfare_OffThenOn_NewPathSkips: no second message", 3, fx.Meta.Sent.Count);

			// Per recipient: a third RM has no old row, so only that one is queued.
			fx.AddEmployee("u-rm3", AppRole.RM, "Third RM", "9100000003", region: 3, state: 2);
			await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
			Check.Equal("Welfare_OffThenOn_NewPathSkips: only the new RM is queued", "919100000003", fx.Outbox().Single().Recipient);
		}

		// An old row stuck at Sending: the old path owns it.
		using (var stuck = new Fx(on: false))
		{
			stuck.AddStandardChain();
			var id = await stuck.SubmitAsync();
			stuck.SetOldRowStatus(GuestHouseWhatsAppNotificationStatus.Sending);
			stuck.Switch.On = true;
			await stuck.Notifier.NotifySubmittedAsync(id);
			Check.Equal("Welfare_OffThenOn_NewPathSkips (old row Sending): nothing queued", 0, stuck.Outbox().Count);
		}

		// An old row that Failed: the new path sends it (the old path would have re-claimed it).
		using (var failed = new Fx(on: false))
		{
			failed.AddStandardChain();
			failed.Meta.Result = WhatsAppMessageResponse.Fail("down", 400, 132000, "T");
			var id = await failed.SubmitAsync();
			Check.Equal("Welfare_OffThenOn_OldRowFailed: old row Failed", GuestHouseWhatsAppNotificationStatus.Failed, failed.OldRows().Single().Status);
			failed.Meta.Result = WhatsAppMessageResponse.Ok("wamid.NEW", 200);
			failed.Switch.On = true;
			await failed.Notifier.NotifySubmittedAsync(id);
			Check.Equal("Welfare_OffThenOn_OldRowFailed: queued", 1, failed.Outbox().Count);
			await failed.DispatchAsync();
			Check.Equal("Welfare_OffThenOn_OldRowFailed: sent by the new path", 2, failed.Meta.Sent.Count);
			Check.Equal("Welfare_OffThenOn_OldRowFailed: same message", Line(failed.Meta.Sent[0]), Line(failed.Meta.Sent[1]));
		}
	}

	private static async Task Welfare_SwitchOff_OutboxCheckThrows_StillSends()
	{
		using var fx = new Fx(on: false, outboxDown: true);
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		Check.Equal("Welfare_SwitchOff_OutboxCheckThrows_StillSends: both old sends still happen", 2, fx.Meta.Sent.Count);
		Check.Equal("Welfare_SwitchOff_OutboxCheckThrows_StillSends: old rows Sent", 2, fx.OldRows().Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Sent));
	}

	private static async Task Welfare_SwitchOn_OneRecipientEnqueueThrows_OthersStillQueued()
	{
		// Any other exception: that recipient is not sent by the old path (it may have been stored); the others are queued.
		SpyNotifications? spy = null;
		using (var fx = new Fx(on: true, wrap: real => spy = new SpyNotifications(real) { ThrowFor = "919100000001", Throw = new InvalidOperationException("queue down") }))
		{
			fx.AddStandardChain();
			fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
			var id = await fx.SubmitAsync();
			Exception? thrown = null;
			try { await fx.MoApprove(id); } catch (Exception ex) { thrown = ex; }
			Check.That("Welfare_SwitchOn_OneRecipientEnqueueThrows: no exception", thrown == null, thrown?.GetType().Name);
			Check.Equal("Welfare_SwitchOn_OneRecipientEnqueueThrows: both RMs were tried", 2, spy!.Requests.Count(r => r.SourceKey!.Contains("WelfarePendingRm")));
			var rm = fx.Outbox().Where(r => r.SourceKey == $"app:{id}:WelfarePendingRm:c1").Select(r => r.Recipient).ToList();
			Check.That("Welfare_SwitchOn_OneRecipientEnqueueThrows_OthersStillQueued: the other RM is queued", rm.SequenceEqual(new[] { "919100000002" }), string.Join(",", rm));
			Check.Equal("Welfare_SwitchOn_OneRecipientEnqueueThrows: not sent by the old path", 0, fx.Meta.Sent.Count);
			Check.Equal("Welfare_SwitchOn_OneRecipientEnqueueThrows: old table not written", 0, fx.OldRows().Count);

			// The request itself, as handed to the library.
			var r = spy.Requests.Single(x => x.PhoneNumbers.SequenceEqual(new[] { "919100000002" }));
			Check.That("Welfare_SwitchOn request: one number, International, WhatsApp only, module, key and title",
				r.PhoneFormat == NotificationPhoneFormat.International && r.Channels.SequenceEqual(new[] { NotificationChannelKind.WhatsApp })
				&& r.SourceModule == "Welfare" && r.SourceKey == $"app:{id}:WelfarePendingRm:c1" && r.Title == "Welfare: WelfarePendingRm"
				&& r.UserIds.Count == 0 && r.EmailAddresses.Count == 0 && r.Audience == null && !r.Sensitive);
			Check.That("Welfare_SwitchOn request: template name, language, parameters",
				r.WhatsAppTemplate is { TemplateName: "welfare_pending_rm", LanguageCode: "en_US" } && r.WhatsAppTemplate.BodyParameters.Count == 0);
		}

		// ArgumentException: the library stored nothing, so that one recipient goes by the old path; the others are queued.
		using (var fx = new Fx(on: true, wrap: real => new SpyNotifications(real) { ThrowFor = "919100000001", Throw = new ArgumentException("rejected") }))
		{
			fx.AddStandardChain();
			fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
			var id = await fx.SubmitAsync();
			await fx.MoApprove(id);
			Check.Equal("Welfare_SwitchOn_EnqueueRejected: the rejected RM is sent by the old path", "919100000001", fx.Meta.Sent.Single().To);
			Check.Equal("Welfare_SwitchOn_EnqueueRejected: its old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx.OldRows().Single().Status);
			Check.Equal("Welfare_SwitchOn_EnqueueRejected: the other RM is queued", "919100000002", fx.Outbox().Single(r => r.SourceKey!.Contains("WelfarePendingRm")).Recipient);
		}
	}

	private static async Task Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath()
	{
		// "0000 44..." is normalised once by the notifier ("0044...") but would be normalised again by the library before it
		// is stored, giving different digits from the old path's key: that one message goes by the old path.
		using var fx = new Fx(on: true);
		using (var db = fx.NewDb())
		{
			db.DealerRegistrations.Single().WhatsAppNumber = "0000 44 7911 123456";
			db.SaveChanges();
		}
		var id = await fx.SubmitAsync();
		Check.Equal("Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath: nothing queued", 0, fx.Outbox().Count);
		Check.Equal("Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath: old path sent it with the number as today", "00447911123456", fx.Meta.Sent.Single().To);
		Check.Equal("Welfare_SwitchOn_DoubleZeroNumber_UsesOldPath: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx.OldRows().Single(r => r.WelfareApplicationId == id).Status);
	}

	private static async Task Welfare_SwitchOn_OldTableUnreadable_SendsNothing()
	{
		SpyNotifications? spy = null;
		using var fx = new Fx(on: true, wrap: real => spy = new SpyNotifications(real));
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		Check.Equal("Welfare_SwitchOn_OldTableUnreadable: the submission was queued", 1, spy!.Requests.Count);
		fx.SetOutboxStatus(NotificationStatus.Failed);
		using var broken = new OldTableDownDb(fx.DbOptions());
		await fx.MakeNotifier(broken).NotifySubmittedAsync(id);
		Check.Equal("Welfare_SwitchOn_OldTableUnreadable_SendsNothing: not queued again", 1, spy.Requests.Count);
		Check.Equal("Welfare_SwitchOn_OldTableUnreadable_SendsNothing: not sent by the old path", 0, fx.Meta.Sent.Count);
	}
}
