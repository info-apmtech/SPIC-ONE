using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Modules;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SpicAPI.Controllers;
using SpicAPI.Services;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// SDWA Welfare Scheme WhatsApp notifications through the real controllers and the real notifier, against an
/// EF Core InMemory database with a fake Meta transport. Nothing is ever sent to WhatsApp. Welfare rows live in
/// the SAME table as the Guest House notifications (GuestHouseWhatsAppNotifications).
///
/// Limits of the InMemory provider (these need PostgreSQL): the unique-index race itself (the filtered unique
/// index on WelfareApplicationId + type + CycleNo + Recipient is the atomic claim; here duplicates are covered
/// sequentially), the check constraint, and the conditional UPDATE that re-claims a Failed row.
/// </summary>
internal static class WelfareWhatsAppNotificationTests
{
	private const string DealerWhatsApp = "98000 11111";   // DealerRegistration.WhatsAppNumber - the ONLY number the dealer is messaged on
	private const string DealerOfficial = "9444400000";    // OfficialContactNumber / application snapshot - must never be used
	private const string DealerLoginPhone = "9555500000";  // the dealer login's phone - must never be used

	public static void Run()
	{
		Console.WriteLine("WelfareWhatsAppNotifications");

		Step("1. shared table: Welfare reuses GuestHouseWhatsAppNotifications, no separate table, Guest House keys intact", SharedTable);
		Step("2. full chain: every stage notifies the right people with the right template and parameters", FullChain);
		Step("3. recipients: scope, active users, official number only, duplicate numbers", RecipientRules);
		Step("4. missing / invalid phone numbers are skipped safely", MissingPhones);
		Step("5. dealer approval message only after the FINAL SDWA Admin approval", DealerApprovedOnlyAtFinal);
		Step("6. rejection / return sends no approver message; a later re-approval is a new cycle, history kept", RejectionAndNewCycle);
		Step("11. rejection: dealer is told on every level's rejection (welfare_scheme_rejected)", RejectionDealerNotification);
		Step("7. resubmission starts a new cycle and notifies the dealer again (same application)", Resubmission);
		Step("8. duplicate prevention: repeated notifier calls send once", Duplicates);
		Step("9. WhatsApp failures never undo the submission / approval and are recorded", Failures);
		Step("10. disabled / unconfigured language / drafts send nothing", ConfigurationAndDrafts);
	}

	private static void Step(string name, Func<Task> body)
	{
		Console.WriteLine($" {name}");
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class FakeWhatsApp : IWhatsAppService
	{
		public readonly List<WhatsAppTemplateMessageRequest> Sent = new();
		public WhatsAppMessageResponse Result = WhatsAppMessageResponse.Ok("wamid.TEST", 200);
		public bool Throw;
		public Func<Task>? OnSend;
		public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default) =>
			throw new InvalidOperationException("SendTextAsync must never be used for these notifications.");
		public async Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
		{
			Sent.Add(request);
			if (OnSend != null) await OnSend();
			if (Throw) throw new HttpRequestException("boom");
			return Result;
		}
	}

	/// <summary>The module switch is off in these tests (the default): the notification library is never called.</summary>
	private sealed class NoNotifications : SPIC.Notifications.Abstractions.INotificationService
	{
		public Task<SPIC.Notifications.Abstractions.NotificationReceipt> EnqueueAsync(SPIC.Notifications.Abstractions.NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The module switch is off in these tests.");
		public Task<SPIC.Notifications.Abstractions.NotificationSendResult> SendNowAsync(SPIC.Notifications.Abstractions.NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The module switch is off in these tests.");
	}

	private sealed class Monitor<T> : IOptionsMonitor<T>
	{
		public Monitor(T value) { CurrentValue = value; }
		public T CurrentValue { get; }
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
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
		PendingRm = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_rm", LanguageCode = "en" },
		PendingSmm = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_smm", LanguageCode = "en" },
		PendingHodMdcs = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_hod_mdcs", LanguageCode = "en" },
		ApprovedSdwaAdmin = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_approved_sdwa_admin", LanguageCode = "en" },
		SchemeApproved = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_approved", LanguageCode = "en" },
		SchemeRejected = new WelfareWhatsAppTemplate { TemplateName = "welfare_scheme_rejected", LanguageCode = "en" }
	};

	private sealed class Fx : IDisposable
	{
		public readonly AppDbContext Db;
		public readonly FakeWhatsApp Meta = new();
		public readonly WelfareWhatsAppNotifier Notifier;
		private int _infoId;

		public Fx(WelfareWhatsAppOptions? options = null, IWhatsAppService? sender = null)
		{
			var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
				.UseInMemoryDatabase(Guid.NewGuid().ToString())
				.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
				.Options;
			Db = new AppDbContext(dbOptions);
			Notifier = new WelfareWhatsAppNotifier(Db, sender ?? Meta, new Monitor<WelfareWhatsAppOptions>(options ?? FullOptions()),
				new Monitor<WhatsAppOptions>(new WhatsAppOptions()), NullLogger<WelfareWhatsAppNotifier>.Instance,
				new NoNotifications(), new NotificationModuleSwitch(new Monitor<NotificationOptions>(new NotificationOptions())));
			SeedCommon();
		}

		private void SeedCommon()
		{
			Db.Designations.Add(new Designation { Id = 1, Name = "DGM-MD CS", RoleAccess = "SDWA.Entry,SchemeApproval.View", IsActive = true });
			Db.Designations.Add(new Designation { Id = 2, Name = "SDWA Admin", RoleAccess = "SDWAAdmin.Entry,SchemeApproval.View", IsActive = true });
			Db.Designations.Add(new Designation { Id = 3, Name = "Plain", RoleAccess = "Register.View", IsActive = true });
			Db.Designations.Add(new Designation { Id = 4, Name = "Retired SDWA", RoleAccess = "SDWA.Entry", IsActive = false });
			Db.Users.Add(new UserInfo { Id = "u-dealer", UserName = "dealer.one", Name = "Dealer One", PhoneNumber = DealerLoginPhone, Role = AppRole.Dealer, IsActive = true, Password = "x", UpdatedBy = "test" });
			Db.DealerRegistrations.Add(new DealerRegistration
			{
				Id = 1, UserTableId = "u-dealer", FirmName = "Dealer One Traders", StateId = 2, Region = 3, HQ = 5, DealerCode = "D1",
				OfficialContactNumber = DealerOfficial, WhatsAppNumber = DealerWhatsApp,
				AccountHolderName = "x", AccountNumber = "1", Branch = "b", CreatedBy = "test", UpdatedBy = "test", IFSC = "IFSC0000001",
				PinCode = "600001", ShopNoORRoomNoOrBlockNo = "1", Village = "v"
			});
			Db.SaveChanges();
		}

		/// <summary>Adds a user + active employee login + employee information (official / personal phone).</summary>
		public void AddEmployee(string userId, AppRole role, string name, string? official, string? personal = "9199999999",
			int region = 0, int state = 0, int hq = 0, int? designationId = null, bool userActive = true, bool loginActive = true, string? userPhone = "9777777777")
		{
			_infoId++;
			Db.EmployeeInformation.Add(new EmployeeInformation
			{
				Id = _infoId, EmployeeCode = "E" + _infoId, Name = name, OfficialPhoneNumber = official!, PersonalPhoneNumber = personal!, Email = userId + "@x.in", CreatedBy = "test"
			});
			Db.Users.Add(new UserInfo { Id = userId, UserName = userId, Name = name, PhoneNumber = userPhone, Role = role, DesignationId = designationId, IsActive = userActive, Password = "x", UpdatedBy = "test" });
			Db.Employeelogins.Add(new Employeelogin { UserId = userId, Role = role, RegionId = region, StateId = state, HeadquartersId = hq, IsActive = loginActive, EmployeeInformationID = _infoId });
			Db.SaveChanges();
		}

		/// <summary>The standard chain for dealer 1 (HQ 5, Region 3, State 2): one MO, RM, SM, DGM-MD&amp;CS and SDWA Admin.</summary>
		public void AddStandardChain()
		{
			AddEmployee("u-mo", AppRole.MO, "Mohan MO", "9000000010", hq: 5, region: 3, state: 2);
			AddEmployee("u-rm1", AppRole.RM, "Ravi RM", "9100000001", region: 3, state: 2);
			AddEmployee("u-smm1", AppRole.SMM, "Suresh SM", "9200000001", state: 2);
			AddEmployee("u-dgm1", AppRole.CommonRole, "Divya DGM", "9300000001", designationId: 1);
			AddEmployee("u-adm1", AppRole.CommonRole, "Anita Admin", "9400000001", designationId: 2);
		}

		public static ClaimsPrincipal Principal(string userId, AppRole role, int hq = 0, int region = 0, int state = 0) =>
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

		public WelfareSchemeApprovalController Approver(string userId, AppRole role, int hq = 0, int region = 0, int state = 0) =>
			new(Db, new StubEnv(), NullLogger<WelfareSchemeApprovalController>.Instance, Notifier)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(userId, role, hq, region, state) } }
			};

		public async Task<int> SubmitAsync(string scheme = "Wedding")
		{
			var res = await Dealer().SubmitApplication(new WelfareApplicationSubmitDto { SchemeName = scheme, IsDeclarationConfirmed = true }, new List<IFormFile>(), new List<string>());
			Check.Equal("submit OK", 200, Status(res));
			return await Db.WelfareApplications.AsNoTracking().OrderByDescending(a => a.Id).Select(a => a.Id).FirstAsync();
		}

		public Task<ActionResult<WelfareApprovalActionResponse>> MoApprove(int id) =>
			Approver("u-mo", AppRole.MO, hq: 5, region: 3, state: 2).Approve(id,
				new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Information verified and eligible for approval" });
		public Task<ActionResult<WelfareApprovalActionResponse>> RmApprove(int id) =>
			Approver("u-rm1", AppRole.RM, region: 3, state: 2).Approve(id, new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Verified and recommended as a genuine dealer" });
		public Task<ActionResult<WelfareApprovalActionResponse>> RmReject(int id) =>
			Approver("u-rm1", AppRole.RM, region: 3, state: 2).Reject(id, new WelfareApprovalActionRequest { Remarks = "Information mismatch found", Recommendation = "Rejected", Comment = "Information mismatch found" });
		public Task<ActionResult<WelfareApprovalActionResponse>> MoReject(int id) =>
			Approver("u-mo", AppRole.MO, hq: 5, region: 3, state: 2).Reject(id, new WelfareApprovalActionRequest { Remarks = "Documents incomplete or not valid", Recommendation = "Rejected", Comment = "Documents incomplete or not valid" });
		public Task<ActionResult<WelfareApprovalActionResponse>> SmmApprove(int id) =>
			Approver("u-smm1", AppRole.SMM, state: 2).Approve(id, new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Recommended for management approval" });
		public Task<ActionResult<WelfareApprovalActionResponse>> DgmApprove(int id) =>
			Approver("u-dgm1", AppRole.CommonRole).Approve(id, new WelfareApprovalActionRequest { Recommendation = "Verified", Comment = "Verified and approved for final release" });
		public Task<ActionResult<WelfareApprovalActionResponse>> AdminApprove(int id) =>
			Approver("u-adm1", AppRole.CommonRole).SdwaAdminApprove(id, "CHQ-1", "1000", null, "Verified and approved for final release by SDWA Admin", "Verified");

		public Task<List<GuestHouseWhatsAppNotification>> Rows() =>
			Db.GuestHouseWhatsAppNotifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();

		public async Task<WelfareApplicationStatus> StatusOf(int id) =>
			(await Db.WelfareApplications.AsNoTracking().SingleAsync(a => a.Id == id)).Status;

		public void Dispose() => Db.Dispose();
	}

	private static int Status(IActionResult r) => r switch
	{
		ObjectResult o => o.StatusCode ?? 200,
		StatusCodeResult s => s.StatusCode,
		_ => -1
	};

	private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : r.Value != null ? 200 : -1;

	private static IEnumerable<WhatsAppTemplateMessageRequest> Of(Fx fx, string template) => fx.Meta.Sent.Where(s => s.TemplateName == template);

	private static string[] Phones(IEnumerable<WhatsAppTemplateMessageRequest> sent) => sent.Select(s => s.To).OrderBy(x => x, StringComparer.Ordinal).ToArray();

	// ---- 1 ----------------------------------------------------------------------------------------

	private static async Task SharedTable()
	{
		using var fx = new Fx();
		var model = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>(fx.Db).Model;

		Check.That("no separate Welfare notification entity exists in the model",
			!model.GetEntityTypes().Any(t => t.ClrType.Name.Contains("WelfareWhatsApp", StringComparison.OrdinalIgnoreCase) || (t.GetTableName() ?? "").Contains("WelfareWhatsApp", StringComparison.OrdinalIgnoreCase)));

		var e = model.FindEntityType(typeof(GuestHouseWhatsAppNotification))!;
		// (InMemory has no relational table-name convention, so the table is checked in the real snapshot and migration source.)
		var migrations = Path.Combine(FindRepoRoot(), "Spic.Infrastructure", "Migrations");
		var snapshot = File.ReadAllText(Path.Combine(migrations, "AppDbContextModelSnapshot.cs"));
		Check.That("the model snapshot has the shared table and no Welfare notification table",
			snapshot.Contains("ToTable(\"GuestHouseWhatsAppNotifications\"") && !snapshot.Contains("WelfareWhatsAppNotifications"));
		var migrationFile = Directory.GetFiles(migrations, "*ExtendWhatsAppNotificationsForWelfare.cs").Single();
		var migrationText = File.ReadAllText(migrationFile);
		Check.That("the migration only alters the shared table: no CreateTable, no DropTable, no DropIndex on existing keys",
			!migrationText.Contains("CreateTable") && !migrationText.Contains("DropTable") && !migrationText.Contains("WelfareWhatsAppNotifications")
			&& migrationText.Split("table: \"").Skip(1).All(s => s.StartsWith("GuestHouseWhatsAppNotifications\"")));
		Check.That("GuestHouseBookingId is nullable (Welfare rows have none)", e.FindProperty(nameof(GuestHouseWhatsAppNotification.GuestHouseBookingId))!.IsNullable);
		Check.That("WelfareApplicationId is a nullable foreign key", e.FindProperty(nameof(GuestHouseWhatsAppNotification.WelfareApplicationId))!.IsNullable);
		Check.That("Guest House booking foreign key preserved", e.GetForeignKeys().Any(k => k.PrincipalEntityType.ClrType == typeof(GuestHouseBooking)));
		Check.That("Welfare application foreign key added", e.GetForeignKeys().Any(k => k.PrincipalEntityType.ClrType == typeof(WelfareApplication)));

		var ghIndex = e.GetIndexes().Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "GuestHouseBookingId", "NotificationType" }));
		Check.That("existing Guest House unique key (booking, type) unchanged", ghIndex.IsUnique && ghIndex.GetFilter() == null);
		var wIndex = e.GetIndexes().Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "WelfareApplicationId", "NotificationType", "CycleNo", "Recipient" }));
		Check.That("Welfare key is a separate filtered unique index (application, type, cycle, recipient)", wIndex.IsUnique && wIndex.GetFilter() != null);
		Check.That("a check constraint requires exactly one of booking / application", e.GetCheckConstraints().Any(c => c.Sql.Contains("GuestHouseBookingId") && c.Sql.Contains("WelfareApplicationId")));

		Check.Equal("existing Guest House type values are unchanged", 0, (int)GuestHouseWhatsAppNotificationType.BookingConfirmation);
		Check.Equal("existing Guest House CancellationNotice value unchanged", 1, (int)GuestHouseWhatsAppNotificationType.CancellationNotice);
		Check.Equal("existing Guest House CheckOutThankYou value unchanged", 2, (int)GuestHouseWhatsAppNotificationType.CheckOutThankYou);

		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		var rows = await fx.Rows();
		Check.That("Welfare rows are stored in the shared table with WelfareApplicationId set and no booking",
			rows.Count == 1 && rows.All(r => r.WelfareApplicationId == id && r.GuestHouseBookingId == null));
	}

	// ---- 2 ----------------------------------------------------------------------------------------

	private static async Task FullChain()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		fx.AddEmployee("u-rm9", AppRole.RM, "Other Region RM", "9100000099", region: 4, state: 2);

		// New submission -> dealer WhatsApp number, welfare_scheme_submitted, one parameter (scheme display name).
		var id = await fx.SubmitAsync("Wedding");
		Check.Equal("exactly one message after submit", 1, fx.Meta.Sent.Count);
		var m = fx.Meta.Sent[0];
		Check.Equal("submit template", "welfare_scheme_submitted", m.TemplateName);
		Check.Equal("submit goes to the dealer WhatsApp number (normalized), not the official number or login phone", "919800011111", m.To);
		Check.That("submit has exactly one parameter: the scheme display name", m.BodyParameters.SequenceEqual(new[] { "Wedding Gift" }), string.Join("|", m.BodyParameters));
		Check.Equal("language code comes from configuration", "en", m.LanguageCode);

		// MO approves -> RM official number, welfare_pending_rm, zero parameters.
		string? statusAtSend = null;
		fx.Meta.OnSend = async () => statusAtSend = (await fx.StatusOf(id)).ToString();
		Check.Equal("MO approval OK", 200, Code(await fx.MoApprove(id)));
		var rm = Of(fx, "welfare_pending_rm").ToList();
		Check.Equal("one RM message", 1, rm.Count);
		Check.Equal("RM official number used", "919100000001", rm[0].To);
		Check.Equal("welfare_pending_rm has zero parameters", 0, rm[0].BodyParameters.Count);
		Check.Equal("sent only after the MO approval was committed (status already RMReview)", "RMReview", statusAtSend ?? "(not sent)");

		// RM approves -> SM official number, welfare_pending_smm, zero parameters.
		Check.Equal("RM approval OK", 200, Code(await fx.RmApprove(id)));
		var smm = Of(fx, "welfare_pending_smm").ToList();
		Check.Equal("one SM message", 1, smm.Count);
		Check.Equal("SM official number used", "919200000001", smm[0].To);
		Check.Equal("welfare_pending_smm has zero parameters", 0, smm[0].BodyParameters.Count);
		Check.Equal("sent only after the RM approval was committed (status already SMReview)", "SMReview", statusAtSend ?? "(not sent)");

		// SM approves -> DGM-MD&CS official number, welfare_pending_hod_mdcs, zero parameters.
		Check.Equal("SM approval OK", 200, Code(await fx.SmmApprove(id)));
		var dgm = Of(fx, "welfare_pending_hod_mdcs").ToList();
		Check.Equal("one DGM-MD&CS message", 1, dgm.Count);
		Check.Equal("DGM-MD&CS official number used", "919300000001", dgm[0].To);
		Check.Equal("welfare_pending_hod_mdcs has zero parameters", 0, dgm[0].BodyParameters.Count);
		Check.Equal("status is DGMMDCSReview (8) when sent", "DGMMDCSReview", statusAtSend ?? "(not sent)");

		// DGM-MD&CS approves -> SDWA Admin official number, one parameter = the admin's name. Dealer NOT told yet.
		Check.Equal("DGM-MD&CS approval OK", 200, Code(await fx.DgmApprove(id)));
		var adm = Of(fx, "welfare_scheme_approved_sdwa_admin").ToList();
		Check.Equal("one SDWA Admin message", 1, adm.Count);
		Check.Equal("SDWA Admin official number used", "919400000001", adm[0].To);
		Check.That("exactly one parameter: the SDWA Admin's name", adm[0].BodyParameters.SequenceEqual(new[] { "Anita Admin" }), string.Join("|", adm[0].BodyParameters));
		Check.Equal("no dealer approval message at the DGM-MD&CS stage", 0, Of(fx, "welfare_scheme_approved").Count());
		Check.Equal("status is SDWAAdminReview (10) when sent", "SDWAAdminReview", statusAtSend ?? "(not sent)");

		// Final SDWA Admin approval -> dealer WhatsApp number, welfare_scheme_approved, one parameter (scheme display name).
		Check.Equal("SDWA Admin final approval OK", 200, Code(await fx.AdminApprove(id)));
		var done = Of(fx, "welfare_scheme_approved").ToList();
		Check.Equal("one dealer approval message", 1, done.Count);
		Check.Equal("dealer approval goes to the dealer WhatsApp number", "919800011111", done[0].To);
		Check.That("exactly one parameter: the scheme display name", done[0].BodyParameters.SequenceEqual(new[] { "Wedding Gift" }));
		Check.Equal("sent only after the final approval was committed (status already Approved)", "Approved", statusAtSend ?? "(not sent)");

		Check.Equal("six messages in total across the whole chain", 6, fx.Meta.Sent.Count);
		var rows = await fx.Rows();
		Check.Equal("six history rows, all Sent with the Meta message id", 6, rows.Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Sent && r.MessageId == "wamid.TEST"));
		Check.That("every row belongs to exactly one module (Welfare)", rows.All(r => r.WelfareApplicationId == id && r.GuestHouseBookingId == null));
		Check.That("approver rows record the recipient user id, dealer rows none",
			rows.Single(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfarePendingRm).RecipientUserId == "u-rm1"
			&& rows.Single(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfareSubmitted).RecipientUserId == null);
		Check.That("the application itself reached Approved (status transitions untouched)", await fx.StatusOf(id) == WelfareApplicationStatus.Approved);
	}

	// ---- 3 ----------------------------------------------------------------------------------------

	private static async Task RecipientRules()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		// RM: second RM in the region (messaged), other region (not), inactive user (not), inactive login (not),
		// same official number as RM 1 written differently (deduplicated), personal/login numbers present on everyone.
		fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
		fx.AddEmployee("u-rm3", AppRole.RM, "Other Region RM", "9100000003", region: 4, state: 2);
		fx.AddEmployee("u-rm4", AppRole.RM, "Inactive User RM", "9100000004", region: 3, state: 2, userActive: false);
		fx.AddEmployee("u-rm5", AppRole.RM, "Inactive Login RM", "9100000005", region: 3, state: 2, loginActive: false);
		fx.AddEmployee("u-rm6", AppRole.RM, "Duplicate Number RM", "+91 91000 00001", region: 3, state: 2);
		// SM: second SM in the state, other state.
		fx.AddEmployee("u-smm2", AppRole.SMM, "Second SM", "9200000002", state: 2);
		fx.AddEmployee("u-smm3", AppRole.SMM, "Other State SM", "9200000003", state: 7);
		// DGM-MD&CS: second holder, inactive user, inactive designation, designation without SDWA, SDWA Admin-only designation.
		fx.AddEmployee("u-dgm2", AppRole.CommonRole, "Second DGM", "9300000002", designationId: 1);
		fx.AddEmployee("u-dgm3", AppRole.CommonRole, "Inactive User DGM", "9300000003", designationId: 1, userActive: false);
		fx.AddEmployee("u-dgm4", AppRole.CommonRole, "Retired Designation", "9300000004", designationId: 4);
		fx.AddEmployee("u-dgm5", AppRole.CommonRole, "No SDWA", "9300000005", designationId: 3);
		// SDWA Admin: second holder.
		fx.AddEmployee("u-adm2", AppRole.CommonRole, "Bala Admin", "9400000002", designationId: 2);

		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		Check.That("RM: every active RM of the dealer's region, once each; other region / inactive user / inactive login excluded; duplicate number deduplicated",
			Phones(Of(fx, "welfare_pending_rm")).SequenceEqual(new[] { "919100000001", "919100000002" }), string.Join(",", Phones(Of(fx, "welfare_pending_rm"))));

		await fx.RmApprove(id);
		Check.That("SM: every active SM of the dealer's state; other state excluded",
			Phones(Of(fx, "welfare_pending_smm")).SequenceEqual(new[] { "919200000001", "919200000002" }), string.Join(",", Phones(Of(fx, "welfare_pending_smm"))));

		await fx.SmmApprove(id);
		Check.That("DGM-MD&CS: active users whose active designation grants SDWA only (not inactive user / retired designation / no SDWA / SDWA Admin)",
			Phones(Of(fx, "welfare_pending_hod_mdcs")).SequenceEqual(new[] { "919300000001", "919300000002" }), string.Join(",", Phones(Of(fx, "welfare_pending_hod_mdcs"))));

		await fx.DgmApprove(id);
		var adm = Of(fx, "welfare_scheme_approved_sdwa_admin").ToList();
		Check.That("SDWA Admin: every user whose designation grants SDWAAdmin", Phones(adm).SequenceEqual(new[] { "919400000001", "919400000002" }), string.Join(",", Phones(adm)));
		Check.That("each SDWA Admin is addressed by their own name",
			adm.Single(a => a.To == "919400000001").BodyParameters.SequenceEqual(new[] { "Anita Admin" })
			&& adm.Single(a => a.To == "919400000002").BodyParameters.SequenceEqual(new[] { "Bala Admin" }));

		var all = fx.Meta.Sent.Select(s => s.To).ToList();
		Check.That("no personal / login phone number was ever used",
			!all.Contains("919199999999") && !all.Contains("919777777777") && !all.Contains("919555500000") && !all.Contains("919444400000"));
		Check.Equal("nobody receives the same message twice (recipients are unique across the chain)", all.Count, all.Distinct().Count());
	}

	// ---- 4 ----------------------------------------------------------------------------------------

	private static async Task MissingPhones()
	{
		using var fx = new Fx();
		fx.AddEmployee("u-mo", AppRole.MO, "Mohan MO", "9000000010", hq: 5, region: 3, state: 2);
		// RM with ONLY a personal number (no official number): skipped, the personal number is never substituted.
		fx.AddEmployee("u-rm1", AppRole.RM, "Ravi RM", "", personal: "9188888888", region: 3, state: 2);
		fx.AddEmployee("u-rm2", AppRole.RM, "Invalid RM", "12345", region: 3, state: 2);
		fx.AddEmployee("u-rm3", AppRole.RM, "Good RM", "9100000003", region: 3, state: 2);

		var id = await fx.SubmitAsync();
		Check.Equal("submission itself succeeded", WelfareApplicationStatus.Submitted, await fx.StatusOf(id));
		Check.Equal("MO approval succeeds despite bad recipients", 200, Code(await fx.MoApprove(id)));
		Check.That("only the RM with a valid official number is messaged", Phones(Of(fx, "welfare_pending_rm")).SequenceEqual(new[] { "919100000003" }));
		Check.That("the personal number of the RM without an official number was not used", !fx.Meta.Sent.Any(s => s.To.EndsWith("9188888888")));
		Check.Equal("application advanced to RMReview", WelfareApplicationStatus.RMReview, await fx.StatusOf(id));

		// Dealer without a WhatsApp number: nothing is sent to the dealer (no fallback to the official / login number).
		var dealer = await fx.Db.DealerRegistrations.SingleAsync();
		dealer.WhatsAppNumber = "";
		await fx.Db.SaveChangesAsync();
		var before = fx.Meta.Sent.Count;
		await fx.SubmitAsync();
		Check.Equal("blank dealer WhatsApp number: no message, no fallback to the official or login number", before, fx.Meta.Sent.Count);

		// No eligible recipient at all (no SM in the state): the approval still succeeds.
		var rmId = await fx.SubmitAsync();
		await fx.MoApprove(rmId);
		Check.Equal("RM approval with no SM available still succeeds", 200, Code(await fx.RmApprove(rmId)));
		Check.Equal("no SM message when there is no SM", 0, Of(fx, "welfare_pending_smm").Count());
	}

	// ---- 5 ----------------------------------------------------------------------------------------

	private static async Task DealerApprovedOnlyAtFinal()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id); await fx.RmApprove(id); await fx.SmmApprove(id);
		Check.Equal("no dealer approval message through SM approval", 0, Of(fx, "welfare_scheme_approved").Count());
		await fx.DgmApprove(id);
		Check.Equal("none at DGM-MD&CS approval either (status 10)", 0, Of(fx, "welfare_scheme_approved").Count());
		Check.Equal("application is awaiting SDWA Admin", WelfareApplicationStatus.SDWAAdminReview, await fx.StatusOf(id));
		await fx.AdminApprove(id);
		Check.Equal("exactly one dealer approval message, after the final approval (10 -> 5)", 1, Of(fx, "welfare_scheme_approved").Count());
		Check.Equal("application Approved", WelfareApplicationStatus.Approved, await fx.StatusOf(id));
	}

	// ---- 6 ----------------------------------------------------------------------------------------

	private static async Task RejectionAndNewCycle()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		Check.Equal("one RM message after the first MO approval", 1, Of(fx, "welfare_pending_rm").Count());

		var before = fx.Meta.Sent.Count;
		Check.Equal("RM rejection OK", 200, Code(await fx.RmReject(id)));
		Check.Equal("rejection (back to MO) sends only the dealer rejection message", before + 1, fx.Meta.Sent.Count);
		Check.Equal("no approver message on rejection", 1, Of(fx, "welfare_pending_rm").Count());
		Check.Equal("application returned to MO", WelfareApplicationStatus.MOReview, await fx.StatusOf(id));

		Check.Equal("MO approves again", 200, Code(await fx.MoApprove(id)));
		Check.Equal("the RM is told again for the new cycle", 2, Of(fx, "welfare_pending_rm").Count());
		var rows = (await fx.Rows()).Where(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfarePendingRm).ToList();
		Check.Equal("both RM history rows are preserved", 2, rows.Count);
		Check.That("the two rows are different cycles", rows.Select(r => r.CycleNo).Distinct().Count() == 2);

		// MO rejection returns it to the dealer: also silent.
		var id2 = await fx.SubmitAsync();
		var b2 = fx.Meta.Sent.Count;
		Check.Equal("MO rejection OK", 200, Code(await fx.MoReject(id2)));
		Check.Equal("a return to the dealer sends only the dealer rejection message", b2 + 1, fx.Meta.Sent.Count);
	}

	// ---- 11 (rejection) ---------------------------------------------------------------------------

	private static Task<ActionResult<WelfareApprovalActionResponse>> RejectAs(Fx fx, string user, AppRole role, int id, int hq = 0, int region = 0, int state = 0) =>
		fx.Approver(user, role, hq, region, state).Reject(id, new WelfareApprovalActionRequest { Remarks = "Not eligible as per documents" });

	private static async Task RejectionDealerNotification()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		var id = await fx.SubmitAsync("Wedding");
		string? statusAtSend = null;
		fx.Meta.OnSend = async () => statusAtSend = (await fx.StatusOf(id)).ToString();

		void AssertRejected(string level, int expectedCount, string expectedStatus)
		{
			var sent = Of(fx, "welfare_scheme_rejected").ToList();
			Check.Equal($"{level}: rejection message count", expectedCount, sent.Count);
			var m = sent.Last();
			Check.Equal($"{level}: goes to the dealer WhatsApp number only", "919800011111", m.To);
			Check.That($"{level}: {{{{1}}}} is the scheme display name", m.BodyParameters.SequenceEqual(new[] { "Wedding Gift" }), string.Join("|", m.BodyParameters));
			Check.Equal($"{level}: language code from configuration", "en", m.LanguageCode);
			Check.Equal($"{level}: sent after the rejection committed", expectedStatus, statusAtSend ?? "(not sent)");
		}

		// MO -> returned to dealer
		Check.Equal("MO rejection OK", 200, Code(await RejectAs(fx, "u-mo", AppRole.MO, id, 5, 3, 2)));
		AssertRejected("MO", 1, "ReturnedToDealer");
		Check.Equal("MO rejection status transition unchanged", WelfareApplicationStatus.ReturnedToDealer, await fx.StatusOf(id));

		// Resubmit, MO approves, RM rejects -> back to MO
		Check.Equal("resubmission OK", 200, Status(await fx.Dealer().ResubmitApplication(id, new WelfareApplicationSubmitDto { SchemeName = "Wedding", IsDeclarationConfirmed = true }, new List<IFormFile>(), new List<string>(), null)));
		await fx.MoApprove(id);
		Check.Equal("RM rejection OK", 200, Code(await RejectAs(fx, "u-rm1", AppRole.RM, id, 0, 3, 2)));
		AssertRejected("RM", 2, "MOReview");

		// MO approves, RM approves, SM rejects -> back to RM
		await fx.MoApprove(id); await fx.RmApprove(id);
		Check.Equal("SM rejection OK", 200, Code(await RejectAs(fx, "u-smm1", AppRole.SMM, id, 0, 0, 2)));
		AssertRejected("SM/SMM", 3, "RMReview");

		// RM approves, SM approves, DGM-MD&CS rejects -> back to SM
		await fx.RmApprove(id); await fx.SmmApprove(id);
		Check.Equal("DGM-MD&CS rejection OK", 200, Code(await RejectAs(fx, "u-dgm1", AppRole.CommonRole, id)));
		AssertRejected("HOD-MD&CS", 4, "SMReview");

		// SM approves, DGM approves, SDWA Admin rejects -> back to DGM-MD&CS
		await fx.SmmApprove(id); await fx.DgmApprove(id);
		Check.Equal("SDWA Admin rejection OK", 200, Code(await RejectAs(fx, "u-adm1", AppRole.CommonRole, id)));
		AssertRejected("SDWA Admin", 5, "DGMMDCSReview");

		var rows = (await fx.Rows()).Where(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfareRejected).ToList();
		Check.Equal("new type value is 16 and existing values unchanged", 16, (int)GuestHouseWhatsAppNotificationType.WelfareRejected);
		Check.Equal("one history row per rejection, in the shared table", 5, rows.Count);
		Check.That("each rejection is its own cycle", rows.Select(r => r.CycleNo).Distinct().Count() == 5);
		Check.That("rejection rows are dealer rows (no user id), Sent", rows.All(r => r.RecipientUserId == null && r.Status == GuestHouseWhatsAppNotificationStatus.Sent && r.Recipient == "919800011111"));
		Check.That("never the official number, login phone or application snapshot",
			!fx.Meta.Sent.Any(s => s.To.EndsWith("9444400000") || s.To.EndsWith("9555500000")));

		// Duplicate: repeated post-commit calls for the same rejection send nothing more.
		var count = fx.Meta.Sent.Count;
		await fx.Notifier.NotifyRejectedAsync(id, AppRole.RMD);
		await fx.Notifier.NotifyRejectedAsync(id, AppRole.RMD);
		Check.Equal("repeated processing of the same rejection sends no duplicate", count, fx.Meta.Sent.Count);
		// Wrong stage / non-rejection state never notifies.
		await fx.Notifier.NotifyRejectedAsync(id, AppRole.MO);
		await fx.Notifier.NotifyRejectedAsync(id, AppRole.RM);
		Check.Equal("a rejection message for a level that did not just reject is refused", count, fx.Meta.Sent.Count);

		// Approvals / drafts / saves send no rejection message.
		Check.Equal("approvals sent no rejection message", 5, Of(fx, "welfare_scheme_rejected").Count());
		using (var fxd = new Fx())
		{
			fxd.AddStandardChain();
			await fxd.Dealer().SaveDraftApplication(new WelfareApplicationSubmitDto { SchemeName = "Wedding" }, new List<IFormFile>(), new List<string>());
			var did = await fxd.Db.WelfareApplications.AsNoTracking().Select(a => a.Id).FirstAsync();
			await fxd.Notifier.NotifyRejectedAsync(did, AppRole.MO);
			Check.Equal("a draft never produces a rejection message", 0, fxd.Meta.Sent.Count);
		}

		// Missing / invalid dealer WhatsApp number: skipped, application unaffected, no fallback.
		using (var fx2 = new Fx())
		{
			fx2.AddStandardChain();
			var id2 = await fx2.SubmitAsync();
			var dealer = await fx2.Db.DealerRegistrations.SingleAsync();
			dealer.WhatsAppNumber = "";
			await fx2.Db.SaveChangesAsync();
			var before = fx2.Meta.Sent.Count;
			Check.Equal("MO rejection OK with no dealer WhatsApp number", 200, Code(await fx2.MoReject(id2)));
			Check.Equal("missing dealer WhatsApp number: nothing sent, no fallback", before, fx2.Meta.Sent.Count);
			Check.Equal("and nothing recorded", 0, (await fx2.Rows()).Count(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfareRejected));
			Check.Equal("status transition unchanged", WelfareApplicationStatus.ReturnedToDealer, await fx2.StatusOf(id2));
		}

		// WhatsApp failure never affects the rejection workflow; transport exception too.
		foreach (var mode in new[] { "fail", "throw" })
		{
			using var fx3 = new Fx();
			fx3.AddStandardChain();
			var id3 = await fx3.SubmitAsync();
			await fx3.MoApprove(id3);
			if (mode == "fail") fx3.Meta.Result = WhatsAppMessageResponse.Fail("Template does not exist", 404, 132001, "t");
			else fx3.Meta.Throw = true;
			Check.Equal($"RM rejection succeeds although WhatsApp {mode}ed", 200, Code(await fx3.RmReject(id3)));
			Check.Equal($"status moved back to MO ({mode})", WelfareApplicationStatus.MOReview, await fx3.StatusOf(id3));
			Check.That($"failure recorded on the row ({mode})",
				(await fx3.Rows()).Any(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfareRejected && r.Status == GuestHouseWhatsAppNotificationStatus.Failed));
		}

		// Wiring: the rejection notification sits after the ProcessAction commit, in the rejection branch only.
		var approval = File.ReadAllText(Path.Combine(FindRepoRoot(), "SpicAPI", "Controllers", "WelfareSchemeApprovalController.cs"));
		var at = approval.IndexOf("NotifyRejectedAsync", StringComparison.Ordinal);
		var commit = approval.LastIndexOf("await _db.SaveChangesAsync();", at, StringComparison.Ordinal);
		Check.That("rejection notification follows the commit and is the else of isApproval",
			at > 0 && commit > 0 && approval.Substring(commit, at - commit).Contains("else"));
		Check.Equal("only one rejection call site (director review is not a rejection of the workflow)", 1,
			System.Text.RegularExpressions.Regex.Matches(approval, "NotifyRejectedAsync").Count);
	}

	// ---- 7 ----------------------------------------------------------------------------------------

	private static async Task Resubmission()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		var appNumber = (await fx.Db.WelfareApplications.AsNoTracking().SingleAsync(a => a.Id == id)).ApplicationNumber;
		Check.Equal("one submission message", 1, Of(fx, "welfare_scheme_submitted").Count());

		Check.Equal("MO returns the application to the dealer", 200, Code(await fx.MoReject(id)));
		Check.Equal("status ReturnedToDealer", WelfareApplicationStatus.ReturnedToDealer, await fx.StatusOf(id));

		var res = await fx.Dealer().ResubmitApplication(id, new WelfareApplicationSubmitDto { SchemeName = "Wedding", IsDeclarationConfirmed = true },
			new List<IFormFile>(), new List<string>(), null);
		Check.Equal("resubmission OK", 200, Status(res));
		var app = await fx.Db.WelfareApplications.AsNoTracking().SingleAsync(a => a.Id == id);
		Check.That("same application id and number preserved", app.Id == id && app.ApplicationNumber == appNumber);
		Check.Equal("the dealer is told again on resubmission", 2, Of(fx, "welfare_scheme_submitted").Count());
		var rows = (await fx.Rows()).Where(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfareSubmitted).ToList();
		Check.Equal("both submission rows preserved (history kept)", 2, rows.Count);
		Check.That("the resubmission is a different cycle", rows.Select(r => r.CycleNo).Distinct().Count() == 2);
		Check.That("both rows belong to the same application", rows.All(r => r.WelfareApplicationId == id));
	}

	// ---- 8 ----------------------------------------------------------------------------------------

	private static async Task Duplicates()
	{
		using var fx = new Fx();
		fx.AddStandardChain();
		var id = await fx.SubmitAsync();
		await fx.MoApprove(id);
		var sent = fx.Meta.Sent.Count;
		var rows = (await fx.Rows()).Count;

		// A repeated post-commit call (retry / double click / duplicate request) for the same cycle sends nothing.
		await fx.Notifier.NotifySubmittedAsync(id);
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.MO);
		Check.Equal("repeated notifier calls send nothing more", sent, fx.Meta.Sent.Count);
		Check.Equal("and add no history rows", rows, (await fx.Rows()).Count);

		// The same MO approving a second time is refused by the workflow itself (no longer at the MO stage).
		var again = await fx.MoApprove(id);
		Check.Equal("a second MO approval is rejected by the workflow", 409, Code(again));
		Check.Equal("so no extra message", sent, fx.Meta.Sent.Count);

		// A stage the application is not at never notifies (stale / out-of-order call).
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.RMD);
		await fx.Notifier.NotifyApprovedAsync(id, AppRole.AVP);
		Check.Equal("a notification for a stage the application has not reached is refused", sent, fx.Meta.Sent.Count);
	}

	// ---- 9 ----------------------------------------------------------------------------------------

	private static async Task Failures()
	{
		// Meta rejects the message: the business operation still succeeds and the failure is recorded.
		using (var fx = new Fx())
		{
			fx.AddStandardChain();
			fx.Meta.Result = WhatsAppMessageResponse.Fail("Template name does not exist in the translation", 404, 132001, "trace-1");
			var id = await fx.SubmitAsync();
			Check.Equal("submission stored although WhatsApp failed", WelfareApplicationStatus.Submitted, await fx.StatusOf(id));
			Check.Equal("MO approval succeeds although WhatsApp failed", 200, Code(await fx.MoApprove(id)));
			Check.Equal("application advanced", WelfareApplicationStatus.RMReview, await fx.StatusOf(id));
			var failed = (await fx.Rows()).Where(r => r.Status == GuestHouseWhatsAppNotificationStatus.Failed).ToList();
			Check.Equal("both messages recorded as Failed", 2, failed.Count);
			Check.That("Meta error details and attempt count recorded", failed.All(r => r.ErrorCode == 132001 && (r.ErrorMessage ?? "").Contains("translation") && r.AttemptCount == 1));
			Check.That("no token or secret in the stored error text", failed.All(r => !(r.ErrorMessage ?? "").Contains("Bearer", StringComparison.OrdinalIgnoreCase)));
		}

		// The transport throws: still harmless.
		using (var fx = new Fx())
		{
			fx.AddStandardChain();
			fx.Meta.Throw = true;
			var id = await fx.SubmitAsync();
			Check.Equal("submission stored although the transport threw", WelfareApplicationStatus.Submitted, await fx.StatusOf(id));
			Check.Equal("approval succeeds although the transport threw", 200, Code(await fx.MoApprove(id)));
			Check.Equal("rows recorded as Failed", 2, (await fx.Rows()).Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Failed));
		}

		// One failing recipient does not stop the others.
		using (var fx = new Fx())
		{
			fx.AddEmployee("u-mo", AppRole.MO, "Mohan MO", "9000000010", hq: 5, region: 3, state: 2);
			fx.AddEmployee("u-rm1", AppRole.RM, "Ravi RM", "9100000001", region: 3, state: 2);
			fx.AddEmployee("u-rm2", AppRole.RM, "Second RM", "9100000002", region: 3, state: 2);
			var calls = 0;
			fx.Meta.OnSend = () => { if (++calls == 2) throw new InvalidOperationException("second RM blew up"); return Task.CompletedTask; };
			var id = await fx.SubmitAsync();
			calls = 0;
			Check.Equal("MO approval OK", 200, Code(await fx.MoApprove(id)));
			Check.Equal("both RMs were attempted", 2, Of(fx, "welfare_pending_rm").Count());
			var rmRows = (await fx.Rows()).Where(r => r.NotificationType == GuestHouseWhatsAppNotificationType.WelfarePendingRm).ToList();
			Check.That("one RM row Sent, the failing one recorded as Failed", rmRows.Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Sent) == 1 && rmRows.Count(r => r.Status == GuestHouseWhatsAppNotificationStatus.Failed) == 1);
		}
	}

	// ---- 10 ---------------------------------------------------------------------------------------

	private static async Task ConfigurationAndDrafts()
	{
		// Draft: stored, never notified.
		using (var fx = new Fx())
		{
			fx.AddStandardChain();
			var res = await fx.Dealer().SaveDraftApplication(new WelfareApplicationSubmitDto { SchemeName = "Wedding" }, new List<IFormFile>(), new List<string>());
			Check.Equal("draft saved", 200, Status(res));
			Check.Equal("a draft sends nothing", 0, fx.Meta.Sent.Count);
			Check.Equal("and records nothing", 0, (await fx.Rows()).Count);
		}

		// Disabled.
		var off = FullOptions(); off.Enabled = false;
		using (var fx = new Fx(off))
		{
			fx.AddStandardChain();
			var id = await fx.SubmitAsync();
			await fx.MoApprove(id);
			Check.Equal("Enabled=false: nothing is sent", 0, fx.Meta.Sent.Count);
			Check.Equal("Enabled=false: nothing is claimed", 0, (await fx.Rows()).Count);
		}

		// Missing language code: that one notification is skipped (never guessed), the others still work.
		var noLang = FullOptions(); noLang.PendingRm = new WelfareWhatsAppTemplate { TemplateName = "welfare_pending_rm", LanguageCode = "" };
		using (var fx = new Fx(noLang))
		{
			fx.AddStandardChain();
			var id = await fx.SubmitAsync();
			Check.Equal("submission still notified", 1, Of(fx, "welfare_scheme_submitted").Count());
			Check.Equal("MO approval succeeds", 200, Code(await fx.MoApprove(id)));
			Check.Equal("RM message skipped without a configured language code", 0, Of(fx, "welfare_pending_rm").Count());
		}

		// Wiring: both controllers notify only after their final SaveChanges, never for rejections.
		var root = FindRepoRoot();
		var approval = File.ReadAllText(Path.Combine(root, "SpicAPI", "Controllers", "WelfareSchemeApprovalController.cs"));
		var save = approval.IndexOf("NotifyApprovedAsync", StringComparison.Ordinal);
		var commit = approval.LastIndexOf("await _db.SaveChangesAsync();", save, StringComparison.Ordinal);
		Check.That("approval notification sits after the ProcessAction commit and is gated on isApproval",
			save > 0 && commit > 0 && approval.Substring(commit, save - commit).Contains("if (isApproval)"));
		var submit = File.ReadAllText(Path.Combine(root, "SpicAPI", "Controllers", "WelfareApplicationController.cs"));
		Check.That("submission notification is gated on !isDraft", submit.Contains("if (!isDraft)") && submit.Contains("NotifySubmittedAsync"));
		Check.Equal("submission and resubmission both notify", 2, System.Text.RegularExpressions.Regex.Matches(submit, "NotifySubmittedAsync").Count);
	}

	private static string FindRepoRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln"))) dir = dir.Parent;
		return dir?.FullName ?? throw new DirectoryNotFoundException("SpicOne.sln not found above the test binaries.");
	}
}
