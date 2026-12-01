using SPIC.Core.FarmerPortal;

namespace SPIC.RegressionHarness;

/// <summary>
/// Farmer password sign-up (docs/superpowers/specs/2026-12-01-farmer-password-signup-design.md): user name and
/// password rules, sign-up limits, and the rule that an unverified self-sign-up mobile never matches SAS records.
/// </summary>
internal static class FarmerPortalSignupTests
{
	private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

	public static void Run()
	{
		Console.WriteLine("Farmer portal: password sign-up rules");
		UserNames();
		Passwords();
		TrustedSasPhone();
		Limits();
		Lockout();
		Limiter();
		Dtos();
		LockoutWiring();
		SasMatchers();
		StaffSeesUnverified();
	}

	private static string Source(params string[] parts)
	{
		var dir = AppContext.BaseDirectory;
		while (dir is not null && !File.Exists(Path.Combine(dir, "SPIC.Core", "SPIC.Core.csproj")))
			dir = Path.GetDirectoryName(dir);
		return File.ReadAllText(Path.Combine(new[] { dir! }.Concat(parts).ToArray()));
	}

	private static void LockoutWiring()
	{
		Check.That("lockout: farmer wrong passwords count", FarmerSignupRules.CountsFailedPasswords(SPIC.Core.Entities.AppRole.Farmer));
		Check.That("lockout: admin wrong passwords never lock", !FarmerSignupRules.CountsFailedPasswords(SPIC.Core.Entities.AppRole.Admin));
		Check.That("lockout: staff wrong passwords never lock", !FarmerSignupRules.CountsFailedPasswords(SPIC.Core.Entities.AppRole.MDO));
		Check.That("lockout: dealer wrong passwords never lock", !FarmerSignupRules.CountsFailedPasswords(SPIC.Core.Entities.AppRole.Dealer));

		var login = Source("SpicAPI", "Controllers", "AuthenticationController.cs");
		Check.That("lockout: login counts wrong passwords only for farmers",
			login.Contains("CheckPasswordSignInAsync(user, model.Password, FarmerSignupRules.CountsFailedPasswords(user.Role))"));
		Check.That("lockout: a locked farmer is told to wait",
			login.Contains("result.IsLockedOut") && login.Contains("\"Too many wrong attempts. Try again in 15 minutes.\""));

		var program = Source("SpicAPI", "Program.cs");
		Check.That("lockout: Identity uses 5 tries / 15 minutes",
			System.Text.RegularExpressions.Regex.IsMatch(program, @"options\.Lockout\.MaxFailedAccessAttempts = [\w.]*FarmerSignupRules\.MaxFailedPasswords;")
			&& System.Text.RegularExpressions.Regex.IsMatch(program, @"options\.Lockout\.DefaultLockoutTimeSpan = [\w.]*FarmerSignupRules\.LockoutDuration;"));
	}

	private static void SasMatchers()
	{
		foreach (var file in new[]
		{
			new[] { "SpicAPI", "Controllers", "FarmerFertilizerController.cs" },
			new[] { "SpicAPI", "Controllers", "LabReportsController.cs" },
			new[] { "SpicAPI", "Controllers", "SasController.cs" },
			new[] { "SpicAPI", "Services", "FarmerAssistantContextLoader.cs" },
		})
		{
			var src = Source(file);
			Check.That($"sas phone: {file[^1]} selects CreatedBy and PhoneNumberConfirmed",
				src.Contains("u.UserName, u.PhoneNumber, u.PhoneNumberConfirmed, u.CreatedBy"));
			Check.That($"sas phone: {file[^1]} uses the trusted-phone rule",
				src.Contains("FarmerSignupRules.TrustedSasPhone(account?.PhoneNumber, account?.PhoneNumberConfirmed ?? false, account?.CreatedBy)"));
			Check.That($"sas phone: {file[^1]} no longer trusts the raw phone",
				!src.Contains("var phone = account?.PhoneNumber ?? \"\";"));
		}
	}

	private static void StaffSeesUnverified()
	{
		Check.That("call-backs: DTO says whether the farmer's number is verified",
			typeof(SPIC.Core.DTOs.StaffFarmerRequestDto).GetProperty("FarmerPhoneVerified")?.PropertyType == typeof(bool));
		var src = Source("SpicAPI", "Controllers", "FarmerRequestsController.cs");
		Check.That("call-backs: verified = confirmed, or not a self-sign-up account",
			src.Contains("FarmerPhoneVerified = ") && src.Contains("FarmerSignupRules.CreatedBy"));
	}

	private static void Limiter()
	{
		var limits = new SignupLimits(5, 200);
		var limiter = new SpicAPI.Services.FarmerSignupLimiter();
		for (var i = 0; i < 5; i++)
			Check.Equal($"limiter: sign-up {i + 1} from one IP allowed", SignupOutcome.Allowed, limiter.TryAcquire("10.0.0.1", Now.AddSeconds(i), limits).Outcome);
		var sixth = limiter.TryAcquire("10.0.0.1", Now.AddSeconds(10), limits);
		Check.Equal("limiter: 6th from one IP refused", SignupOutcome.IpHourLimit, sixth.Outcome);
		Check.Equal("limiter: retry when the first leaves the hour", 3600 - 10, sixth.RetryAfterSeconds);
		Check.Equal("limiter: another IP still allowed", SignupOutcome.Allowed, limiter.TryAcquire("10.0.0.2", Now.AddSeconds(11), limits).Outcome);
		Check.Equal("limiter: allowed again after the hour", SignupOutcome.Allowed, limiter.TryAcquire("10.0.0.1", Now.AddMinutes(61), limits).Outcome);

		var refusedDoesNotCount = new SpicAPI.Services.FarmerSignupLimiter();
		var tight = new SignupLimits(1, 200);
		refusedDoesNotCount.TryAcquire("10.0.0.9", Now, tight);
		for (var i = 0; i < 3; i++) refusedDoesNotCount.TryAcquire("10.0.0.9", Now.AddMinutes(1), tight);
		Check.Equal("limiter: refused attempts do not push the window", SignupOutcome.Allowed,
			refusedDoesNotCount.TryAcquire("10.0.0.9", Now.AddMinutes(60).AddSeconds(1), tight).Outcome);

		var global = new SpicAPI.Services.FarmerSignupLimiter();
		var globalLimits = new SignupLimits(5, 3);
		global.TryAcquire(null, Now, globalLimits);
		global.TryAcquire("10.0.0.3", Now, globalLimits);
		global.TryAcquire("10.0.0.4", Now, globalLimits);
		Check.Equal("limiter: null IP still counts for all sign-ups", SignupOutcome.GlobalHourLimit, global.TryAcquire("10.0.0.5", Now, globalLimits).Outcome);
		Check.Equal("limiter: null IP refused by the global cap", SignupOutcome.GlobalHourLimit, global.TryAcquire(null, Now, globalLimits).Outcome);
	}

	private static void Dtos()
	{
		Check.That("dto: FarmerAuthError names the field in error", typeof(SPIC.Core.DTOs.FarmerAuthError).GetProperty("Field") is not null);
		Check.That("dto: FarmerSignupDto carries user name, password and phone",
			new[] { "UserName", "Password", "Phone" }.All(p => typeof(SPIC.Core.DTOs.FarmerSignupDto).GetProperty(p) is not null));
		Check.That("dto: FarmerAuthOptionsDto says whether the mobile code is available",
			typeof(SPIC.Core.DTOs.FarmerAuthOptionsDto).GetProperty("MobileCodeAvailable")?.PropertyType == typeof(bool));
	}

	private static void UserNames()
	{
		foreach (var ok in new[] { "ravi.k", "farmer_01", "Ravi", "abcd", new string('a', 30) })
			Check.That($"signup: user name '{ok}' is valid", FarmerSignupRules.UserNameError(ok) is null);

		Check.Equal("signup: empty user name", "Please choose a user name.", FarmerSignupRules.UserNameError(""));
		Check.Equal("signup: null user name", "Please choose a user name.", FarmerSignupRules.UserNameError(null));
		Check.Equal("signup: 3 characters is too short", "User name must be 4 to 30 characters.", FarmerSignupRules.UserNameError("abc"));
		Check.Equal("signup: 31 characters is too long", "User name must be 4 to 30 characters.", FarmerSignupRules.UserNameError(new string('a', 31)));
		Check.Equal("signup: a space is refused", "Use only letters, numbers, dot (.) and underscore (_).", FarmerSignupRules.UserNameError("ravi kumar"));
		Check.Equal("signup: @ is refused", "Use only letters, numbers, dot (.) and underscore (_).", FarmerSignupRules.UserNameError("ravi@x"));
		Check.Equal("signup: Tamil letters are refused (ASCII only)", "Use only letters, numbers, dot (.) and underscore (_).", FarmerSignupRules.UserNameError("ரவிகுமார்"));
		Check.Equal("signup: a mobile number is not a user name", "User name must contain at least one letter.", FarmerSignupRules.UserNameError("9876543210"));
		Check.Equal("signup: only underscores is not a user name", "User name must contain at least one letter.", FarmerSignupRules.UserNameError("____"));
		Check.Equal("signup: the OTP account pattern is reserved", "This user name is not available.", FarmerSignupRules.UserNameError("f9876543210"));
		Check.Equal("signup: the OTP account pattern is reserved in capitals too", "This user name is not available.", FarmerSignupRules.UserNameError("F9876543210"));
		Check.That("signup: 'f' + 9 digits is not reserved", FarmerSignupRules.UserNameError("f987654321") is null);
		Check.Equal("signup: user name trimmed", "ravi", FarmerSignupRules.NormaliseUserName("  ravi "));
		Check.Equal("signup: null user name normalises to empty", "", FarmerSignupRules.NormaliseUserName(null));
		Check.That("signup: surrounding spaces do not make a valid name invalid", FarmerSignupRules.UserNameError("  ravi ") is null);
	}

	private static void Passwords()
	{
		Check.Equal("signup: 7-character password refused", "Password must be at least 8 characters.", FarmerSignupRules.PasswordError("1234567"));
		Check.That("signup: 8-character password accepted", FarmerSignupRules.PasswordError("12345678") is null);
		Check.Equal("signup: no password refused", "Password must be at least 8 characters.", FarmerSignupRules.PasswordError(null));
	}

	private static void TrustedSasPhone()
	{
		const string phone = "9876543210";
		Check.Equal("sas phone: unverified self-sign-up number is not used", "", FarmerSignupRules.TrustedSasPhone(phone, false, FarmerSignupRules.CreatedBy));
		Check.Equal("sas phone: verified self-sign-up number is used", phone, FarmerSignupRules.TrustedSasPhone(phone, true, FarmerSignupRules.CreatedBy));
		Check.Equal("sas phone: OTP account number is used", phone, FarmerSignupRules.TrustedSasPhone(phone, false, "FarmerOtp"));
		Check.Equal("sas phone: staff-created account number is used", phone, FarmerSignupRules.TrustedSasPhone(phone, false, null));
		Check.Equal("sas phone: no number is empty", "", FarmerSignupRules.TrustedSasPhone(null, true, null));
		Check.Equal("sas phone: created-by marker", "FarmerSignup", FarmerSignupRules.CreatedBy);
	}

	private static void Limits()
	{
		Check.Equal("signup limits: defaults", new SignupLimits(5, 200), SignupLimits.From(null, null));
		Check.Equal("signup limits: non-positive falls back", new SignupLimits(5, 200), SignupLimits.From("0", "-1"));
		Check.Equal("signup limits: junk falls back", new SignupLimits(5, 200), SignupLimits.From("x", ""));
		Check.Equal("signup limits: configured", new SignupLimits(3, 50), SignupLimits.From("3", "50"));

		var limits = new SignupLimits(5, 200);
		List<DateTime> Ago(params int[] minutes) => minutes.Select(m => Now.AddMinutes(-m)).ToList();

		Check.Equal("signup limits: 4 from this IP is allowed", SignupOutcome.Allowed,
			FarmerSignupRules.DecideSignup(Now, Ago(1, 2, 3, 4), Ago(1, 2, 3, 4), limits).Outcome);

		var ipHit = FarmerSignupRules.DecideSignup(Now, Ago(40, 30, 20, 10, 5), Ago(40, 30, 20, 10, 5), limits);
		Check.Equal("signup limits: 5th from this IP in the hour is refused", SignupOutcome.IpHourLimit, ipHit.Outcome);
		Check.Equal("signup limits: retry when the oldest leaves the hour", 20 * 60, ipHit.RetryAfterSeconds);

		Check.Equal("signup limits: attempts older than an hour do not count", SignupOutcome.Allowed,
			FarmerSignupRules.DecideSignup(Now, Ago(61, 62, 70, 90, 120, 1), Ago(1), limits).Outcome);

		var global = Enumerable.Range(0, 200).Select(i => Now.AddSeconds(-i - 1)).ToList();
		var globalHit = FarmerSignupRules.DecideSignup(Now, Ago(1), global, limits);
		Check.Equal("signup limits: 200 in the hour stops all sign-ups", SignupOutcome.GlobalHourLimit, globalHit.Outcome);
		Check.That("signup limits: global retry is at least 1 s", globalHit.RetryAfterSeconds >= 1);

		Check.Equal("signup limits: the IP limit wins when both are hit", SignupOutcome.IpHourLimit,
			FarmerSignupRules.DecideSignup(Now, Ago(1, 2, 3, 4, 5), global, limits).Outcome);

		var edge = FarmerSignupRules.DecideSignup(Now, new List<DateTime> { Now.AddMinutes(-60).AddMilliseconds(1), Now, Now, Now, Now }, Ago(), limits);
		Check.That("signup limits: retry is never below 1 s", edge.RetryAfterSeconds >= 1);
	}

	private static void Lockout()
	{
		Check.Equal("lockout: 5 wrong passwords", 5, FarmerSignupRules.MaxFailedPasswords);
		Check.Equal("lockout: 15 minutes", TimeSpan.FromMinutes(15), FarmerSignupRules.LockoutDuration);
	}
}
