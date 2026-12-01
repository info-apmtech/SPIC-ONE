# Farmer password sign-up and in-card mobile sign-in Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Farmers can create a username/password account on the login page and sign in with it, and the mobile + OTP sign-in runs inside the login card instead of on `/farmer/login`.

**Architecture:** Pure rules in `SPIC.Core/FarmerPortal/FarmerSignupRules.cs` (pinned by the regression harness); two new
anonymous endpoints on `FarmerAuthController`; an in-memory sign-up limiter; Farmer-only lockout on the existing login;
one shared "trusted SAS phone" rule used by the four SAS-matching queries. On the client, `LoginCard` gets three modes
(sign in / mobile code / create account) and `/farmer/login` becomes a redirect.

**Tech Stack:** .NET 10, ASP.NET Core Identity, EF Core (PostgreSQL), Blazor (MAUI + web host), SPIC.RegressionHarness.

**Spec:** `docs/superpowers/specs/2026-12-01-farmer-password-signup-design.md`

## Global Constraints

- No database migration. No change to staff login behaviour, look or flow.
- Username: 4–30 chars, `[A-Za-z0-9._]`, at least one letter, unique case-insensitive; `^f\d{10}$` reserved.
- Password: at least 8 characters (existing Identity rule); confirm must match (client).
- Mobile: `FarmerPhone.Normalise` + `FarmerPhone.IsValid`; staff/dealer number → 409 with the existing `StaffNumberMessage`.
- Taken number message: "This number already has a farmer account. Sign in with your username, or with the mobile code."
- New accounts: Role = Farmer, CreatedBy = "FarmerSignup", `PhoneNumberConfirmed = false`, legacy `Password` column empty.
- Sign-up limits: `FarmerPortal:SignupPerIpHourlyCap` default 5, `FarmerPortal:SignupGlobalHourlyCap` default 200; 429 with Retry-After.
- Farmer lockout: 5 wrong passwords → 15 minutes; message "Too many wrong attempts. Try again in 15 minutes." Staff keep `lockoutOnFailure: false`.
- `GET api/FarmerAuth/options` → `{ mobileCodeAvailable }` = false only when Production and the SMS sender does not deliver real SMS.
- Phone numbers are only logged masked (`FarmerPhone.Mask`). Never log passwords. Tests use local data only (spicone_dev), never live.
- Every new farmer-callable endpoint carries `[FarmerAccess]` and is added to the pinned allow-list in `FarmerPortalHardeningTests`.

## Review Focus

- Username that differs only in case from an existing staff user (e.g. `Admin`) → 409 "username taken", never a second account.
- Sign-up with a number that already belongs to an unverified password farmer → 409 taken-number (one farmer account per number).
- A locked-out farmer who then types the right password → still refused until the 15 minutes pass.
- `/farmer/login` opened on live (SMS off) → login page in sign-in mode with the farmer note, not a dead mobile form.
- Two sign-ups for the same username at the same moment → one succeeds, the other gets 409 (Identity unique index), never 500.

---

### Task 1: Sign-up rules in SPIC.Core

**Files:**
- Create: `SPIC.Core/FarmerPortal/FarmerSignupRules.cs`
- Create: `SPIC.RegressionHarness/FarmerPortalSignupTests.cs`
- Modify: `SPIC.RegressionHarness/Program.cs` (call `FarmerPortalSignupTests.Run()` after `FarmerPortalRecheckTests.Run()`)

**Interfaces:**
- Produces:
  - `public const string FarmerSignupRules.CreatedBy = "FarmerSignup";`
  - `public static string? FarmerSignupRules.UserNameError(string? userName)` → null when valid, else the message.
  - `public static string FarmerSignupRules.NormaliseUserName(string? userName)` → trimmed.
  - `public static string? FarmerSignupRules.PasswordError(string? password)` → null or "Password must be at least 8 characters."
  - `public static string FarmerSignupRules.TrustedSasPhone(string? phone, bool phoneConfirmed, string? createdBy)` → `""` when `createdBy == CreatedBy && !phoneConfirmed`, else `phone ?? ""`.
  - `public sealed record SignupLimits(int PerIpHourly, int GlobalHourly)` with `static SignupLimits From(string? perIp, string? global)` (defaults 5 / 200, non-positive or unparsable → default).
  - `public enum SignupOutcome { Allowed, IpHourLimit, GlobalHourLimit }`
  - `public static (SignupOutcome Outcome, int RetryAfterSeconds) FarmerSignupRules.DecideSignup(DateTime nowUtc, IReadOnlyList<DateTime> ipAttemptsUtc, IReadOnlyList<DateTime> globalAttemptsUtc, SignupLimits limits)` — counts only attempts within the last hour; RetryAfter = seconds until the oldest counted attempt leaves the window (min 1).
  - `public const int FarmerSignupRules.MaxFailedPasswords = 5;` `public static readonly TimeSpan FarmerSignupRules.LockoutDuration = TimeSpan.FromMinutes(15);`

- [ ] **Step 1: Write the failing tests** in `FarmerPortalSignupTests.Run()` (style of `FarmerPortalAuthTests`, `Check.That` / `Check.Equal`):
  - user names valid: `ravi.k`, `farmer_01`, `Ravi`; invalid: `abc` (too short), 31 chars, `ravi kumar` (space), `ravi@x`, `9876543210` (no letter), `____` (no letter), `f9876543210` and `F9876543210` (reserved), `""`, `null`.
  - `NormaliseUserName("  ravi ")` == `"ravi"`.
  - `PasswordError("1234567")` not null; `PasswordError("12345678")` null; `PasswordError(null)` not null.
  - `TrustedSasPhone("9876543210", false, "FarmerSignup")` == `""`; `(…, true, "FarmerSignup")` == phone; `(…, false, "FarmerOtp")` == phone; `(…, false, null)` == phone; `(null, true, null)` == `""`.
  - `SignupLimits.From(null, null)` == (5, 200); `From("0","-1")` == (5, 200); `From("3","50")` == (3, 50).
  - `DecideSignup`: 4 IP attempts in the hour → Allowed; 5 → IpHourLimit with RetryAfter = seconds until the oldest is 1 h old; attempts older than 1 h ignored; 200 global → GlobalHourLimit; IP limit wins when both hit.
  - `MaxFailedPasswords == 5`, `LockoutDuration == 15 min`.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet run --project SPIC.RegressionHarness`
Expected: build error, `FarmerSignupRules` not defined.

- [ ] **Step 3: Implement `FarmerSignupRules`** with the exact messages:
  - length: "User name must be 4 to 30 characters."
  - characters: "Use only letters, numbers, dot (.) and underscore (_)."
  - no letter: "User name must contain at least one letter."
  - reserved: "This user name is not available."
  - empty: "Please choose a user name."

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet run --project SPIC.RegressionHarness`
Expected: the new checks pass; total failures still the baseline 9.

- [ ] **Step 5: Commit** — `feat(farmer): sign-up rules (user name, limits, trusted SAS phone)`

---

### Task 2: Sign-up and options endpoints

**Files:**
- Modify: `SpicAPI/Controllers/FarmerAuthController.cs` (add `Signup`, `Options`)
- Create: `SpicAPI/Services/FarmerSignupLimiter.cs` (singleton, in-memory)
- Modify: `SpicAPI/Program.cs` (register `FarmerSignupLimiter` as singleton)
- Modify: `SPIC.Core/DTOs/FarmerPortalDtos.cs` (DTOs below)
- Modify: `SPIC.RegressionHarness/FarmerPortalHardeningTests.cs` (allow-list: add `"POST api/FarmerAuth/signup"`, `"GET api/FarmerAuth/options"`)
- Test: `SPIC.RegressionHarness/FarmerPortalSignupTests.cs`

**Interfaces:**
- Consumes: Task 1 (`FarmerSignupRules`, `SignupLimits`, `DecideSignup`).
- Produces:
  - `FarmerSignupDto { string? UserName; string? Password; string? Phone; }`
  - `FarmerAuthOptionsDto { bool MobileCodeAvailable; }`
  - `POST api/FarmerAuth/signup` → 200 `FarmerOtpVerifyResponse` (same shape as OTP verify, `ProfileComplete=false`, `IsNewUser=true`); 400 `FarmerAuthError { Message, Field }` where `Field` ∈ `userName|password|phone`; 409 `FarmerAuthError` (staff number, taken number with `Field="phone"`, taken user name with `Field="userName"` and message "This user name is taken. Please choose another."); 429 with Retry-After and message "Too many accounts were created from this network. Please try again later." (IP) / "Many farmers are signing up right now. Please try again in a little while." (global).
  - `GET api/FarmerAuth/options` → `FarmerAuthOptionsDto`.
  - `FarmerSignupLimiter.TryAcquire(string? ip, DateTime nowUtc, SignupLimits limits)` → `(SignupOutcome, int RetryAfterSeconds)`; records the attempt only when allowed; thread-safe (lock); prunes entries older than 1 h. A null IP counts only against the global cap.

- [ ] **Step 1: Write failing tests** in `FarmerPortalSignupTests`:
  - `FarmerSignupLimiter`: 5 allowed from one IP, 6th → IpHourLimit; another IP still allowed; after advancing `now` by 61 min allowed again; null IP only global.
  - `FarmerAuthError` has a `Field` property (reflection check) and the allow-list pins pass (existing `AllowList()` walks controllers, so it fails until the list is updated).
- [ ] **Step 2: Run to verify they fail** — `dotnet run --project SPIC.RegressionHarness`, expected: build error / allow-list mismatch.
- [ ] **Step 3: Implement the limiter, DTOs (add `string? Field` to `FarmerAuthError`) and the two actions.** Order inside `Signup`: validate user name / password / phone (400) → limiter (429) → `BelongsToNonFarmerAsync(phone)` (409) → any Farmer user with that phone in `FarmerPhone.StoredVariants(phone)` (409 taken number) → `_userManager.FindByNameAsync` (409 taken name) → `CreateAsync(user, password)`; on `DuplicateUserName` error → 409 taken name; other errors → 500 "We could not create your account. Please try again." → `_tokens.IssueLoginAsync(user)` → `FarmerOtpVerifyResponse.From(login, false, true)`. Store `PhoneNumber = phone` (10 digits), `PhoneNumberConfirmed = false`, `UserName = NormaliseUserName`. No `LinkSasFarmerAsync`. Log "Farmer {Phone} signed up with a password" with the masked phone. Client IP exactly as `RequestOtp` does (`FarmerOtpRules.ClientIp(...)`) — extract that into a private `ClientIp()` helper used by both.
- [ ] **Step 4: Run tests** — harness passes (baseline 9 failures). Then local API smoke (local DB only): `POST /api/FarmerAuth/signup` valid → 200 with token; same user name → 409; `GET /api/FarmerAuth/options` in Development → `mobileCodeAvailable: true`.
- [ ] **Step 5: Commit** — `feat(farmer): password sign-up and sign-in options endpoints`

---

### Task 3: Farmer lockout, trusted SAS phone, unverified flag for staff

**Files:**
- Modify: `SpicAPI/Controllers/AuthenticationController.cs:46-64` (`Login`)
- Modify: `SpicAPI/Controllers/FarmerFertilizerController.cs:386-403`, `SpicAPI/Controllers/LabReportsController.cs:~450-466`, `SpicAPI/Controllers/SasController.cs:~1665-1682`, `SpicAPI/Services/FarmerAssistantContextLoader.cs:66-81`
- Modify: `SPIC.Core/DTOs/FarmerConnectDtos.cs` (`StaffFarmerRequestDto.FarmerPhoneVerified`), `SpicAPI/Controllers/FarmerRequestsController.cs:~120-155`
- Modify: `SpicAPI/Program.cs` Identity options: `options.Lockout.MaxFailedAccessAttempts = FarmerSignupRules.MaxFailedPasswords; options.Lockout.DefaultLockoutTimeSpan = FarmerSignupRules.LockoutDuration;`
- Test: `SPIC.RegressionHarness/FarmerPortalSignupTests.cs`

**Interfaces:**
- Consumes: `FarmerSignupRules.TrustedSasPhone`, `MaxFailedPasswords`, `LockoutDuration`.
- Produces: `StaffFarmerRequestDto.FarmerPhoneVerified` (`bool`, true when the farmer's user account has `PhoneNumberConfirmed` or was not created by `FarmerSignup`).

- [ ] **Step 1: Write failing tests**:
  - Login lockout with EF InMemory + a real `UserManager`/`SignInManager` is heavy; instead extract `public static bool FarmerSignupRules.CountsFailedPasswords(AppRole role)` (true only for `AppRole.Farmer`) and test it for Farmer, Admin and one staff role. Add a source-pin check that `AuthenticationController.Login` calls `CheckPasswordSignInAsync(user, model.Password, FarmerSignupRules.CountsFailedPasswords(user.Role))` and maps `IsLockedOut` to the lockout message (read the .cs file text, like existing source pins in `FarmerPortalRecheckTests`).
  - Source pins: each of the four SAS matchers selects `CreatedBy` and `PhoneNumberConfirmed` and uses `FarmerSignupRules.TrustedSasPhone(`.
- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement.** Login: `if (result.IsLockedOut) return Unauthorized("Too many wrong attempts. Try again in 15 minutes.");` before the generic message. Matchers: `var phone = FarmerSignupRules.TrustedSasPhone(account?.PhoneNumber, account?.PhoneNumberConfirmed ?? false, account?.CreatedBy);`. Staff call-backs: join the farmer's user row to set `FarmerPhoneVerified`.
- [ ] **Step 4: Run tests** — harness baseline. Local smoke: sign-up user, 5 wrong passwords → 6th (even correct) returns the lockout text; a staff user with 6 wrong passwords then the right one still signs in.
- [ ] **Step 5: Commit** — `feat(farmer): lockout for farmer passwords, unverified numbers never match SAS records`

---

### Task 4: Login card modes, sign-up form, in-card mobile sign-in

**Files:**
- Create: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/FarmerPortal/FarmerMobileSignIn.razor` (+ `.razor.css`) — the phone → code steps moved out of `FarmerLogin.razor` (same `FarmerApi` calls, same messages, same `SessionPersistence.StartAsync` and navigation to onboarding / farmer home).
- Create: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/FarmerPortal/FarmerSignUp.razor` (+ `.razor.css`)
- Modify: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/LoginCard.razor`, `Pages/Login.razor`, `Pages/Login.razor.css`
- Modify: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/FarmerPortal/FarmerLogin.razor` → only redirects (remove the old page body and its css file content that is no longer used)
- Modify: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Services/FarmerApi.cs` (`SignupAsync`, `OptionsAsync`)
- Modify: `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/FarmerPortal/StaffFarmerRequests.razor` ("Not verified" chip next to the number when `!FarmerPhoneVerified`)
- Test: `SPIC.RegressionHarness/FarmerPortalSignupTests.cs` (route pins)

**Interfaces:**
- Consumes: Task 2 endpoints and DTOs; Task 3 `FarmerPhoneVerified`.
- Produces:
  - `FarmerApi.SignupAsync(string userName, string password, string phone, CancellationToken ct = default)` → `SignupResult(FarmerOtpVerifyResponse? Session, string? Message, string? Field)`.
  - `FarmerApi.OptionsAsync(CancellationToken ct = default)` → `bool` (mobile code available; false on any error).
  - `LoginCard` parameter `[Parameter] public string? Mode { get; set; }` with values `null` (sign in), `"mobile"`, `"signup"`; `Login.razor` reads `?mode=` from the query string and passes it down; mode changes happen inside the card (no navigation).
  - `/farmer/login` → `Nav.NavigateTo("/login?mode=mobile", replace: true)`.

- [ ] **Step 1: Write failing route/source pins**: `/farmer/login` page only redirects to `/login?mode=mobile`; `LoginCard.razor` contains the mode switch and the link texts "Sign in with mobile code" and "New farmer? Create account"; `SessionPersistence.FarmerLoginPath` == `"/login?mode=mobile"` (update the existing pins in `FarmerPortalRouteTests`/`FarmerPortalRecheckTests` that assert `"/farmer/login"`, on purpose).
- [ ] **Step 2: Run to verify they fail.**
- [ ] **Step 3: Implement.**
  - Card modes: sign in = today's form unchanged. Mobile = `FarmerMobileSignIn` inside the white card with title "Sign in with your mobile" and a "Back to sign in" link. Sign-up = `FarmerSignUp`: fields User name, Password (show/hide), Confirm password, Mobile number (+91 prefix), "Keep me signed in" (checked), privacy notice line (link `/farmer/privacy`), button "Create account"; field errors under each field from `Field`; on success `SessionPersistence.StartAsync(...)` then navigate to `/farmer/onboarding`. Helper text under mobile: "We will use this number to reach you. You can verify it by SMS later."
  - The green bar under the card becomes two compact links: "Sign in with mobile code" (shown only when `OptionsAsync()` is true) and "New farmer? Create account". Web top-bar "Farmer sign in" button switches to mobile mode when available, else sign-up mode.
  - `?mode=mobile` when mobile code is not available → sign-in mode plus the one-line note "Farmers: sign in with your username and password."
  - Keep the desktop no-scroll fit from commit 4b74e721: at 1280×720, 1366×768, 1440×900, 1920×1080 the card in every mode must fit or scroll inside `.login-wrapper` (never clipped); the phone layout must still work.
- [ ] **Step 4: Verify.** Harness baseline. Local web host against the local API (local DB): screenshots of the three modes at 1366×768 and 375×812; full flow sign-up → onboarding → sign out → password sign-in → farmer home; mobile mode in Development with the dev code; `/farmer/login` redirect; staff `admin` login still lands on the dashboard; call-backs page shows "Not verified".
- [ ] **Step 5: Update `docs/farmer-portal.md`** (API table: signup/options; sign-in section: two ways in; config keys `FarmerPortal:SignupPerIpHourlyCap`, `FarmerPortal:SignupGlobalHourlyCap`).
- [ ] **Step 6: Commit** — `feat(farmer): sign-up and mobile sign-in inside the login card`
