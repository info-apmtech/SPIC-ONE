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
