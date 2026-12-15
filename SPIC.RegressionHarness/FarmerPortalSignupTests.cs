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
		LoginPage();
		ClientIpForSignup();
		FinalReviewFixes();
		PhoneBox();
		PublicityBellSkipsFarmers();
	}

	private sealed class CountingHandler : HttpMessageHandler
	{
		public int Calls;
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			Interlocked.Increment(ref Calls);
			return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
			{
				Content = new StringContent("{\"count\":0}", System.Text.Encoding.UTF8, "application/json")
			});
		}
	}

	/// <summary>Farmers have no Publicity: the unread-count call is refused for them by the API's farmer filter and
	/// each refusal showed "This is not available in the farmer app." (three toasts right after sign-in).</summary>
	private static void PublicityBellSkipsFarmers()
	{
		int CallsFor(SPIC.Core.Entities.AppRole role)
		{
			var handler = new CountingHandler();
			var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
			var login = TestLogin.SignedOut();
			var api = new SPIC.MauiBlazorApp.Shared.Services.PublicityApi(http, login, new SPIC.MauiBlazorApp.Shared.Services.ToastService());
			using var state = new SPIC.MauiBlazorApp.Shared.Services.PublicityNotificationState(api, login);
			login.Token = TestLogin.As(role, "").Token; // sign-in: LoginState.OnChange
			state.RefreshAsync().GetAwaiter().GetResult();
			Thread.Sleep(200);
			return handler.Calls;
		}

		Check.Equal("publicity bell: a signed-in farmer never asks for the unread count", 0, CallsFor(SPIC.Core.Entities.AppRole.Farmer));
		Check.That("publicity bell: an RM still does", CallsFor(SPIC.Core.Entities.AppRole.RM) > 0);
	}

	private static void PhoneBox()
	{
		// The +91 is shown beside the box, so the box itself holds at most the 10 digits.
		Check.Equal("phone box: an 11th typed digit is dropped", "9876543210", FarmerPhone.InputDigits("98765432101"));
		Check.Equal("phone box: a pasted +91 number keeps its 10 digits", "9876543210", FarmerPhone.InputDigits("+91 98765 43210"));
		Check.Equal("phone box: a pasted 0091 number too", "9876543210", FarmerPhone.InputDigits("0091 98765 43210"));
		Check.Equal("phone box: a leading 0 is dropped", "9876543210", FarmerPhone.InputDigits("09876543210"));
		Check.Equal("phone box: spaces, dashes and letters are dropped", "98765432", FarmerPhone.InputDigits("98765-43a2"));
		Check.Equal("phone box: Tamil digits are dropped (ASCII only)", "9", FarmerPhone.InputDigits("9௮௭"));
		Check.Equal("phone box: empty stays empty", "", FarmerPhone.InputDigits(null));
		Check.Equal("phone box: a partly typed number is kept", "98765", FarmerPhone.InputDigits("98765"));

		foreach (var file in new[] { "FarmerSignUp.razor", "FarmerMobileSignIn.razor" })
		{
			var src = Source("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Components", "FarmerPortal", file);
			Check.That($"phone box: {file} keeps at most 10 digits as you type", src.Contains("FarmerPhone.InputDigits("));
		}
	}

	private static void FinalReviewFixes()
	{
		// F1: "/" on a device whose last sign-in was a farmer opens the mobile view in place (navigating to
		// /login?mode=mobile reused this page and left it blank).
		Check.Equal("start page: '/' after a farmer sign-in shows the normal form (owner, 2026-12-01)", (string?)null, SPIC.MauiBlazorApp.Shared.Services.LoginModes.Requested(null));
		Check.Equal("start page: ?mode=mobile is read", "mobile", SPIC.MauiBlazorApp.Shared.Services.LoginModes.Requested("mobile"));
		Check.Equal("F1: ?mode=signup is read", "signup", SPIC.MauiBlazorApp.Shared.Services.LoginModes.Requested("signup"));
		Check.Equal("F1: unknown mode ignored", (string?)null, SPIC.MauiBlazorApp.Shared.Services.LoginModes.Requested("admin"));
		var page = Source("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "Login.razor");
		Check.That("F1: the login page never navigates to itself for the farmer view", !page.Contains("Nav.NavigateTo(SessionPersistence.FarmerLoginPath"));
		Check.That("start page: the login page no longer opens the mobile view for 'last sign-in was a farmer'", !page.Contains("LastSignInWasFarmerAsync"));

		// F4: the staff form never waits for the options call.
		Check.That("F4: plain /login does not wait for the options", !SPIC.MauiBlazorApp.Shared.Services.LoginModes.WaitForOptions(null));
		Check.That("F4: a farmer view waits for the options", SPIC.MauiBlazorApp.Shared.Services.LoginModes.WaitForOptions("mobile")
			&& SPIC.MauiBlazorApp.Shared.Services.LoginModes.WaitForOptions("signup"));
		var both = new SPIC.Core.DTOs.FarmerAuthOptionsDto { MobileCodeAvailable = true, SignupAvailable = true };
		var none = new SPIC.Core.DTOs.FarmerAuthOptionsDto();
		Check.Equal("F4: mobile view when SMS works", ("mobile", (string?)null), SPIC.MauiBlazorApp.Shared.Services.LoginModes.Resolve("mobile", both));
		Check.Equal("F4: no SMS -> password form with the mobile-unavailable note", ((string?)null, (string?)SPIC.MauiBlazorApp.Shared.Services.LoginModes.MobileUnavailableNote),
			SPIC.MauiBlazorApp.Shared.Services.LoginModes.Resolve("mobile", none));
		Check.Equal("F3: sign-up closed -> password form with the signup-unavailable note", ((string?)null, (string?)SPIC.MauiBlazorApp.Shared.Services.LoginModes.SignUpUnavailableNote),
			SPIC.MauiBlazorApp.Shared.Services.LoginModes.Resolve("signup", none));
		Check.Equal("F4: options unknown -> password form with the signup-unavailable note", ((string?)null, (string?)SPIC.MauiBlazorApp.Shared.Services.LoginModes.SignUpUnavailableNote),
			SPIC.MauiBlazorApp.Shared.Services.LoginModes.Resolve("signup", null));

		// F3: public sign-up stays shut in Production until the web host can pass the browser IP (per-IP cap).
		Check.That("F3: production without the trusted key: sign-up closed", !FarmerSignupRules.SignupAvailable(isProduction: true, trustedKeyConfigured: false));
		Check.That("F3: production with the key: open", FarmerSignupRules.SignupAvailable(isProduction: true, trustedKeyConfigured: true));
		Check.That("F3: development: open", FarmerSignupRules.SignupAvailable(isProduction: false, trustedKeyConfigured: false));
		var controller = Source("SpicAPI", "Controllers", "FarmerAuthController.cs");
		Check.That("F3: signup answers 503 while closed and options says so",
			controller.Contains("FarmerSignupRules.SignupAvailable(") && controller.Contains("SignupAvailable = "));

		// F2 (2026-12-09): an OTP never opens a password sign-up whose number was not proved; nothing is changed.
		Check.That("F2: OTP refused for an unverified password sign-up", FarmerSignupRules.OtpBlockedByPasswordAccount(FarmerSignupRules.CreatedBy, phoneConfirmed: false));
		Check.That("F2: a confirmed sign-up account is not refused", !FarmerSignupRules.OtpBlockedByPasswordAccount(FarmerSignupRules.CreatedBy, phoneConfirmed: true));
		Check.That("F2: the password-sign-up rule does not itself cover OTP / staff-made accounts", !FarmerSignupRules.OtpBlockedByPasswordAccount("FarmerOtp", false) && !FarmerSignupRules.OtpBlockedByPasswordAccount(null, false));
		Check.That("F2: the refusal message points to user name and password", FarmerSignupRules.PasswordAccountOtpMessage.Contains("user name and password"));

		// F6 (2026-12-09): OTP opens an existing account only when its number is already verified.
		Check.Equal("F6: unverified password sign-up refused with the password message", FarmerSignupRules.PasswordAccountOtpMessage,
			FarmerSignupRules.OtpRefusalForExisting(FarmerSignupRules.CreatedBy, phoneConfirmed: false));
		Check.Equal("F6: unverified staff-made account refused", FarmerSignupRules.UnverifiedAccountOtpMessage,
			FarmerSignupRules.OtpRefusalForExisting("4f1c2a9e-staff-user-id", phoneConfirmed: false));
		Check.Equal("F6: unverified account with no creator (reassigned / legacy) refused", FarmerSignupRules.UnverifiedAccountOtpMessage,
			FarmerSignupRules.OtpRefusalForExisting(null, phoneConfirmed: false));
		Check.Equal("F6: an unconfirmed OTP account (never expected) is refused too", FarmerSignupRules.UnverifiedAccountOtpMessage,
			FarmerSignupRules.OtpRefusalForExisting("FarmerOtp", phoneConfirmed: false));
		Check.That("F6: verified accounts open (OTP-made, verified sign-up, verified staff-made)",
			FarmerSignupRules.OtpRefusalForExisting("FarmerOtp", true) is null && FarmerSignupRules.OtpRefusalForExisting(FarmerSignupRules.CreatedBy, true) is null
			&& FarmerSignupRules.OtpRefusalForExisting("staff", true) is null);
		Check.That("F6: verify refuses with 409 before any account change and creates no second account",
			controller.Contains("FarmerSignupRules.OtpRefusalForExisting(existing.CreatedBy, existing.PhoneNumberConfirmed)")
			&& controller.Contains("return (null, false, refusal);") && controller.Contains("return Conflict(Error(refusal));"));
		Check.That("F6: the OTP path never confirms an existing account's number",
			!controller.Contains("existing.PhoneNumberConfirmed = true"));
		Check.That("F2: the OTP path no longer resets passwords or revokes sessions",
			!controller.Contains("RemovePasswordAsync(") && !controller.Contains("UpdateSecurityStampAsync(") && !controller.Contains("OtpResetsPassword"));
		var blockAt = controller.IndexOf("OtpRefusalForExisting(existing", StringComparison.Ordinal);
		Check.That("F6: the refusal is checked before the stored number is re-spelled",
			blockAt > 0 && blockAt < controller.IndexOf("IsOtherSpelling(existing.PhoneNumber", StringComparison.Ordinal));

		// F5: parallel guesses cannot get past the farmer lockout (atomic, in-memory, per user).
		var throttle = new SpicAPI.Services.FarmerLoginThrottle();
		var granted = Enumerable.Range(0, 50).AsParallel().Count(_ => throttle.TryBegin("u1", Now));
		Check.Equal("F5: 50 parallel attempts -> only 5 checked", 5, granted);
		Check.That("F5: another farmer is not affected", throttle.TryBegin("u2", Now));
		Check.That("F5: still refused inside the 15 minutes", !throttle.TryBegin("u1", Now.AddMinutes(14)));
		Check.That("F5: allowed again after 15 minutes", throttle.TryBegin("u1", Now.AddMinutes(16)));
		var ok = new SpicAPI.Services.FarmerLoginThrottle();
		for (var i = 0; i < 4; i++) ok.TryBegin("u3", Now);
		ok.Succeeded("u3");
		Check.That("F5: a successful sign-in clears the count", Enumerable.Range(0, 5).All(_ => ok.TryBegin("u3", Now)));
		var login = Source("SpicAPI", "Controllers", "AuthenticationController.cs");
		Check.That("F5: login throttles farmer attempts before checking the password",
			login.Contains("_farmerThrottle.TryBegin(user.Id, DateTime.UtcNow)") && login.Contains("_farmerThrottle.Succeeded(user.Id)"));
	}

	private static void ClientIpForSignup()
	{
		Check.Equal("signup ip: with the trusted key the client IP is capped", "203.0.113.7", FarmerSignupRules.LimiterIp("203.0.113.7", trustedKeyConfigured: true));
		Check.Equal("signup ip: without the trusted key every web farmer shares the web host's IP, so only the global cap applies",
			(string?)null, FarmerSignupRules.LimiterIp("10.0.0.5", trustedKeyConfigured: false));
		var handler = Source("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Web", "Services", "FarmerClientIp.cs");
		Check.That("signup ip: the web host forwards the browser IP on sign-up too", handler.Contains("\"/api/FarmerAuth/signup\""));
		var controller = Source("SpicAPI", "Controllers", "FarmerAuthController.cs");
		Check.That("signup ip: the sign-up limiter uses LimiterIp", controller.Contains("FarmerSignupRules.LimiterIp(ClientIp(), "));
	}

	private static void LoginPage()
	{
		string Shared(params string[] parts) => Source(new[] { "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared" }.Concat(parts).ToArray());

		var old = Shared("Pages", "FarmerPortal", "FarmerLogin.razor");
		Check.That("login page: /farmer/login still exists for old links", old.Contains("@page \"/farmer/login\""));
		Check.That("login page: /farmer/login only redirects to the login page in mobile mode",
			old.Contains("SessionPersistence.FarmerMobileLoginPath") && !old.Contains("<form"));
		Check.Equal("login page: the old farmer address opens the mobile view", "/login?mode=mobile",
			SPIC.MauiBlazorApp.Shared.Services.SessionPersistence.FarmerMobileLoginPath);
		Check.Equal("login page: a farmer signs out to the normal login form (owner, 2026-12-01)", "/login",
			SPIC.MauiBlazorApp.Shared.Services.SessionPersistence.FarmerLoginPath);

		var card = Shared("Pages", "LoginCard.razor");
		Check.That("login card: has the mobile-code and create-account modes",
			card.Contains("<FarmerMobileSignIn") && card.Contains("<FarmerSignUp"));
		Check.That("login card: staff form text unchanged", card.Contains("Login To Your Account") && card.Contains("Remain logged in this device"));

		var page = Shared("Pages", "Login.razor");
		Check.That("login page: farmer links switch the card, no page change",
			page.Contains("Sign in with mobile code") && page.Contains("Create account <i class=\"bi bi-arrow-right\"") && !page.Contains("href=\"/farmer/login\""));
		Check.That("login page: mobile code shown only when the server can send SMS", page.Contains("OptionsAsync("));
		Check.Equal("login page: mobile-code note when unavailable", "Mobile OTP sign-in is currently unavailable. Please try again later.",
			SPIC.MauiBlazorApp.Shared.Services.LoginModes.MobileUnavailableNote);
		Check.Equal("login page: sign-up note when unavailable", "Farmer account creation is currently unavailable. Please try again later.",
			SPIC.MauiBlazorApp.Shared.Services.LoginModes.SignUpUnavailableNote);

		var signUp = Shared("Components", "FarmerPortal", "FarmerSignUp.razor");
		Check.That("sign-up form: calls the sign-up API and goes to onboarding",
			signUp.Contains("Api.SignupAsync(") && signUp.Contains("\"/farmer/onboarding\""));
		Check.That("sign-up form: confirm password is checked", signUp.Contains("Passwords do not match."));
		Check.That("sign-up form: says the number is not verified yet",
			signUp.Contains("We will use this number to reach you. You can verify it by SMS later."));

		var staff = Shared("Pages", "FarmerPortal", "StaffFarmerRequests.razor");
		Check.That("call-backs: staff see 'Not verified' on a self-sign-up number", staff.Contains("FarmerPhoneVerified") && staff.Contains("Not verified"));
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
