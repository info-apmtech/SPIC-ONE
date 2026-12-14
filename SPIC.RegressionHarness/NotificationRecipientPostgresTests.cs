using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using SpicAPI.Services;
using SpicAPI.Services.Compliance;
using Spic.Infrastructure.Data;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Recipient lookup (<see cref="NotificationContactResolver"/>, <see cref="NotificationAudienceResolver"/>) against a real
/// PostgreSQL named by env var <c>SPIC_TEST_PG</c> (the local dev database only), where every NOT NULL column and the
/// real query translation count. Each test seeds its users, employee rows, logins and designations inside one
/// transaction that is always rolled back, so nothing stays behind. Ids carry a per-test tag and the numeric
/// scopes (region, state, headquarters) are random, so rows already in the database never change an expectation.
/// </summary>
internal static class NotificationRecipientPostgresTests
{
	public static void Run()
	{
		Console.WriteLine("Notification recipients (PostgreSQL)");
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  notification recipients (SPIC_TEST_PG not set)");
			return;
		}

		Pg_Contact_Default_IdentityEmailWinsThenEmployeeEmail(cs);
		Pg_Contact_Default_OfficialPhoneWinsThenIdentityPhone(cs);
		Pg_Contact_IdentityOnly_NoEmployeeEmailFallback(cs);
		Pg_Contact_OfficialOnly_NoIdentityPhoneFallback(cs);
		Pg_Contact_UsesNewestActiveLogin(cs);
		Pg_Audience_RoleHqPermission(cs);
		Pg_Parity_ComplianceEmails(cs);
		Pg_Parity_WelfareStaffPhones(cs);
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private static AppDbContext NewDb(string cs) => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);

	/// <summary>
	/// Seeds through the given context, inside the test's transaction. Every DateTime is set to UTC explicitly: the harness
	/// does not set the API's legacy timestamp switch, so a Local default (DateTime.Now) cannot be written.
	/// </summary>
	private sealed class Seeder(AppDbContext db, string tag)
	{
		public string Tag { get; } = tag;
		public string Id(string name) => Tag + name;

		public void User(string name, string? email = null, string? phone = null, bool active = true, AppRole role = AppRole.MDO, int? designationId = null)
		{
			db.Users.Add(new UserInfo
			{
				Id = Id(name), UserName = Id(name), Name = name, Email = email, PhoneNumber = phone, Password = "x", UpdatedBy = "test",
				IsActive = active, Role = role, DesignationId = designationId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
			});
			db.SaveChanges();
		}

		/// <summary>An employee record; the columns are NOT NULL in the database, so "no value" is an empty string.</summary>
		public int Info(string name, string email = "", string official = "")
		{
			var info = new EmployeeInformation
			{
				EmployeeCode = "", Name = name, PersonalPhoneNumber = "", OfficialPhoneNumber = official, Email = email, CreatedBy = "test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
			};
			db.EmployeeInformation.Add(info);
			db.SaveChanges();
			return info.Id;
		}

		/// <summary>Logins are saved one at a time, so a later call always has the higher Id.</summary>
		public int Login(string userName, int infoId, AppRole role = AppRole.MDO, bool active = true, int region = 0, int state = 0, int hq = 0, int[]? hqs = null)
		{
			var login = new Employeelogin
			{
				UserId = Id(userName), Role = role, RegionId = region, StateId = state, HeadquartersId = hq, HeadquartersIds = hqs,
				IsActive = active, EmployeeInformationID = infoId,
			};
			db.Employeelogins.Add(login);
			db.SaveChanges();
			return login.Id;
		}

		public int Designation(string name, string roleAccess, bool active = true)
		{
			var d = new Designation { Name = Tag + name, RoleAccess = roleAccess, IsActive = active, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
			db.Designations.Add(d);
			db.SaveChanges();
			return d.Id;
		}
	}

	/// <summary>Runs <paramref name="body"/> in a transaction that is always rolled back.</summary>
	private static void InRolledBackTx(string cs, Action<AppDbContext, Seeder> body)
	{
		using var db = NewDb(cs);
		using var tx = db.Database.BeginTransaction();
		try { body(db, new Seeder(db, "t" + Guid.NewGuid().ToString("N")[..12] + "-")); }
		finally { tx.Rollback(); }
	}

	private static NotificationContactResolver Resolver() => new(new Monitor<WhatsAppOptions>(new WhatsAppOptions()));

	private static IReadOnlyDictionary<string, NotificationContact> Resolve(AppDbContext db, Seeder s, string[] names, NotificationContactRule rule,
		NotificationPhoneFormat format = NotificationPhoneFormat.Indian) =>
		Resolver().ResolveAsync(names.Select(s.Id).ToList(), rule, format, db, default).GetAwaiter().GetResult();

	// ---- contact rules ----------------------------------------------------------------------------

	private static void Pg_Contact_Default_IdentityEmailWinsThenEmployeeEmail(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		s.User("both", email: " Identity@x.com ");
		s.Login("both", s.Info("both", email: "employee@x.com"));
		s.User("employeeOnly");
		s.Login("employeeOnly", s.Info("employeeOnly", email: " employee2@x.com "));
		s.User("blankIdentity", email: "   ");
		s.Login("blankIdentity", s.Info("blankIdentity", email: "employee3@x.com"));
		s.User("nobody");
		s.User("noInfoEmail");
		s.Login("noInfoEmail", s.Info("noInfoEmail"));

		var r = Resolve(db, s, new[] { "both", "employeeOnly", "blankIdentity", "nobody", "noInfoEmail", "missing" }, NotificationContactRule.Default);
		Check.Equal("Pg default email: Identity address wins and is trimmed", "Identity@x.com", r[s.Id("both")].Email);
		Check.Equal("Pg default email: no Identity address gives the employee record's, trimmed", "employee2@x.com", r[s.Id("employeeOnly")].Email);
		Check.Equal("Pg default email: a whitespace Identity address falls back to the employee's", "employee3@x.com", r[s.Id("blankIdentity")].Email);
		Check.That("Pg default email: user with no login and no address has none", r[s.Id("nobody")].Email == null);
		Check.That("Pg default email: employee record with a blank address has none", r[s.Id("noInfoEmail")].Email == null);
		Check.That("Pg default email: an unknown user id has no entry", !r.ContainsKey(s.Id("missing")));
	});

	private static void Pg_Contact_Default_OfficialPhoneWinsThenIdentityPhone(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		s.User("both", phone: "9123456789");
		s.Login("both", s.Info("both", official: "98765 43210"));
		s.User("identityOnly", phone: "+91 91234 56789");
		s.Login("identityOnly", s.Info("identityOnly"));
		s.User("badOfficial", phone: "9123456789");
		s.Login("badOfficial", s.Info("badOfficial", official: "12345"));
		s.User("noLogin", phone: "9123456789");
		s.User("nothing");

		var r = Resolve(db, s, new[] { "both", "identityOnly", "badOfficial", "noLogin", "nothing" }, NotificationContactRule.Default);
		Check.Equal("Pg default phone: the official number wins", "919876543210", r[s.Id("both")].Phone);
		Check.Equal("Pg default phone: blank official number falls back to the Identity phone", "919123456789", r[s.Id("identityOnly")].Phone);
		Check.Equal("Pg default phone: an invalid official number falls back to the Identity phone", "919123456789", r[s.Id("badOfficial")].Phone);
		Check.Equal("Pg default phone: no login uses the Identity phone", "919123456789", r[s.Id("noLogin")].Phone);
		Check.That("Pg default phone: no number anywhere gives none", r[s.Id("nothing")].Phone == null);
	});

	private static void Pg_Contact_IdentityOnly_NoEmployeeEmailFallback(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		s.User("fallbackCandidate", email: "");
		s.Login("fallbackCandidate", s.Info("fallbackCandidate", email: "employee@x.com"));
		s.User("hasIdentity", email: "me@x.com");
		s.Login("hasIdentity", s.Info("hasIdentity", email: "employee2@x.com"));

		var rule = new NotificationContactRule(NotificationEmailSource.IdentityOnly, NotificationPhoneSource.OfficialThenIdentity);
		var r = Resolve(db, s, new[] { "fallbackCandidate", "hasIdentity" }, rule);
		Check.That("Pg IdentityOnly: an empty Identity email is not replaced by the employee's", r[s.Id("fallbackCandidate")].Email == null);
		Check.Equal("Pg IdentityOnly: an Identity email is still used", "me@x.com", r[s.Id("hasIdentity")].Email);
		var fallback = Resolve(db, s, new[] { "fallbackCandidate" }, NotificationContactRule.Default);
		Check.Equal("Pg IdentityOnly: the default rule does fall back (control)", "employee@x.com", fallback[s.Id("fallbackCandidate")].Email);
	});

	private static void Pg_Contact_OfficialOnly_NoIdentityPhoneFallback(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		s.User("fallbackCandidate", phone: "9123456789");
		s.Login("fallbackCandidate", s.Info("fallbackCandidate"));
		s.User("noLogin", phone: "9123456789");
		s.User("hasOfficial", phone: "9123456789");
		s.Login("hasOfficial", s.Info("hasOfficial", official: "9876543210"));

		var rule = new NotificationContactRule(NotificationEmailSource.IdentityThenEmployee, NotificationPhoneSource.OfficialOnly);
		var r = Resolve(db, s, new[] { "fallbackCandidate", "noLogin", "hasOfficial" }, rule);
		Check.That("Pg OfficialOnly: an empty official number is not replaced by the Identity phone", r[s.Id("fallbackCandidate")].Phone == null);
		Check.That("Pg OfficialOnly: a user with no login has no number", r[s.Id("noLogin")].Phone == null);
		Check.Equal("Pg OfficialOnly: the official number is used", "919876543210", r[s.Id("hasOfficial")].Phone);
		var fallback = Resolve(db, s, new[] { "fallbackCandidate" }, NotificationContactRule.Default);
		Check.Equal("Pg OfficialOnly: the default rule does fall back (control)", "919123456789", fallback[s.Id("fallbackCandidate")].Phone);
	});

	private static void Pg_Contact_UsesNewestActiveLogin(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		var rule = new NotificationContactRule(NotificationEmailSource.IdentityThenEmployee, NotificationPhoneSource.OfficialOnly);

		s.User("twoActive");
		s.Login("twoActive", s.Info("old", email: "old@x.com", official: "9000000001"));
		s.Login("twoActive", s.Info("new", email: "new@x.com", official: "9000000002"));

		s.User("newestInactive");
		s.Login("newestInactive", s.Info("active", email: "active@x.com", official: "9000000003"));
		s.Login("newestInactive", s.Info("inactive", email: "inactive@x.com", official: "9000000004"), active: false);

		s.User("onlyInactive");
		s.Login("onlyInactive", s.Info("onlyInactive", email: "none@x.com", official: "9000000005"), active: false);

		var r = Resolve(db, s, new[] { "twoActive", "newestInactive", "onlyInactive" }, rule);
		Check.Equal("Pg newest login: the higher Id decides the email", "new@x.com", r[s.Id("twoActive")].Email);
		Check.Equal("Pg newest login: the higher Id decides the phone", "919000000002", r[s.Id("twoActive")].Phone);
		Check.Equal("Pg newest login: an inactive newest login is ignored (email)", "active@x.com", r[s.Id("newestInactive")].Email);
		Check.Equal("Pg newest login: an inactive newest login is ignored (phone)", "919000000003", r[s.Id("newestInactive")].Phone);
		Check.That("Pg newest login: a user whose only login is inactive has no employee address or number",
			r[s.Id("onlyInactive")].Email == null && r[s.Id("onlyInactive")].Phone == null);
	});

	// ---- audience ---------------------------------------------------------------------------------

	private static void Pg_Audience_RoleHqPermission(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		var hq = 900_000 + Random.Shared.Next(0, 99_999);
		var hq2 = hq + 100_000;
		var approver = s.Designation("approver", "PublicityReview.View,PublicityReview.Approve");
		var other = s.Designation("other", "Dashboard.View");
		var retired = s.Designation("retired", "PublicityReview.View", active: false);

		s.User("mdo1", role: AppRole.MDO, designationId: approver);
		s.User("mdo2", role: AppRole.MDO, designationId: other);
		s.User("mdoOff", role: AppRole.MDO, active: false, designationId: approver);
		s.User("rm1", role: AppRole.RM, designationId: approver);
		s.User("mdoRetired", role: AppRole.MDO, designationId: retired);
		var info = s.Info("shared");
		s.Login("mdo1", info, AppRole.MDO, hq: hq);
		s.Login("mdo2", info, AppRole.MDO, hq: 1, hqs: new[] { hq, hq + 1 });
		s.Login("mdoOff", info, AppRole.MDO, hq: hq);
		s.Login("rm1", info, AppRole.RM, hq: hq);
		// An old login at the HQ superseded by the current one elsewhere: only the current row counts.
		s.Login("mdoRetired", info, AppRole.MDO, hq: hq);
		s.Login("mdoRetired", info, AppRole.MDO, hq: hq2);

		var resolver = new NotificationAudienceResolver();
		var mine = new[] { "mdo1", "mdo2", "mdoOff", "rm1", "mdoRetired" }.Select(s.Id).ToHashSet();
		// Rows already in the database may also match a role or a permission, so only the seeded users are compared.
		List<string> Resolve(string? role, int? hqId, string? permission) =>
			resolver.ResolveUserIdsAsync(new NotificationAudience(role, hqId, permission), db, default).GetAwaiter().GetResult()
				.Where(mine.Contains).OrderBy(x => x, StringComparer.Ordinal).ToList();
		List<string> Ids(params string[] names) => names.Select(s.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();

		Check.That("Pg audience role: active users with the role, inactive excluded", Resolve("MDO", null, null).SequenceEqual(Ids("mdo1", "mdo2", "mdoRetired")));
		Check.That("Pg audience role: case-insensitive", Resolve("mdo", null, null).SequenceEqual(Ids("mdo1", "mdo2", "mdoRetired")));
		Check.That("Pg audience role: unknown role selects nobody", Resolve("NoSuchRole", null, null).Count == 0);
		Check.That("Pg audience HQ: HeadquartersId, HeadquartersIds, current login only, inactive user excluded",
			Resolve(null, hq, null).SequenceEqual(Ids("mdo1", "mdo2", "rm1")));
		Check.That("Pg audience HQ: the superseded login's old HQ does not count", !Resolve(null, hq, null).Contains(s.Id("mdoRetired")));
		Check.That("Pg audience HQ: the second HQ in HeadquartersIds counts", Resolve(null, hq + 1, null).SequenceEqual(Ids("mdo2")));
		Check.That("Pg audience HQ: the current login's HQ counts", Resolve(null, hq2, null).SequenceEqual(Ids("mdoRetired")));
		Check.That("Pg audience role AND HQ", Resolve("MDO", hq, null).SequenceEqual(Ids("mdo1", "mdo2")));
		Check.That("Pg audience permission: active designation and active user", Resolve(null, null, "PublicityReview").SequenceEqual(Ids("mdo1", "rm1")));
		Check.That("Pg audience permission: Page.Action", Resolve(null, null, "PublicityReview.Approve").SequenceEqual(Ids("mdo1", "rm1")));
		Check.That("Pg audience permission: an action the designation lacks", Resolve(null, null, "Dashboard.Approve").Count == 0);
		Check.That("Pg audience role AND HQ AND permission", Resolve("MDO", hq, "PublicityReview").SequenceEqual(Ids("mdo1")));
		Check.That("Pg audience: an empty audience selects nobody", Resolve(null, null, null).Count == 0);
	});

	// ---- parity with the modules' own lookups -----------------------------------------------------

	private static void Pg_Parity_ComplianceEmails(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		s.User("a", email: "a@x.com");
		s.User("b", email: "B@x.com");
		s.User("sameAsB", email: " b@X.com ");
		s.User("blank", email: "");
		s.User("spaces", email: "   ");
		s.User("noEmail");
		s.User("employeeOnly");
		s.Login("employeeOnly", s.Info("employeeOnly", email: "employee@x.com"));
		var names = new[] { "a", "b", "sameAsB", "blank", "spaces", "noEmail", "employeeOnly", "missing" };
		var ids = names.Select(s.Id).ToList();

		// What ComplianceNotifier queries, then what ComplianceMailService does to it before sending (trim, drop blanks, de-duplicate ignoring case).
		var moduleSet = ComplianceNotifier.EmailAddressesAsync(db, ids).GetAwaiter().GetResult()
			.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

		var rule = new NotificationContactRule(NotificationEmailSource.IdentityOnly, NotificationPhoneSource.OfficialThenIdentity);
		var librarySet = Resolve(db, s, names, rule).Values.Where(c => c.Email != null).Select(c => c.Email!).ToHashSet(StringComparer.OrdinalIgnoreCase);

		Check.That("Pg parity Compliance: the module's address set is the seeded Identity addresses", moduleSet.SetEquals(new[] { "a@x.com", "b@x.com" }));
		Check.That("Pg parity Compliance: IdentityOnly gives the same address set as ComplianceNotifier's query", librarySet.SetEquals(moduleSet));
	});

	private static void Pg_Parity_WelfareStaffPhones(string cs) => InRolledBackTx(cs, (db, s) =>
	{
		var region = 700_000 + Random.Shared.Next(0, 99_999);
		var state = region + 100_000;
		var sdwa = s.Designation("sdwa", "SDWA.Entry,SchemeApproval.View");
		var sdwaAdmin = s.Designation("sdwaAdmin", "SDWAAdmin.Entry");
		var retired = s.Designation("retired", "SDWA.Entry", active: false);

		// RM: active login of the role in the region, on an active user of the role; the newest such login decides.
		s.User("rm1", role: AppRole.RM, phone: "9111111111");
		s.Login("rm1", s.Info("rm1", official: "9876543210"), AppRole.RM, region: region);
		s.User("rm2", role: AppRole.RM);
		s.Login("rm2", s.Info("rm2-old", official: "9000000001"), AppRole.RM, region: region);
		s.Login("rm2", s.Info("rm2-new", official: "+44 7911 123456"), AppRole.RM, region: region);
		s.User("rmOff", role: AppRole.RM, active: false);
		s.Login("rmOff", s.Info("rmOff", official: "9000000002"), AppRole.RM, region: region);
		s.User("rmBlank", role: AppRole.RM, phone: "9222222222");
		s.Login("rmBlank", s.Info("rmBlank"), AppRole.RM, region: region);
		s.User("rmElsewhere", role: AppRole.RM);
		s.Login("rmElsewhere", s.Info("rmElsewhere", official: "9000000003"), AppRole.RM, region: region + 1);

		// SMM: by state.
		s.User("smm1", role: AppRole.SMM);
		s.Login("smm1", s.Info("smm1", official: "09876543211"), AppRole.SMM, state: state);
		s.User("smm2", role: AppRole.SMM);
		s.Login("smm2", s.Info("smm2", official: "00447911123457"), AppRole.SMM, state: state);

		// Designation holders.
		s.User("hod1", role: AppRole.AVP, designationId: sdwa);
		s.Login("hod1", s.Info("hod1", official: "9876543212"), AppRole.AVP);
		s.User("hodNoLogin", role: AppRole.AVP, designationId: sdwa, phone: "9333333333");
		s.User("hodRetired", role: AppRole.AVP, designationId: retired);
		s.Login("hodRetired", s.Info("hodRetired", official: "9000000004"), AppRole.AVP);
		s.User("admin1", role: AppRole.RMD, designationId: sdwaAdmin);
		s.Login("admin1", s.Info("admin1", official: "12345"), AppRole.RMD);

		var notifier = new WelfareWhatsAppNotifier(db, null!, new Monitor<WelfareWhatsAppOptions>(new WelfareWhatsAppOptions()),
			new Monitor<WhatsAppOptions>(new WhatsAppOptions()), NullLogger<WelfareWhatsAppNotifier>.Instance, null!, null!);
		var rule = new NotificationContactRule(NotificationEmailSource.IdentityThenEmployee, NotificationPhoneSource.OfficialOnly);

		// Both sides compared on the users the module itself selected, as the number a send would use (null = skipped).
		void Compare(string label, IReadOnlyList<WelfareWhatsAppNotifier.Recipient> module, params string[] expectedUsers)
		{
			var mine = module.Where(r => r.UserId != null && r.UserId.StartsWith(s.Tag, StringComparison.Ordinal)).ToList();
			Check.That($"Pg parity Welfare {label}: the module selected the expected users",
				mine.Select(r => r.UserId!).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(expectedUsers.Select(s.Id).OrderBy(x => x, StringComparer.Ordinal)));
			var library = Resolver().ResolveAsync(mine.Select(r => r.UserId!).ToList(), rule, NotificationPhoneFormat.International, db, default).GetAwaiter().GetResult();
			var allMatch = mine.All(r => library.TryGetValue(r.UserId!, out var c)
				&& c.Phone == WhatsAppService.NormalizePhoneNumber(r.RawPhone, "91"));
			Check.That($"Pg parity Welfare {label}: OfficialOnly + International gives the number the module would send to", allMatch);
		}

		Compare("RM", notifier.LoginRecipientsAsync(AppRole.RM, l => l.RegionId == region, "RM").GetAwaiter().GetResult(), "rm1", "rm2", "rmBlank");
		Compare("SMM", notifier.LoginRecipientsAsync(AppRole.SMM, l => l.StateId == state, "SM").GetAwaiter().GetResult(), "smm1", "smm2");
		Compare("SDWA", notifier.PermissionRecipientsAsync(PagePermission.SDWA, "DGM").GetAwaiter().GetResult(), "hod1");
		Compare("SDWAAdmin", notifier.PermissionRecipientsAsync(PagePermission.SDWAAdmin, "Admin").GetAwaiter().GetResult(), "admin1");

		var numbers = Resolver().ResolveAsync(new[] { s.Id("rm1"), s.Id("rm2"), s.Id("rmBlank"), s.Id("smm1"), s.Id("smm2"), s.Id("hod1"), s.Id("admin1"), s.Id("hodNoLogin") },
			rule, NotificationPhoneFormat.International, db, default).GetAwaiter().GetResult();
		Check.Equal("Pg parity Welfare: Indian staff number", "919876543210", numbers[s.Id("rm1")].Phone);
		Check.Equal("Pg parity Welfare: the newest login's foreign number keeps its own country code", "447911123456", numbers[s.Id("rm2")].Phone);
		Check.That("Pg parity Welfare: no official number gives none, not the Identity phone", numbers[s.Id("rmBlank")].Phone == null);
		// The WhatsApp library only strips "00"; an 11-digit number with one leading 0 is passed through as it is (as Welfare does today).
		Check.Equal("Pg parity Welfare: a single leading 0 is kept (the library only drops 00)", "09876543211", numbers[s.Id("smm1")].Phone);
		Check.Equal("Pg parity Welfare: a 00 prefix is dropped", "447911123457", numbers[s.Id("smm2")].Phone);
		Check.That("Pg parity Welfare: a designation holder with no login has no number", numbers[s.Id("hodNoLogin")].Phone == null);
		Check.That("Pg parity Welfare: a too-short official number gives none", numbers[s.Id("admin1")].Phone == null);
	});
}
