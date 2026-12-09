# Farmer Portal

Farmers sign in to SPIC ONE with their mobile number and get one farmer home with advice, dealers,
their SPIC team and tools. Design: `docs/superpowers/specs/2026-11-27-farmer-portal-design.md`;
plan: `docs/superpowers/plans/2026-11-27-farmer-portal.md`. Each task appends its own section.

## 1. Phone OTP sign-in and farmer profile (Task 1, 2026-11-27)

### What it does

- **Sign in** on the normal login page (since 2026-12-01 the mobile-code steps run inside the login card;
  `/farmer/login` only redirects to `/login?mode=mobile` - see section "Password sign-up and in-card
  sign-in" below). Step 1 mobile
  number (`+91` shown), step 2 the 6-digit SMS code with a 30 s resend countdown. Errors are shown
  inline in plain words. The session is stored exactly like the normal login
  (`Services/SessionPersistence.cs`, now also used by `LoginCard.razor` and `Login.razor`).
- **First code = new account.** The first verified code creates an Identity user: `Role = Farmer`,
  `UserName = "f" + mobile`, `PhoneNumber` confirmed, `IsActive = true`, a random 32-byte password
  nobody knows (OTP-only account). An existing Farmer account with the same mobile (for example
  one an admin made for SAS) is reused instead. An unlinked `SasFarmers` row with the same mobile
  is linked to the account (`UserId`), so soil samples / reports appear.
- **Staff / dealer numbers are refused** (409, "This number is registered to a SPIC staff or dealer
  account. Please use the normal login."). Matching checks `PhoneNumber` in the spellings `98..`,
  `098..`, `9198..`, `+9198..`, `+91 98..`, `+91-98..` and a `UserName` equal to the number.
  Each such answer counts against the caller's per-IP limit (a dead "probe" row), so it cannot be
  used freely to find staff and dealer numbers; verify gives the 409 only for a number with a live code.
- **Onboarding** `/farmer/onboarding` (first time) and **My profile** `/farmer/profile`: one form
  (`Components/FarmerPortal/FarmerProfileForm.razor`). Required: name, state, district, village,
  pincode. Optional: email, taluk, GPS ("Use my location"), crops (chips + "Another crop"), land in
  acres, water source, language for AI answers. Typing a pincode fills state / district / taluk
  when they are still empty (existing `api/PincodeLookup`).
- **Farmer home** `/farmer`: placeholder for Task 2 ("Welcome, name", village / district, Edit my
  profile, soil test links when linked, "coming soon" card). An incomplete profile is sent to
  onboarding. After ANY login a Farmer lands on `/farmer` (`LoginState.LandingPage`).
- **Access**: `RouteAccess` gates `/farmer/*` by role: Farmer, Admin, SuperAdmin (support view;
  they have no farmer profile). `/farmer/login` is open. Staff are redirected to their own home. A
  farmer without a designation never sees the staff Welcome / dashboard pages (redirect to
  `/farmer`); `/Sas/MySamples` and `/Sas/MyReports` are open to every Farmer (the API scopes them).
- **Shell**: Farmer tabs are Home, My Samples + My Reports (when the account is linked to a SAS
  farmer or the designation grants SampleCollection), Profile. Farmers get no staff entries in the
  tab bar, rail or More sheet. Desktop sidebar: Home, My Profile (+ the SAS entries).
- `FarmerSession` (scoped) loads `GET api/Farmer/profile` once per session and is the place later
  tasks read the farmer's state / district / crops / language from.

### Endpoints

| Method | Route | Who | Notes |
|---|---|---|---|
| POST | `api/FarmerAuth/otp/request` `{ phone }` | anonymous | 200 `{ success, expiresInSeconds: 300, resendInSeconds: 30, devCode? }`; 400 bad number; 409 staff number; 429 `{ message, retryAfterSeconds }`; 502 SMS failed; 503 Production with `Sms:Provider = Log` |
| POST | `api/FarmerAuth/otp/verify` `{ phone, code }` | anonymous | 200 = normal `LoginResponseModel` + `profileComplete`, `isNewUser`; 400 wrong / expired / too many tries; 403 inactive; 409 staff number |
| POST | `api/FarmerAuth/signup` `{ userName, password, phone }` | anonymous | 200 = same as `otp/verify` (`profileComplete: false`, `isNewUser: true`); 400 `{ message, field }` (`userName` / `password` / `phone`); 409 staff number / number already has a farmer account / user name taken; 429 `{ message, retryAfterSeconds }` |
| GET | `api/FarmerAuth/options` | anonymous | `{ mobileCodeAvailable, signupAvailable }`: mobile code false in Production while `Sms:Provider = Log`; sign-up false in Production while `FarmerPortal:TrustedClientKey` is empty (`signup` then answers 503) |
| GET | `api/Farmer/profile` | Farmer | 200 `FarmerProfileDto` (with `stateName`, `districtName`, `profileComplete`, `sasLinked`) or 404 `{ profileComplete: false, sasLinked, phone }` |
| PUT | `api/Farmer/profile` | Farmer | validates, saves, copies the Name (never the email) to the Identity user; 400 `{ message, errors: { field: text } }` |

Contracts: `SPIC.Core/DTOs/FarmerPortalDtos.cs`. `devCode` is returned ONLY in the Development
environment with the Log provider.

### OTP rules (`SPIC.Core/FarmerPortal/FarmerOtpRules.cs`, pinned by the harness)

Indian mobiles only (`^[6-9][0-9]{9}$`, ASCII digits only, after stripping spaces, `+91` / `0091` /
`91` (12 digits), leading `0`). 6-digit code from `RandomNumberGenerator`; stored as hex SHA-256 of
`code:phone:pepper`; constant-time compare; 5 minute expiry; single use; 5 wrong tries kill the
code ("Too many tries, request a new code"); 30 s resend cooldown; 5 codes per number per rolling
hour; `FarmerPortal:OtpPerIpHourlyCap` (default 20) codes and staff-number probes per client IP per
hour; `FarmerPortal:OtpGlobalHourlyCap` (default 500) codes per hour across ALL numbers (429 "Many
farmers are signing in right now", logged as a warning). Attempts and consumption are updated with
conditional `ExecuteUpdate`. The send limits are counted and the new row inserted inside one
transaction holding PostgreSQL advisory locks (`pg_advisory_xact_lock(hashtextextended(key, 0))` on
the number, then the IP, then a global key), so parallel requests and both API replicas wait for
each other and the caps hold exactly; the SMS goes out after the commit. Challenge rows older than
a day are deleted by the next request. Phones are logged only masked (`98xxxxxx21`).

**Client IP.** The web host is Blazor Server, so every web farmer reaches the API from the web
container. The web host therefore sends the browser's IP (taken from the hub connection: last
`X-Forwarded-For` entry, else the socket) in `X-Spic-Client-Ip` with `X-Spic-Client-Key` =
`FarmerPortal:TrustedClientKey`, on `otp/request` only (`SPIC.MauiBlazorApp.Web/Services/FarmerClientIp.cs`).
The API trusts that header only when its own `FarmerPortal:TrustedClientKey` is non-empty, the key
matches exactly (constant-time) and the value is a valid IP. Otherwise the IP is the LAST
`X-Forwarded-For` entry (the one the ingress appended), else the socket address. The MAUI app calls
the API directly, so its farmers are bucketed by their own (often carrier-shared) public IP.

### Config keys (placeholders in `SpicAPI/appsettings.json`, values from env / Key Vault)

| Key | Meaning |
|---|---|
| `Sms:Provider` | `Log` (default; code written to the API log) or `Msg91` |
| `Sms:Msg91:AuthKey` | MSG91 auth key (secret) |
| `Sms:Msg91:TemplateId` | DLT-approved flow template; its OTP variable must be named `otp` (`##otp##`) |
| `Sms:Msg91:SenderId` | optional DLT sender id |
| `FarmerPortal:OtpPepper` | mixed into every OTP hash; falls back to `Jwt:Key` when empty |
| `FarmerPortal:TrustedClientKey` | shared secret, the SAME value on the API and the web host (both appsettings have an empty placeholder); empty = the web host's browser-IP header is never sent / trusted |
| `FarmerPortal:OtpPerIpHourlyCap` | codes + staff-number probes per client IP per hour; empty = 20 |
| `FarmerPortal:OtpGlobalHourlyCap` | codes per hour across all numbers (SMS pumping backstop); empty = 500 |
| `FarmerPortal:SignupPerIpHourlyCap` | password sign-ups per client IP per hour (in memory, per API replica); empty = 5. Applied only when `FarmerPortal:TrustedClientKey` is set |
| `FarmerPortal:SignupGlobalHourlyCap` | password sign-ups per hour in all (in memory, per API replica); empty = 200 |

MSG91 is called through the Flow API (`POST https://control.msg91.com/api/v5/flow`, JSON body, 10 s
timeout); the code never appears in a URL or a log line.

### Tables (migration `V34_FarmerPortalAuth`)

- `FarmerOtpChallenges` (Id bigint, Phone, CodeHash, CreatedAtUtc, ExpiresAtUtc, Attempts,
  ConsumedAtUtc, RequestIp); indexes (Phone, CreatedAtUtc), (RequestIp, CreatedAtUtc), CreatedAtUtc.
- `FarmerProfiles` (Id, UserId unique, Name, Email, Phone, StateId, DistrictId, Village, Taluk,
  PinCode, Latitude, Longitude, PrimaryCrops (comma separated), LandAcres numeric(10,2),
  IrrigationType (text: Rainfed / Canal / Borewell / Drip / Sprinkler / Mixed), PreferredLanguage
  (en / ta / te / hi / mr / kn / ml), CreatedAtUtc, UpdatedAtUtc); index on DistrictId.

### Other code moved

- `SpicAPI/Services/TokenIssuer.cs` (`ITokenIssuer`): JWT + refresh token creation moved out of
  `AuthenticationController`; the normal login and refresh responses are unchanged.

### Tests

- Harness: `FarmerPortalAuthTests` (phone, codes, hash / compare, attempts / expiry, send limits,
  configurable per-IP and global caps, client IP and the trusted web-host header, profile validation) and `FarmerPortalRouteTests` (routes, landing page, shell tabs,
  SAS-link flag lifetime).
- Smoke: `python tools/farmer-portal-check/smoke_task1.py` against the local API (Development,
  local `spicone_dev` only; refuses non-localhost URLs). With the API started with
  `FarmerPortal__TrustedClientKey=local-smoke-key FarmerPortal__OtpPerIpHourlyCap=5`, run it with
  `--client-key local-smoke-key --ip-cap 5` to also check parallel requests against the locks and
  the trusted-header acceptance / rejection; `--staff-phone` checks the 409 and that probes count.

### Left / for the owner

- Production needs `Sms__Provider=Msg91`, `Sms__Msg91__AuthKey`, `Sms__Msg91__TemplateId` (DLT
  template with variable `otp`) and ideally `FarmerPortal__OtpPepper` before farmers can sign in;
  until then the request answers 503 "SMS is not set up yet".
- **Before go-live:** set `FarmerPortal__TrustedClientKey` (a long random secret from Key Vault) to the
  SAME value on the API and the web host. Without it every web farmer shares the web host's IP, i.e.
  one per-IP bucket (`OtpPerIpHourlyCap`, default 20 per hour) for the whole web portal. Review
  `FarmerPortal__OtpPerIpHourlyCap` (carrier NAT puts many app users behind one IP) and
  `FarmerPortal__OtpGlobalHourlyCap` (default 500/hour) against the expected sign-up rate and the
  MSG91 budget, and confirm nothing (CDN / Front Door) sits in front of the API ingress, which would
  change which `X-Forwarded-For` entry is the client.
- Prod migration `V34_FarmerPortalAuth` (owner runs prod).
- Task 1b restyles these screens with the shared `Fp*` components (six-box OTP input, steps).

## Password sign-up and in-card sign-in (2026-12-01)

Design: `docs/superpowers/specs/2026-12-01-farmer-password-signup-design.md`; plan:
`docs/superpowers/plans/2026-12-01-farmer-password-signup.md`.

- **Two ways in, one page.** Farmers use the normal login page. The bar under the card offers
  "Sign in with mobile code" (shown only when `api/FarmerAuth/options` says SMS works) and "Create account";
  each swaps the card body (`LoginCard` `Mode`: null / `mobile` / `signup`; rules in `Services/LoginModes.cs`),
  "Back to sign in" returns. The staff form never waits for the options call; a farmer view waits up to 5 s. The
  web top-bar "Farmer sign in" opens the mobile code, or sign-up while SMS is off. `?mode=mobile|signup`
  opens a view directly ("/" and "/login" always show the normal form, also after a farmer sign-in); `?mode=mobile` without SMS shows the password form with "Farmers: sign in with your
  username and password." A farmer signs out (or an expired session / a signed-out farmer link goes) to the
  normal form, `SessionPersistence.FarmerLoginPath` = `/login`; `/farmer/login` only redirects to
  `/login?mode=mobile` (`FarmerMobileLoginPath`). In the farmer views the staff greeting is hidden.
- **Password sign-up** (`Components/FarmerPortal/FarmerSignUp.razor`): user name, password + confirm,
  mobile, "Keep me signed in". Rules in `SPIC.Core/FarmerPortal/FarmerSignupRules.cs` (pinned): user name
  4-30 of `[A-Za-z0-9._]` with at least one letter (never a mobile number), `f` + 10 digits reserved for OTP
  accounts, unique case-insensitive; password at least 8. The account is `Role = Farmer`,
  `CreatedBy = "FarmerSignup"`, `PhoneNumberConfirmed = false`, legacy `Password` column empty. The farmer
  is signed in and sent to onboarding; later they log in on the normal Username/Password form.
- **Unverified mobile.** A staff/dealer number is refused (409), so is a number that already has a farmer
  account. No `SasFarmers` row is linked, and every SAS match by phone (fertilizer, AI assistant, lab
  reports, SAS) uses `FarmerSignupRules.TrustedSasPhone`, which ignores an unconfirmed self-sign-up number.
  Staff call-backs show "Not verified" (`StaffFarmerRequestDto.FarmerPhoneVerified`). An OTP sign-in with
  the same number does not open that account (see "OTP never opens a password account" below).
- **Lockout.** `api/Authentication/login` counts wrong passwords for Farmer accounts only: 5 wrong -> locked
  15 minutes ("Too many wrong attempts. Try again in 15 minutes."). Staff never lock (unchanged). An in-memory
  `SpicAPI/Services/FarmerLoginThrottle.cs` lets at most 5 farmer password checks start per user per 15 minutes,
  so parallel guesses cannot race the lockout count. Trade-off: anyone can keep a known farmer user name locked
  by sending wrong passwords; the farmer can still use the mobile code once SMS works.
- **OTP never opens a password account (2026-12-09, replaces the earlier take-over rule).** When the number
  of an OTP sign-in is held unverified by a password sign-up, `otp/verify` answers 409 with
  `FarmerSignupRules.PasswordAccountOtpMessage` ("...sign in with your user name and password"): no session, the
  account is not changed (password, sessions, number, SAS links untouched) and no second account is created
  (`FarmerSignupRules.OtpBlockedByPasswordAccount`). Reason: the number was only typed at sign-up, so whoever
  gets its SMS (a mistyped number's owner, a SIM swap) must not see that farmer's data.
- **Ownership rule for every existing account (2026-12-09).** An OTP opens an existing farmer account only when
  its number is already verified (`PhoneNumberConfirmed`; only the OTP sign-up sets it, or a trusted admin
  process). An account staff created (admin create-user, user name `f` + 10 digits) or moved to the Farmer role
  without a verified number is refused the same way with `FarmerSignupRules.UnverifiedAccountOtpMessage` and left
  unchanged (`FarmerSignupRules.OtpRefusalForExisting`); OTP no longer confirms an existing account's number. A
  number with no farmer account still gets a new OTP account, and returning OTP users open the same account.
  Known limits: a password or staff-made farmer cannot switch to the mobile code (no "verify my number" step
  yet), and someone who registered another person's number blocks that person's OTP sign-in until support
  clears the number on the squatting account.
- **Sign-up needs the trusted key on live.** In Production `signup` is closed (503, and the login page hides
  "Create account") until `FarmerPortal:TrustedClientKey` is set on the API and the web host; without it all web
  farmers share the web host's IP and there is no per-IP cap.
- **Limits.** In-memory `SpicAPI/Services/FarmerSignupLimiter.cs`: 5 per client IP and 200 in all per hour
  (config keys above). The web host forwards the browser IP on `signup` like on `otp/request`; outside Production
  without `FarmerPortal:TrustedClientKey` only the global cap applies.
- `LoginCard` clears a leftover `Authorization` header before `api/Authentication/login` (a stale farmer
  token would get 403 from the Farmer deny-by-default filter).
- Not done: setting a password for existing OTP farmers, farmer password reset, verifying the number from
  the profile page (after SMS works).

## Design system (Task 1b, 2026-11-28)

Every farmer screen composes these pieces instead of ad-hoc markup. Spec:
`docs/superpowers/specs/2026-11-27-farmer-portal-visual-design.md`. Live gallery of every component
and state: **`/dev/farmer-portal`** (Admin / SuperAdmin only; sample data).

### Rules

- Page root: `<div class="fp fp-page my-page">`. `.fp` carries the tokens; `.fp-page` is the centred
  column (max 1120 px, 20 px gaps). Narrow it in your page's `.razor.css` (`.my-page { max-width: 760px; }`).
- Global styles live in `SPIC.MauiBlazorApp.Shared/wwwroot/css/farmer-portal.css` (loaded after
  `tokens.css` in both hosts). **Every selector starts with `.fp`**, so staff pages never change.
  Page-specific layout goes in the page's own `.razor.css` (use `::deep` for classes you pass into
  `Fp*` components through `CssClass`).
- Start every page with `FpHero` (it is the h1 and sets the tab title). Do not use `PageHeader` on farmer pages.
- Every screen designs its loading (`FpSkeleton`), empty (`FpEmpty`) and error (`FpError`) states.
- Estimates and AI answers end with `FpDisclaimer`.
- Plain words; never a danger button for farmers.
- 44 px tap targets on phone: every Fp control already has one (`fp-btn--sm` grows to 44 px on phone,
  `fp-link-btn` keeps its text size but has an invisible 44 px hit area, the slider input is 44 px
  tall). Keep it that way for anything new you add.
- `Layout.css` forces every placeholder to the text colour with `!important`; inside `.fp` placeholders
  are a lighter grey (`#6b7a72`, 4.6:1) so an example like "98765 43210" does not look typed.

### Tokens (CSS custom properties on `.fp`)

`--fp-green-900/800/700/600/500/100/50`, `--fp-gold-700/500/50`, `--fp-soil-600/50`, `--fp-sky-600/50`,
`--fp-violet-600/50`, `--fp-teal-600/50`, `--fp-rose-600/50`, `--fp-ink-900/600/400`, `--fp-line`,
`--fp-line-strong`, `--fp-bg`, `--fp-surface`, `--fp-low/-50` (red), `--fp-medium/-50` (green),
`--fp-high/-50` (violet), `--fp-warn`, `--fp-radius` (16), `--fp-radius-input` (12), `--fp-radius-pill`,
`--fp-shadow`, `--fp-shadow-lift`, `--fp-focus`, `--fp-hero-gradient`, `--fp-hero-pattern`.
Hues for icons, tiles and chips: components take the `FpHue` enum (Green, Gold, Soil, Sky, Violet,
Teal, Rose, Neutral); in plain markup add `fp-hue-{green|gold|...}` (`FpUi.HueCss(hue)`), which sets
`--fp-hue` and `--fp-hue-bg`.

### CSS classes

| Class | Use |
|---|---|
| `fp-btn` + `fp-btn--primary` / `--secondary` / `--ghost` / `--gold` / `--light` (on green) | buttons; `--block` full width, `--sm` small. Primary is 52 px tall and full width on phone |
| `fp-actionbar` | the row holding a form's main buttons; sticky above the tab bar on phone |
| `fp-action-pills` > `fp-action-pill` (`--whatsapp`) | icon + label actions on list cards (Call, WhatsApp, Directions, Request call back) |
| `fp-field`, `fp-label`, `fp-input` (input / select), `fp-input--short`, `is-invalid`, `fp-req`, `fp-optional`, `fp-hint`, `fp-hint--ok` | form fields; errors through `<FpFieldError Text="..." />` |
| `fp-input-group` > `fp-input-addon` + `fp-input` | fixed prefix ("+91") |
| `fp-check` | checkbox row |
| `fp-alert` + `--error` / `--info` / `--success` / `--dev` | inline message strips |
| `fp-form-row`, `fp-grid-2` | two columns (one on phone) |
| `fp-section`, `fp-section-head`, `fp-section-title`, `fp-section-sub`, `fp-section-link` | a titled block of a page |
| `fp-tile-grid` | 2 / 3 / 4 column grid (phone / tablet / desktop) for `FpTile` |
| `fp-chips`, `fp-row`, `fp-stack` | wrapping rows and stacks |
| `fp-h1`, `fp-h2`, `fp-text`, `fp-caption`, `fp-muted`, `fp-num` (tabular digits), `fp-sr-only` | type |
| `fp-icon-circle` (`--sm`), `fp-avatar`, `fp-spinner`, `fp-link-btn` | small pieces |
| `fp-fade-up`, `fp-fade-up-2`, `fp-fade-up-3` | 8 px fade-up on first render (staggered); off with reduced motion |

### Components (`Components/FarmerPortal/`, prefix `Fp`)

| Component | Key parameters | Usage |
|---|---|---|
| `FpHero` | `Title`, `Subtitle`, `Eyebrow`, `BackHref`, `BackLabel`, `DocumentTitle`, `Compact`, `Aside`, `ChildContent` (chips / steps / weather strip) | `<FpHero Title="Dealers near you" BackHref="/farmer" Compact="true"><FpChip Icon="bi-geo-alt-fill" Text="@place" /></FpHero>` |
| `FpCard` | `Title`, `Subtitle`, `Icon`, `Hue` (`FpHue`), `Variant` (`FpCardVariant.Default/Highlight/Tinted/Flush`), `HeaderActions`, `ChildContent`, `Footer`, `Animate`; method `FocusTitleAsync()` | `<FpCard Title="Soil test values" Icon="bi-sliders" Hue="FpHue.Soil">...</FpCard>` |
| `FpTile` | `Title`, `Description`, `Icon`, `Hue`, `Href` or `OnClick`, `Badge`, `Soon` (gallery only: the home never shows unbuilt features) | inside `<div class="fp-tile-grid">` |
| `FpChip` | `Text` / `ChildContent`, `Icon`, `Emoji`, `Hue`, `Small`; with `OnClick` it is a toggle (`Selected`, `aria-pressed`) | `<FpChip Text="Paddy" Emoji="@FpUi.CropEmoji("Paddy")" Selected="@on" OnClick="Toggle" />` |
| `FpStatus` | `Level` (`FpLevel.Low/Medium/High/Unknown`), `Text`, `Large` | `<FpStatus Level="FpLevel.Low" />` |
| `FpZoneSlider` | `Id`, `Label`, `Unit`, `@bind-Value` (double?), `Min`, `Max`, `Step`, `LowBelow`, `HighAbove`, `Decimals`, `Hint`, `Disabled` | `<FpZoneSlider Id="n" Label="Nitrogen (N)" Unit="kg/ha" Max="700" LowBelow="280" HighAbove="560" @bind-Value="_n" />` |
| `FpBigNumber` | `Label`, `Value` (formatted string), `Unit`, `Caption`, `Level` / `LevelText`, `Low` / `Expected` / `High` / `RangeUnit` / `RangeFormat` (range bar), `Confidence` 0-100 / `ConfidenceLabel` (ring) | `<FpBigNumber Label="Expected harvest" Value="4.2" Unit="t / acre" Low="3.6" Expected="4.2" High="4.8" Confidence="72" />` |
| `FpSteps` | `Steps`, `Current` (0-based), `OnSelect` (back to a done step), `AriaLabel` | `<FpSteps Steps="@names" Current="@_step" OnSelect="GoTo" />` (white on green inside `FpHero`) |
| `FpEmpty` | `Art` (`FpArtKind.Sprout/Field/Offline/Search/Team`), `Title`, `Message`, `ChildContent` (buttons), `Card`, `Compact` | `<FpEmpty Art="FpArtKind.Search" Title="No dealers within 25 km" Message="...">buttons</FpEmpty>` |
| `FpError` | `Title`, `Message`, `OnRetry`, `RetryLabel`, `Art`, `Compact` | `<FpError Message="@_error" OnRetry="LoadAsync" />` |
| `FpArt` | `Kind` | inline SVG illustrations (no image files) |
| `FpSkeleton` | `Variant` (`FpSkeletonVariant.Home/Hero/Tiles/Cards/Form`), `Count`, `LoadingText` | `<FpSkeleton Variant="FpSkeletonVariant.Cards" Count="3" />` |
| `FpDisclaimer` | `Text` / `ChildContent`, `Icon` | `<FpDisclaimer Text="This is an estimate..." />` |
| `FpOtpInput` | `Id`, `@bind-Value`, `OnComplete`, `Length`, `Invalid`, `Disabled`, `ReadOnly` (use while checking, keeps the keyboard open), `AriaDescribedBy`; method `FocusAsync()` | six boxes drawn over one real input (`one-time-code`, numeric); pasting "482 913" or a whole SMS fills it (`FpOtpInput.razor.js`) |
| `FpFieldError` | `Text` | inline field error (renders nothing when empty) |

Pure helpers in `FpUi` (`FpUi.cs`, checked by `SPIC.RegressionHarness/FarmerPortalUiTests.cs`):
`Greeting(utcNow)` (IST: 05:00-11:59 morning, 12:00-16:59 afternoon, otherwise evening), `IstDateLine`,
`ToIst`, `ShortName`, `Initials`, `NormaliseOtp`, `ZoneLevel`, `Fraction`, `Pct`, `LevelLabel`,
`Countdown`, `CropEmoji`.

### Home tiles (`Services/FarmerFeatureTiles.cs`)

The home grid is `FarmerFeatureTiles.For(login)` in registry order. **The home shows only features that
exist**: no "coming soon" tiles or blocks. Today the registry holds Dealers near me and My SPIC team
(Task 2), My soil reports and My soil samples (only for farmers with soil tests) and My profile. **A task adds its own entry in the same change that
ships its page**, never earlier:
`new FarmerFeatureTile(id, title, description, "bi-icon", FpHue.X, "/farmer/route", visiblePredicate)`
(optional `Badge`, e.g. "New"). The harness checks ids are unique, every route opens for a farmer and
every route is a real `@page` in the app. Task 2 adds its own "Your SPIC team" block to the home; the
weather strip (Task 3) goes in the home `FpHero`'s ChildContent.

### Screenshots

`python tools/farmer-portal-check/shoot.py --out .superpowers/sdd/<plan>/shots/task-<N> --set farmer|onboarding|gallery|staff|all [--sizes phone,tablet,desktop]`
signs in to the LOCAL web host (refuses other hosts) as the local test farmer through the devCode and
saves 375x812 and 1280x800 (and, with `--sizes`, 768x1024 tablet) pictures (plus `-full` pictures of long pages) with the installed Edge.
Each sign-in uses one of the number's 5 codes per hour; the onboarding set creates two new local test
farmers per run; the gallery and staff sets sign in as the local `qa.admin` (password from
`tools/help-demo/shots.json`; that local user is normally inactive, activate it in `spicone_dev` first).
Add your own screens to the script or reuse its sign-in helper.

## 2. Farmer home, dealers near me and My SPIC team (Task 2, 2026-11-28)

### What it does

- **Home** `/farmer`: two new tiles first in the registry (**Dealers near me**, **My SPIC team**), then the
  soil and profile tiles. Below the tiles a **Your SPIC team** block shows up to three people (the first
  JMDO, MDO and RM when there are such; `FarmerConnectUi.Preview`) with Request call back: a swipeable row
  on phone, three columns on desktop. It loads after the page, so the home never waits for it.
- **Dealers near me** `/farmer/dealers`: starts from the farm location saved in the profile; "Use my
  location" asks the device (`window.getCurrentPosition`, js/location.js, as the profile form does); with
  no GPS it lists the farmer's district. Radius 10 / 25 / 50 / 100 km, a shop-name / village search, list or
  map (Leaflet + OpenStreetMap tiles as on ContactUs / Logistics; pins are divIcons, popups are built with
  `textContent`; `Pages/FarmerPortal/FarmerDealers.razor.js`). Cards: distance, Call (`tel:`), WhatsApp
  (`https://wa.me/91...`), Directions (Google Maps directions to the GPS point, else the dealer's own map
  link, else a Maps search for the firm + village). A plain-words note explains a fallback ("No SPIC dealer
  within 25 km of you, so we show the dealers in Thoothukudi."). The GPS point is rounded to 3 decimals
  (about 110 m) before it is sent (`FarmerGeo.Coarse`).
- **My SPIC team** `/farmer/team`: the JMDO / MDO / RM / RMD cards (role in plain words, headquarter or
  region, open requests), a note when the team came from a fallback, Request call back, and Call / WhatsApp
  only when phone numbers are switched on. A "My requests" link on top.
- **Request a call back** (`Components/FarmerPortal/FarmerCallBackSheet.razor`, shell BottomSheet): topic
  (Fertilizer, Crop problem, Soil test, Product, Dealer, Other), optional message (required for Other, max
  500), preferred time (Morning 9-12, Afternoon 12-4, Evening 4-7, Any time), and a line saying the farmer's
  name, mobile and village go to that officer only.
- **My requests** `/farmer/requests`: the farmer's requests, newest first, with status (Open / Contacted /
  Closed). The staff note is not shown to the farmer.
- **Farmer Call-backs** `/farmer-requests` (staff, title "Farmer Call-back Requests"): JMDO / MDO / RM / RMD
  see the requests addressed to them (farmer name, full phone with `tel:`, village, district, topic, message,
  preferred time) with Open / Contacted / Closed / All tabs and counts, and mark them Contacted / Closed (or reopen)
  with a note in a sheet. Admin / SuperAdmin see every request, read-only, with the addressee; for them the
  farmer's phone is masked (`98xxxxxx21`, no call link) unless they are the addressed officer
  (`FarmerContactRequestRules.PhoneForStaffView`, `farmerPhoneMasked` in the DTO). Menu entry
  "Farmer Call-backs" in the desktop sidebar, the mobile sidebar and the More sheet (More only: it never
  takes a phone tab or rail slot), all through `ShellNavigation.ShowFarmerRequests`.
- **Farmer shell**: Dealers near me, My SPIC team and My call-back requests are in the farmer More sheet
  (`ShellNavigation` FarmerDealers / FarmerTeam / FarmerMyRequests, Farmer only) and the desktop sidebar
  (NavMenu), next to Task 3's entries; the phone tab bar is unchanged.
- **Access**: `/farmer/dealers|team|requests` sit under the role-gated `/farmer` prefix. `/farmer-requests`
  is role-gated in `RouteAccess` (no PagePermission): JMDO / MDO / RM / RMD with a designation, Admin and
  SuperAdmin through their bypass; everyone else goes to their landing page; staff with no designation still
  see only /Welcome.

### Endpoints

| Method | Route | Who | Notes |
|---|---|---|---|
| GET | `api/Farmer/dealers?lat&lng&radiusKm&districtId&q&page&pageSize` | Farmer | `FarmerDealerListDto`: `scope` Nearby (0) / District (1) / State (2) / None (3), `radiusKm` (default 25, 1..100), `usedLocation`, `districtName`, `stateName`, paging (default 20, max 50), `items` (`FarmerDealerDto`). `districtId` defaults to the profile district (unknown id = 400); 404 without a profile |
| GET | `api/Farmer/contacts` | Farmer | `FarmerTeamDto`: `basis` District / NearestDealer / State / None, `nearestDealerKm`, `phonesShown`, `members` (`contactId`, name, role, roleLabel, areaName, areaKind Headquarter / Region, phone / whatsApp only when switched on, openRequests) |
| POST | `api/Farmer/contacts/{contactId}/request` `{ topic, message, preferredTime }` | Farmer | 200 `FarmerContactRequestDto`; 400 `{ message, errors }`; 404 not on the farmer's team; 409 already 3 open requests to that person |
| GET | `api/Farmer/contacts/requests` | Farmer | the caller's own requests (newest 100), without the staff note |
| GET | `api/FarmerRequests?status&page&pageSize` | JMDO / MDO / RM / RMD (own), Admin / SuperAdmin (all, `adminView`) | `StaffFarmerRequestListDto` with per-status counts; Open first (oldest waiting first); other roles 403 |
| PUT | `api/FarmerRequests/{id}` `{ status, note }` | the addressed staff member only | 200 `StaffFarmerRequestDto`; 404 for anyone else (ids cannot be probed); Admin 403 |

Contracts: `SPIC.Core/DTOs/FarmerConnectDtos.cs`. Enums travel as numbers like the rest of the API.

### Rules (`SPIC.Core/FarmerPortal`, pinned by the harness)

- **Which dealers** (`FarmerDealerRules.ListableForFarmers`, EF-translatable): `Status == Active`; not
  `InactiveProposal` Terminated ("to be terminated") or NotTraceable; `IsDealer` and `DealerType` null or
  Dealer (no Department / Institution registrations); a firm name; and a Create New Dealer registration
  (`IsNewDealerRegistration`) only after its final AVP approval gave it a code (`AVPApproved == true` OR
  `FinalApprovalDate` set, and a `DealerCode`; the credit-limit maintenance cycle resets `AVPApproved` to
  null on an approved dealer, `FinalApprovalDate` is never cleared), because its `Status` is the enum default Active while it is still in the approval flow
  (the controller sets Active at the final AVP approval). Existing / bulk-loaded dealers are trading dealers,
  so their Status alone decides (their RM / SM / AVP flags describe a later credit-limit review).
- **Public fields only**: the dealer query projects firm name, shop / street, sub-village, village, taluk,
  district, pincode, official contact number, WhatsApp number, map URL and GPS. PAN, bank, GST, Aadhaar,
  owner and credit data never leave the database. Numbers are normalised (`FarmerContactLinks`: a mobile as
  10 digits, a landline with its STD code; junk gives no button); a map URL must be absolute http(s).
- **Fallback chain**: GPS and a dealer within the radius (bounding box in SQL, exact haversine in memory) ->
  Nearby, nearest first; else the district (address `DistrictId`), nearest first with GPS (dealers without
  GPS last) or by name; else the state (`DealerStateId`, else the business `StateId`); else None.
  `FarmerDealerRules.Select` is the in-memory form of the same chain.
- **Team** (`FarmerTeamRules.Resolve`): listable dealers in the farmer's district -> their `HQ` and
  `Region` ids (a dealer without a Region takes its Headquarter's region) -> active `Employeelogins` (login
  and user account both active, and the login role equal to the account role `AppUsers.Role`, which the
  token and the staff page use: `FarmerTeamRules.IsTeamLogin`) with role JMDO / MDO whose `HeadquartersId` or `HeadquartersIds` match, and
  RM / RMD whose `RegionId` or `RegionIds` match. No dealer in the district: the nearest listable dealer with
  GPS within 100 km of the farmer's saved location. Nobody found: the RM / RMD logins of the farmer's
  state. Ordered JMDO, MDO, RM, RMD, then by how many of the area's dealers their HQ / region serves, then
  name; one card per person; at most 8. MO is not on the list (the brief names JMDO / MDO / RM / RMD).
  Names come from `EmployeeInformation.Name`, else the account name. Phones, when shown, are the
  **official** number only (never the personal one).
- **Requests** (`FarmerContactRequestRules`): the topic must be one of the six, message max 500 (required
  for Other), preferred time one of the four keys, at most 3 **Open** requests from one farmer to one
  officer (counted and inserted under a PostgreSQL advisory lock on farmer + officer), the officer must be on
  the farmer's resolved team at that moment, staff note max 500.

### Config keys

| Key | Meaning |
|---|---|
| `FarmerPortal:ShowStaffPhoneNumbers` | `true` shows the officers' official numbers (Call / WhatsApp) on My SPIC team; default `false` (placeholder in `SpicAPI/appsettings.json`) |

### Table (migration `V35_FarmerPortalConnect`)

- `FarmerContactRequests` (Id, FarmerUserId, StaffUserId, StaffRole (text, the role when asked), Topic
  (text), Message varchar(500), PreferredTime varchar(40)?, Status (text: Open / Contacted / Closed),
  StaffNote varchar(500)?, CreatedAtUtc, UpdatedAtUtc); indexes (FarmerUserId, CreatedAtUtc) and
  (StaffUserId, Status, CreatedAtUtc). No foreign keys, like the Task 1 tables.

### Tests and tools

- Harness: `FarmerPortalConnectTests` (haversine, bounding box, listable dealer rule, radius / paging,
  fallback chain, links, card address, team resolution with fallbacks / multi-assignment / cap, request and
  update validation, routes and menu for every role, IST times, scope / basis notes, home preview) and the
  updated tile expectations in `FarmerPortalUiTests`.
- Local data: `tools/farmer-portal-check/seed_task2_local.sql` (refuses any database but `spicone_dev`)
  adds nine "Demo ..." dealers around Kovilpatti / Thoothukudi / Tirunelveli (three that must never be
  listed), "Demo ..." employee records for the QA staff logins, a JMDO login for `qa.jmdo`, and activates
  the QA users it needs; `cleanup_task2_local.sql` undoes it.
- Smoke: `python tools/farmer-portal-check/smoke_task2.py` (local API only: scopes, exclusions, no private
  fields, the cap, staff scoping, Admin read-only, 401 / 403s).
- Screenshots: `python tools/farmer-portal-check/shoot_task2.py --out .superpowers/sdd/<plan>/shots/task-2`
  (fakes the device location at Kovilpatti; sends one "[demo]" request).

### Left / for the owner

- Decide `FarmerPortal__ShowStaffPhoneNumbers` (off by default; the design call says owner to confirm).
- Prod migration `V35_FarmerPortalConnect` (owner runs prod).
- Data quality decides how useful this is: dealers need `DistrictId`, GPS and the official / WhatsApp
  numbers filled; staff logins need the right HQ / Region (and an `EmployeeInformation` name / official
  number). Bulk-loaded dealers have no address or GPS, so they show only in district / state lists.
- No notification to the officer when a request arrives (they see it on Farmer Call-backs); a push / SMS
  could follow.

## 3. Trends in my area, the home weather strip and Community near me (Task 3, 2026-11-28)

### What it does

- **Home weather strip** (`/farmer`, inside the `FpHero`): the 7-day forecast as day pills (Today, Tmrw, Mon
  ...: icon, max / min, rain), the most important farm advisory under it and a "Farm advice" link to
  `/farmer/trends`. It loads after the page (like the SPIC team block). No GPS on the profile: "Add your
  location to see weather" with a **Use my location** button that opens `/farmer/profile?focus=location`
  (the profile page scrolls to "Farm location"). Forecast unavailable: the strip is left out.
  Component: `Components/FarmerPortal/FarmerWeatherStrip.razor`.
- **Trends in my area** `/farmer/trends` (home tile, More sheet, desktop sidebar): the weather strip in the
  hero, **Farm advice for this week** (the advisories + disclaimer), then four cards from SPIC ONE data of
  the last 90 days in the farmer's district (the state when the district has too little):
  **What farmers near you grow** (crop share bars), **Soil problems near you** (share of soil samples the
  lab marked Low per nutrient), **Talked about near you** (top 5 discussions, linking to the discussion)
  and **SPIC dealers** (count, "Dealers near me"). Each card says when it fell back to the state and has a
  designed empty state; a footer states the privacy rule.
- **Community near me** `/farmer/community` (home tile, More sheet, desktop sidebar): Knowledge Community
  discussions whose authors are near the farmer, newest activity first, "Show more" paging, "Ask a
  question" (`/Community/new`) and "All discussions" (`/Community/discussions`). Cards
  (`FarmerDiscussionCard`) open the existing discussion page. Farmers also get a **Near Me** tab on
  `/Community/discussions` (`?tab=near`).
- **Farmers can open the Knowledge Community**: `RouteAccess` now allows every `/Community/*` route for the
  Farmer role (it is open to every signed-in user anyway, `OpenAccessPages`); before, a farmer without a
  designation was sent home.
- **Farmer authors**: a discussion or reply by an OTP farmer carries the farmer profile's name and
  "Village, District" (`CommunityController.ResolveAuthorAsync`); staff keep "HQ, State".

### What "near" means (no migration)

Discussions have no location column and none was added. A discussion is near when its **author** is
(`SpicAPI/Services/CommunityNearResolver.NearPosts`, scope choice in `SPIC.Core/FarmerPortal/CommunityNearRules.cs`):

- a farmer whose farmer profile (else linked `SasFarmers` record) is in the district;
- an active SPIC staff login (`Employeelogins`) whose headquarter (`HeadquartersId` or `HeadquartersIds`) is
  one of the headquarters of the listable SPIC dealers registered in the district (the "My SPIC team"
  mapping); a login without any headquarter matches by region;
- state level: also every farmer and staff login of the state.

**Scope:** the district when it has at least 3 near discussions (`CommunityNearRules.MinDistrictPosts`),
else the state (which includes the district's), else nothing; `scope` / `areaName` in the answer say which
applied, and the page shows a note when it is the state. "Talked about near you" uses the same rule on the
discussions active in the 90-day window.

The caller's area is the farmer profile (district + state); for staff it is the `spic:state_id` claim (state
only). The author test is a SQL sub-query (`AuthorUserId IN (profiles ...) OR IN (SAS farmers ...) OR IN
(staff logins ...)`, array overlap `&&` for multi-HQ / multi-region logins), so counting, ordering and paging
run in the database: per request one small dealer-HQ lookup, at most two COUNTs and the page query; nothing
is loaded into memory per author (fix round 1). Old discussions count too (matched by their author's current
place). Dealer accounts are not linked to a dealer registration, so dealers' posts never count as near.

### Endpoints

| Method | Route | Who | Notes |
|---|---|---|---|
| GET | `api/Farmer/trends` | Farmer | `FarmerTrendsDto`: `districtName`, `stateName`, `windowDays` (90), `areaComputedAtUtc`, `weather`, `crops`, `soil`, `talked`, `dealers`; each card has `scope` District (0) / State (1) / None (2) and `areaName`. 404 without a profile; staff 403 |
| GET | `api/Farmer/weather` | Farmer | `FarmerWeatherDto`: `status` Ok (0) / NoLocation (1) / Unavailable (2), `days` (date, weatherCode, max / min deg C, rain mm, rain chance %, wind km/h), `advisories` (code, level Info 0 / Caution 1 / Good 2, icon, title, text), `fetchedAtUtc` |
| GET | `api/Community/near?page&pageSize` | any signed-in user | `CommunityNearPageDto`: `scope`, `areaName`, `items` (`DiscussionSummaryDto`), paging (default 10, max 50) |
| GET | `api/Community/discussions?tab=near&...` | any signed-in user | the existing list with the same "near" rule |

Contracts: `SPIC.Core/DTOs/FarmerTrendsDtos.cs`. Client: `Services/FarmerAreaApi.cs` (no toasts).

### Data sources and rules (`SPIC.Core/FarmerPortal/FarmerTrendRules.cs`, pinned by the harness)

| Card | Source | Rule |
|---|---|---|
| What farmers near you grow | `FarmerProfiles.PrimaryCrops` (all profiles of the area) + `SampleItems.Crop1/Crop2` of SAS samples collected in the last 90 days (not Draft) | one count per farmer (account user id, else SAS farmer id); district if it has >= 5 farmers with crops, else state, else hidden; a crop is listed only when >= 2 farmers grow it; top 6 |
| Soil problems near you | `LabReports` (Soil, generated in the last 90 days) -> `SampleBatches` -> `SampleItems` -> `SampleCollections` -> `SasFarmers` (district / state; deleted batches, samples, collections and farmers excluded) -> `SampleLabResults` for N, P, K, Zn, Organic Carbon, S, Fe, B, Mn, Cu with a value | the lab's own `Status` (`Deficient` = Low); one result per sample and nutrient; district if it has >= 5 samples, else state, else hidden; a nutrient tested on < 5 samples is hidden (counted in `hiddenForFewSamples`); nutrients with no Low sample are not listed; top 6 by Low share |
| Talked about near you | `CommunityPosts` active in the last 90 days by "near" authors + their `CommunityPostReplies` of the window | score = recent replies x 3 + likes + views / 10; discussions with no activity left out; scored, ordered and limited in SQL; top 5; the district when it has >= 3 such discussions, else the state |
| SPIC dealers | `DealerRegistrations` with `FarmerDealerRules.ListableForFarmers` | count in the district, else in the state (`DealerStateId ?? StateId`), else none |

Only these totals leave the API: never a farmer's name, phone, village, GPS or user id.

### Weather (`SpicAPI/Services/FarmerWeatherService.cs`, `SPIC.Core/FarmerPortal/FarmerWeatherRules.cs`)

- Open-Meteo `https://api.open-meteo.com/v1/forecast` (free, no key; overridable with
  `FarmerPortal:WeatherUrl`), daily `weather_code, temperature_2m_max/min, precipitation_sum,
  precipitation_probability_max, wind_speed_10m_max`, `timezone=Asia/Kolkata`, 7 days. The only thing sent
  is the profile GPS **rounded to 0.1 deg** (about 11 km). Named HttpClient `OpenMeteo`, **8 s timeout**.
  Coordinates are never logged.
- No GPS on the profile: no call, `NoLocation` (the codebase has no district coordinates, so no guessing).
- Caches (`IMemoryCache`, per API replica): a forecast **1 h per rounded point** (a failure 5 min); the trends
  area numbers **1 h per district + state**.
- Advisories (at most 3, in this order):

| Code | When | Advice |
|---|---|---|
| `heavy-rain` | rain over the next 3 days > 50 mm | avoid fertilizer top-dressing and spraying before the rain; keep drains open |
| `rain-soon` | not heavy, and today or tomorrow >= 10 mm or >= 70 % | spray only with ~6 dry hours ahead; top-dress after the rain |
| `heat` | max >= 38 deg C in the next 3 days | water early morning / evening; no afternoon spraying |
| `wind` | wind >= 30 km/h today or tomorrow | do not spray in strong wind |
| `dry-week` | 7-day rain < 5 mm and no day >= 40 % | plan irrigation; fertilizer on moist soil |
| `spray-window` | none of heavy / soon / wind, and today and tomorrow each < 1 mm, < 30 %, wind < 20 km/h | good days for spraying and top-dressing |

### Config keys

| Key | Meaning |
|---|---|
| `FarmerPortal:WeatherUrl` | optional forecast endpoint (default Open-Meteo); not in appsettings because the default is right |

### Shell

- Home tiles (registry order): Dealers near me, My SPIC team, **Trends in my area**, **Community near me**,
  (soil tiles), My profile.
- More sheet: `ShellNavigation.FarmerTrendsKey` / `FarmerCommunityKey` (farmer only; never a phone tab or rail
  slot, the farmer tab bar is unchanged). Desktop sidebar: "Trends in my area" and "Community near me" under
  My Profile.

### Tests and tools

- Harness: `FarmerPortalTrendsTests` (0.1 deg rounding, weather codes, every advisory threshold, order and cap,
  Open-Meteo parsing incl. nulls and error bodies, the soil minimum-sample privacy rule, crop minimums and
  de-duplication, talked-about ordering, the "near" author rule, routes / menu / tiles, text); updated tile
  and More-sheet expectations in `FarmerPortalUiTests` / `FarmerPortalRouteTests`.
- Local data: `tools/farmer-portal-check/seed_task3_local.sql` (after `seed_task2_local.sql`; refuses any
  database but `spicone_dev`) adds five discussions tagged `demo-task3` by the local test farmers and
  qa.mdo / qa.jmdo, with eight replies; `cleanup_task3_local.sql` removes them (and any `[smoke]` post).
- Smoke: `python tools/farmer-portal-check/smoke_task3.py [--phone <no-GPS farmer>] [--gps-phone <GPS farmer>]`
  (local API only: 401 / 403s, NoLocation, each card's scope and minimums, no personal fields, the 1 h
  caches, near paging / tab / staff state, the farmer author's name and place, the live forecast).
- Screenshots: `python tools/farmer-portal-check/shoot_task3.py --out .superpowers/sdd/<plan>/shots/task-3`
  (two sign-ins: a farmer without and one with a farm location).

### Left / for the owner

- No migration. The API now calls `api.open-meteo.com` over HTTPS; check that prod egress allows it
  (otherwise the weather is simply left out).
- Open-Meteo's free API is meant for non-commercial use (attribution given in the disclaimer). The owner
  should confirm that SPIC's use qualifies, or take their commercial plan (then set `FarmerPortal:WeatherUrl`
  to the customer endpoint; an API key would need a small change).
- The caches are per replica, so two replicas mean up to two forecast calls per point per hour.
- Prod data decides how full the cards are: farmer profiles start near zero, so "What farmers near you grow"
  leans on SAS sample crops at first; staff logins need the right HQ for "near" to find staff posts.

## 4. Fertilizer advice (Task 4, 2026-11-28)

### What it does

- **Fertilizer advice** `/farmer/fertilizer` (first home tile, first More sheet entry, desktop sidebar under My
  Profile). Two input cards like the owner's sketch: **Soil test values** (Available Nitrogen / Phosphorus /
  Potassium in kg/ha and soil pH on `FpZoneSlider`s with live Low / Medium / High chips; pH shows the lab's
  Acidic / Neutral / Alkaline) and **Crop-wise recommendations** (crop, type chips, soil type, area in acres; number
  of plants / palms for banana and coconut). Defaults N 100, P 5, K 50, pH 7.0; area from the profile (else 1);
  crop from the profile crops when one has advice. Desktop: soil card left, crop card and the button right; phone:
  stacked with the sticky button.
- **Use my soil report** (farmers linked to a SAS farmer record): fills N / P / K / pH from the latest completed
  SPIC soil report (`LabReports`, soil, not deleted), converting kg/acre or ppm to kg/ha if a row says so; the
  run records the report id (checked against the caller's own reports). Changing a value afterwards drops the
  link ("this advice uses your own numbers").
- **Result** (`Components/FarmerPortal/FertilizerResultView.razor`): status and need (kg N / P2O5 / K2O per acre)
  per nutrient with the adjustment ("+25 % because your soil is Low"), pH; **What to buy** for the whole area
  (DAP route, or SSP instead), kg and bags (urea 45 kg, others 50 kg; "Sold as SPIC Urea / SPIC DAP"); **When to
  apply** (each split with its days and products, grams per plant for banana / coconut); pH correction; **water,
  soil and nutrient roadmap** (`FertilizerTipCard`, each tip with its TNAU source link); "How we worked this out"
  (TNAU dose, your dose, the rule, the source); Ask my MDO / Find a SPIC dealer / My past advice; disclaimer
  "General guidance from TNAU/ICAR norms. For exact advice take a SPIC soil test or ask your MDO." with a My SPIC
  team link.
- **My past fertilizer advice** `/farmer/fertilizer/history` (latest 20) and `/farmer/fertilizer/history/{id}` (one
  saved run in full). `FpZoneSlider` gained optional `LowText` / `MediumText` / `HighText` (chip words).

### Endpoints (`SpicAPI/Controllers/FarmerFertilizerController.cs`, Farmer role, scoped to the caller)

| Method | Route | Notes |
|---|---|---|
| GET | `api/Farmer/fertilizer/options` | `FertilizerOptionsDto`: crops with variants (`normId`, `soilType` when the norm is soil-specific, water regime, basis, plants/ha, spacing), soil types, N / P / K / pH ranges on the elemental basis (`lowBelow`, `highAbove`, labels, `basis` N / P / K, `altBasis` P2O5 / K2O with `altFactor` 2.29 / 1.2; `fromLabMaster` is always false), products |
| GET | `api/Farmer/fertilizer/soil-report` | `FertilizerSoilReportDto`: `available`, `reportId`, `reportCode`, `generatedAt`, `n` (kg/ha), `p` (**kg P/ha**: the lab's kg/ha value read as P2O5 and divided by 2.29), `k` (kg K/ha), `ph`; `reportPBasis` ("P2O5" for the lab's kg/ha or kg/acre, "P" for ppm) and `pAsReported` (P as printed, on that basis) so the screen shows the report's own number; `missing` (codes the report has no usable value for); `notes` (conversions, unreadable or missing values); `message` when there is none |
| POST | `api/Farmer/fertilizer/recommend` `{ normId, soilType, areaAcres, plantCount?, n, p, pBasis?, k, kBasis?, ph, soilReportId? }` | `p` / `k` as entered on `pBasis` ("P" default or "P2O5") / `kBasis` ("K" default or "K2O"); rated with `FertilizerAdvisor.RateAs`. 200 `FertilizerRecommendationDto` (saved as a run, `runId`; each nutrient has `soilValue` elemental, `soilValueEntered`, `soilBasis`); 400 `{ message, errors }` (incl. `pBasis` / `kBasis`) |
| GET | `api/Farmer/fertilizer/history` | latest 20 `FertilizerRunSummaryDto` |
| GET | `api/Farmer/fertilizer/history/{id}` | one of the caller's runs in full; 404 for anyone else's |
| GET | `api/Farmer/fertilizer/latest` | the caller's latest run in short, 204 when none. **For the chatbot context and the yield forecast NPK prefill**: `crop`, `variant`, `soilType`, `areaAcres`, `soilN/P/K/Ph` (**`soilP` in kg P/ha and `soilK` in kg K/ha, elemental**, whatever unit the farmer typed), `nStatus/pStatus/kStatus` (Low / Medium / High), `phBand`, `needN/P/KKgPerAcre` (after the soil test adjustment), `fromSoilReport`, `summary` (one line) |

Contracts: `SPIC.Core/DTOs/FertilizerDtos.cs`. Client: `Services/FarmerFertilizerApi.cs` (no toasts).

### Rules (`SPIC.Core/FarmerPortal/FertilizerAdvisor.cs`, pinned by the harness)

- **Rating (fix round 1, coordinator ruling): the owner's sketch basis, elemental P and K.** N Low < 280, Medium
  280-560, High > 560; P (kg P/ha) Low < 11, Medium 11-22, High > 22; K (kg K/ha) Low < 118, Medium 118-280,
  High > 280; pH 6.5 / 7.5. Boundaries as `LabAutoResultEngine` (below Low, above High). The lab parameter master is
  **not** used for the sliders: its S-P band 22-56 is the all-India P2O5 band, so typed Tamil Nadu soil-card values
  (P as P) were rated one band too low.
- **Unit toggles:** P can be entered as kg P/ha or kg P2O5/ha (x 2.29), K as kg K/ha or kg K2O/ha (x 1.2). **One rating
  rule for the chip and the result** (fix round 2): `FertilizerAdvisor.RateAs` compares the value as entered with the
  thresholds on that basis, exact (`InBasis`: P2O5 25.19 / 50.38, K2O 141.6 / 336); the slider zones, hint and chip use
  the same function (`FertilizerUi.Shown` / `LevelAs`, `FpZoneSlider.LevelOf`). A toggle converts with 2 decimals and
  keeps the level (`ConvertKeepingLevel`: P2O5 25.18 Low -> P 10.99). The request carries `pBasis` / `kBasis`. The result shows both
  ("Soil test 18 kg P2O5/ha (7.9 kg P/ha)"); runs store the elemental values.
- **Adjustment = the soil report's dose factors** (`LabFertilizerSchedule.FactorFor`, `Sas:Lab:DoseFactors`):
  Deficient 1.25, Moderate 1.10, Normal 1.00, Excess 0.75 by default (the soil-test rating approach: low +25 %,
  high -25 %, ICAR Indian Farming 70(3) 2020). Every split is scaled by its nutrient's factor.
- **Products per split:** DAP (18-46-0) for the P2O5 but never more DAP-N than the split's N; the rest of the P2O5
  as SSP (16 % P2O5); urea (46 % N) for the N left; MOP (60 % K2O) for K2O. Alternative SSP route: SSP + urea +
  MOP. Product kg rounded to whole kg (one decimal under 0.5 kg), bags to one decimal.
- **pH bands:** < 5.5 strongly acidic (lime as per the lime requirement test), below the lab minimum (6.5) slightly
  acidic, up to the lab maximum (7.5) neutral, up to 8.5 slightly alkaline (organic matter; gypsum only for a sodic
  soil, as per the gypsum requirement test), > 8.5 strongly alkaline / sodic (TNAU reclamation). No lime or gypsum
  dose is computed: TNAU ties both to a soil test.
- **Soil report values** (`FertilizerAdvisor.ReportToElemental`): the SPIC lab's S-P in kg/ha is read as **P2O5** (its
  22-56 band) and divided by 2.29 (the screen switches P to P2O5 so the farmer sees the report's own number); S-P in
  kg/acre x 2.47105 / 2.29; S-P in ppm (Olsen P, as P) x 2.24 = kg P/ha. S-K (band 110-280, elemental) and N in kg/ha
  as they are, kg/acre x 2.47105, ppm x 2.24. **The P2O5 reading of the lab's S-P must be confirmed by SPIC's lab.**
- **Partial report:** only the values the report gives are filled; a missing (or unreadable) one is left "Not set"
  with the caution "Not in your report, enter it from your soil card", the strip names it, advice is refused until the
  farmer enters it, and the run is saved without the report id (it counts as the farmer's own numbers). The report id is also dropped when a filled value is changed.
- **Tips follow the pH** (`CropSoilTips.PhMin` / `PhMax`, migration `V38_FertilizerTipPh`): every tip that names lime
  shows only below pH 6.5 (pulses' lime tip below 6.0); red soil's crust tip has a gypsum-only twin for pH >= 6.5.
- **Area:** 1 ha = 2.47105 acres. Per-plant crops: plants = acres / 2.47105 x the source's plants per hectare
  (banana 3,080 at 1.8 x 1.8 m, coconut 175 at 7.5 x 7.5 m) unless the farmer enters a count.
- Validation: area 0.1-1000 acres, plants 1-500,000, N 0-2000, P 0-500, K 0-2000 kg/ha, pH 3-11, a known soil type,
  a soil-specific norm only on its soil.

### Tables (migration `V36_FertilizerAdvice`)

- `FertilizerCropNorms` (Id, Crop, Variant, WaterRegime, SoilType?, Basis PerHectare / PerPlant, N, P2O5, K2O
  numeric(10,2), PlantsPerHectare?, Spacing?, DurationDays?, Notes, Source, SourceUrl, SortOrder, IsActive): 27 rows.
  `FertilizerNormSplits` (NormId, Seq, Stage, DayFrom?, DayTo?, DayBasis Sowing / Planting / Calendar = named stage,
  N, P2O5, K2O; the splits add up to the norm): 65 rows. `CropSoilTips` (Crop?, SoilType?, WaterRegime, Category
  Water / Soil / Nutrient, Text, Source, SourceUrl): 66 rows. Seed and sources: `Spic.Infrastructure/Data/FertilizerAdviceSeed.cs`.
- `FertilizerRecommendationRuns` (Id bigint, FarmerUserId, NormId, Crop, Variant, SoilType, AreaAcres, SoilN/P/K/Ph,
  N/P/KStatus, PhBand, NeedN/P/KKgPerAcre, FromSoilReport, SoilReportId, Summary, InputsJson, ResultJson,
  CreatedAtUtc); index (FarmerUserId, CreatedAtUtc). No foreign keys, like the other farmer tables.

Crops: Paddy (medium, long, short Cauvery delta / Coimbatore, short other areas), Cotton (irrigated varieties,
irrigated hybrids, rainfed), Maize (irrigated varieties, irrigated hybrids, rainfed on black soil, rainfed on red
soil), Groundnut (rainfed), Black gram and Green gram (rainfed, irrigated), Soybean (irrigated, rainfed), Wheat,
Chilli, Tomato (varieties), Onion (small, Bellary), Turmeric, Banana (garden land: Robusta-type and Nendran, per
plant), Coconut (from the 5th year, per palm). **Left out on purpose** (sources disagree or lack a schedule):
sugarcane, irrigated groundnut, hybrid rice, hybrid tomato.

### Tests and tools

- Harness: `FarmerPortalFertilizerTests` (ratings at 279/280/560/561, 10.9/11/22/22.1, 117/118/280/281 and on the
  lab master, Moderate, factors equal to the soil report's incl. configured ones, unit conversion, DAP-first
  conversion incl. the N cap, SSP route, pH bands, seed integrity and the brief's doses, the sketch case end to
  end, per-plant crops, validation, the soil report reader, slider ranges, UI helpers, tile / menu / routes);
  updated tile and More-sheet expectations in `FarmerPortalUiTests` / `FarmerPortalRouteTests`.
- Local data: `tools/farmer-portal-check/seed_task4_local.sql` (spicone_dev only) links a "Demo Task4 Murugan" SAS
  farmer and a completed soil report `DEMO-T4-RPT-1` (N 180, P 18, K 95 kg/ha, pH 8.1) to the local test farmer
  6777777703; `cleanup_task4_local.sql` removes it and the local test farmers' runs.
- Smoke: `python tools/farmer-portal-check/smoke_task4.py [--phone 6777777703]` (local API only).
- Screenshots: `python tools/farmer-portal-check/shoot_task4.py --out .superpowers/sdd/<plan>/shots/task-4 [--phone ...]`.

### Left / for the owner

- Prod migrations `V36_FertilizerAdvice` and `V38_FertilizerTipPh` (owner runs prod). No config keys: factors are the
  lab's (`Sas:Lab:DoseFactors`); thresholds are the sketch's elemental ones.
- **Confirm with SPIC's lab** which basis analysts enter for S-P (P2O5 as assumed, or P). If it is P, the lab master's
  S-P band (22-56) is wrong for its own reports and `ReportToElemental` must stop dividing by 2.29.
- **Needs an agronomist:** banana potash (TNAU Robusta 330 g K2O/plant = about 411 kg K2O/acre at 1,247 plants/acre,
  while the SPIC lab schedule for banana totals about 225 kg K2O/acre); maize hybrids 150:75:75 (TNAU nutrient and
  fertigation pages) vs 250:75:75 (TNAU hybrid seed-production page and a TNAU-CPG-2012 citing paper).
- An agronomist (SPIC agri services) should sign off the seeded norms and tips before go-live; the doses are TNAU's
  blanket recommendations, read from the TNAU Agritech pages named on every row.
- Sugarcane, irrigated groundnut, hybrid rice and hybrid tomato need a confirmed source before they are added.
- SPIC complex fertilizers (SPIC Jyoti, Sangamam ...) are not offered because no grade is recorded anywhere in the
  code or the product master; add them when the master carries their grade.

## 5. Ask SPIC AI, the farmers' chatbot (Task 5, 2026-11-28)

### What it does

- **Ask SPIC AI** `/farmer/assistant` (second home tile "Ask SPIC AI", More sheet after Fertilizer advice, desktop
  sidebar under Fertilizer advice). A chat: the farmer types a farming question (max 1000 letters) or taps a starter
  question for their crops; SPIC AI answers **in the profile's PreferredLanguage** (the screen itself stays English),
  grounded in the published Digital Library items retrieved for the question and the farmer's own context. Answers
  show the library items used as link chips ("From the SPIC library", opening `/DigitalLibrary/view/{id}`), three
  follow-up chips and the time in IST; a typing indicator shows while waiting; under the composer the disclaimer
  "SPIC AI can make mistakes. Check doses on the product label or with your SPIC team before you use them." with a
  My SPIC team link.
- **My chats**: the farmer's conversations, newest first, grouped Today / Yesterday / Earlier (IST), with delete
  (confirm dialog; soft delete). Desktop / tablet: a column left of the chat; phone: `/farmer/assistant/chats`
  ("My chats" button). `/farmer/assistant/{id}` opens one chat.
- **Daily cap**: 30 questions per farmer per IST day (midnight to midnight IST, computed from UTC). The hero shows
  "N of 30 questions left today"; at the limit the composer is replaced by a "That's all for today" card with the
  API's message and Ask my SPIC team / Community near me buttons.
- **No Anthropic key** (local, or until the owner sets one): every answer is the **basic answer**, built from the
  matching library items and always starting "Basic answer from the SPIC library: ..."; the bubble carries a gold
  "Basic answer from the library" tag, the empty chat says "For now SPIC AI gives basic answers from the SPIC library,
  in English", and a non-English farmer is told basic answers are in English only. A pesticide question adds the
  label / safety line. The same basic answer is used when the Anthropic call fails or is refused.
- Access: Farmer role (API `[Authorize(Roles = Farmer)]`, page under `/farmer`); Admin / SuperAdmin see a "viewing as
  support staff" note. Farmers may now open `/DigitalLibrary/view/{id}` (the source links); the rest of the library
  keeps its rules (`RouteAccess.FarmerRoute`).

### Endpoints (`SpicAPI/Controllers/FarmerAssistantController.cs`, Farmer role, scoped to the caller)

| Method | Route | Notes |
|---|---|---|
| GET | `api/Farmer/assistant/status` | `FarmerAssistantStatusDto`: `dailyLimit`, `usedToday`, `leftToday`, `resetsAtUtc` (next IST midnight), `maxQuestionChars`, `fullAnswers` (key configured), `language`, `languageName`, `starters` |
| GET | `api/Farmer/assistant/conversations` | the caller's conversations (newest 50): `id`, `title`, `createdAtUtc`, `updatedAtUtc`, `questionCount` |
| GET | `api/Farmer/assistant/conversations/{id}` | `FarmerChatDetailDto` with `messages` (`role`, `text`, `createdAtUtc`, `sources`, `suggestions`, `provider`); 404 for anyone else's |
| DELETE | `api/Farmer/assistant/conversations/{id}` | 204; soft delete; its questions still count today |
| POST | `api/Farmer/assistant/ask` `{ conversationId?, question }` | 200 `FarmerAskResponse` (`conversationId`, `conversationTitle`, `question`, `answer`, `leftToday`, `resetsAtUtc`); 400 empty / over 1000 letters; 404 unknown conversation; 429 `{ message, retryAfterSeconds, resetsAtUtc, dailyLimit }` + `Retry-After` |

Contracts: `SPIC.Core/DTOs/FarmerAssistantDtos.cs`. Client: `Services/FarmerAssistantApi.cs` (no toasts).

### How an answer is made

1. Validate (`FarmerAssistantRules.Validate`) and load the conversation (the caller's, not deleted).
2. Load the farmer context (`SpicAPI/Services/FarmerAssistantContextLoader.cs`): profile crops, district and state
   names, land acres, water source, language; the **ratings only** (the lab's label, else Low / Medium / High from the
   status) of the latest completed SPIC soil report (same report rule as the fertilizer controller); the one-line
   summary of the latest fertilizer advice run. Never the name, phone, village, GPS or user id.
3. Under `pg_advisory_xact_lock(hashtextextended('fai:' + userId, 0))`: count the farmer's questions since IST midnight
   (`FarmerChatMessages` with Role user, deleted chats included); at the limit 429; else store the question (and a
   new conversation) and commit. The lock is released before the answer is made, so parallel taps and both API
   replicas cannot pass the cap (smoke: 8 parallel asks at 26 used give exactly 4 answers and 4 x 429).
4. Retrieve library items (`LibraryRetriever`, published only, top 4) and call `IAssistantProvider` in
   `AssistantMode.Farmer` with the farmer system prompt (`FarmerAssistantRules.SystemPrompt(language)`), the context
   block (`FarmerAssistantRules.ContextBlock`), the last 10 earlier messages (`FarmerAssistantRules.History`: starts
   with a question; back-to-back same-role messages joined) and `Assistant:FarmerMaxTokens` (1500).
5. Store the answer (sources, follow-ups, provider, language) even if the farmer has left the page.

The Anthropic call now lives in `Spic.Infrastructure/Services/Assistant/AnthropicMessagesClient.cs` (raw HTTP as
before; content blocks incl. `AnthropicContent.ImageBase64` for the leaf-photo check; HTTP errors, `refusal` and empty
replies return a failed result and the provider falls back). The library assistant keeps its own prompt, 800 tokens
and behaviour.

### Config keys

| Key | Meaning |
|---|---|
| `Assistant:AnthropicApiKey` | (existing) empty = basic answers only; in Azure `Assistant__AnthropicApiKey` from Key Vault |
| `Assistant:Model` | (existing) default `claude-sonnet-5`, used by both assistants |
| `Assistant:FarmerMaxTokens` | farmer answer length, default 1500 (Indian scripts take more tokens) |
| `Assistant:FarmerEffort` | `output_config.effort` for farmer answers, default `low` (keeps adaptive thinking short inside the 1500 tokens); empty = not sent (for a model without effort support) |
| `Assistant:Endpoint` | optional Messages API URL (a gateway / proxy, or the local stub); empty = `https://api.anthropic.com/v1/messages`. The key is sent there, so it is used only when it is `https://`, or `http://` to this machine (the stub); anything else is ignored with a warning |
| `FarmerPortal:AssistantDailyLimit` | questions per farmer per IST day; empty = 30 |
| `FarmerPortal:AssistantEnabled` | kill switch, default `true`; `false` = Anthropic is never called for farmers, every answer is the labelled basic answer ("Full SPIC AI answers are paused just now ..."). Strict (final fix wave): only empty / `true` / `1` / `on` / `yes` mean on; a typo means OFF and is logged once |
| `FarmerPortal:AssistantGlobalDailyLimit` | AI answers per IST day across ALL farmers and AI features, default 2000 (0 = none); above it farmers get the labelled basic answer until IST midnight |
| `FarmerPortal:AiKindDailyLimit:Chat` / `:LeafCheck` | optional sub-limit per AI feature inside the global one (Task 6 sets its own); empty = none |

### Daily AI budget and kill switch (fix round 1)

`SpicAPI/Services/FarmerAiBudget.cs` (`IFarmerAiBudget.TryConsumeAsync(kind, farmerUserId)`, kinds `Chat` and
`LeafCheck`) is the one daily AI budget for every farmer AI feature; Task 6 calls it with `FarmerAiKind.LeafCheck`.
Before each Anthropic call it counts today's `FarmerAiUsages` rows (IST day, all kinds, and the kind when it has a
sub-limit) and inserts one, in one transaction under the global advisory lock `farmer-ai-budget` (milliseconds; never
held during the AI call), so parallel requests and both replicas cannot pass the limit (smoke: 6 parallel asks with a
limit of 3 gave exactly 3 AI answers). The decision is `FarmerAiBudgetRules.Decide`: no key -> basic (nothing
counted); switched off -> basic; used today >= global limit, or >= the kind's sub-limit -> basic; else AI. A basic
answer chosen by the budget is the normal labelled one (gold tag) plus a gentle note in the chat: "Many farmers are
asking SPIC AI today, so this is a basic answer from the SPIC library. Full answers are back after 12 midnight." (or
"... paused just now ..." for the kill switch). It is still a 200, not a 429. `status.fullAnswers` is false while
the budget is used up or switched off. The first refusal of the day is logged once per replica. A call counts when it
is made, even if Anthropic then fails or refuses (input tokens may already be billed).

**Cost (Claude Sonnet 5: $2 per million input tokens, $10 per million output tokens).** Input dominates:

| Part of one call | Typical | Worst |
|---|---|---|
| System prompt | ~650 tokens | ~650 |
| Farmer context (crops, place, soil ratings, fertilizer summary) | ~150 | ~250 |
| Library content (top 4 items; each field max 1500 characters) | ~1,500 (today's items are short) | ~6,000 |
| History (last 10 messages: 5 answers of up to 1,500 tokens each; Tamil / Hindi script takes ~3-4x the tokens of English) | ~1,500 | ~13,000 |
| Question (max 1000 characters; Tamil script) | ~100 | ~1,500 |
| **Input** | **~4,000 tokens = $0.008** | **~21,000 tokens = $0.042** |
| Output (answer + low-effort thinking, capped at 1500) | ~500 = $0.005 | 1,500 = $0.015 |
| **Per AI answer** | **~$0.013** | **~$0.06** |

Per farmer (30 a day): ~$0.40 typical, ~$1.80 worst. **Whole portal per day at the default global limit (2000 AI
answers): ~$26 typical, ~$120 worst (about $3,600 a month worst case).** (Final fix wave, #34: the worst case now counts
a full-length Tamil history; it was ~$0.043 / ~$86.) Lower `FarmerPortal:AssistantGlobalDailyLimit`
to spend less; `FarmerPortal:AssistantEnabled=false` stops all farmer AI calls at once (no redeploy, just the setting).

### Library assistant: what changed under it

The library chat now calls Anthropic through the same `AnthropicMessagesClient`. Its prompt, 800 tokens, question block
and fallback are unchanged. Two small differences (fix round 1, review M4): a reply with `stop_reason: refusal` now
always gives the keyword answer (before, any text in it was shown), and a request the client has abandoned is no longer
answered with a keyword answer in the background. Neither is visible to a connected user.

### Tables (migration `V37_FarmerAssistant`)

New tables instead of a discriminator on `LibraryConversations` / `LibraryMessages`: those store local `DateTime.Now`
times and int ids, and every query of the live library controller (list, detail, delete, ask) would have needed a
scope filter.

- `FarmerChatConversations` (Id bigint, FarmerUserId, Title varchar(80), CreatedAtUtc, UpdatedAtUtc, IsDeleted); index
  (FarmerUserId, UpdatedAtUtc).
- `FarmerChatMessages` (Id bigint, ConversationId -> conversation with cascade, FarmerUserId, Role varchar(16), Text,
  SourcesJson, SuggestionsJson, Provider varchar(20), Language varchar(8), CreatedAtUtc); indexes (ConversationId, Id)
  and (FarmerUserId, Role, CreatedAtUtc) for the cap.
- Fix round 1, migration `V39_FarmerAiBudget`: `FarmerAiUsages` (Id bigint, Kind varchar(20), FarmerUserId, CreatedAtUtc;
  index (CreatedAtUtc, Kind)), one row per farmer AI call, and `FarmerChatMessages.SourcesRelated` (bool, default false:
  the answer did not name the linked items, shown as "Related in the SPIC library").

### Tests and tools

- Harness: `FarmerPortalAssistantTests` (the IST day boundary at 18:29:59 / 18:30:00 UTC, reset, counts-today, limits,
  cap message, validation 1000 / 1001, titles, the system prompt per language and its safety rules, the context block
  and that the facts type has no personal fields, soil rating words, the Anthropic request (system, history, context
  first, no thinking / sampling fields, image block shape), response parsing (thinking skipped, refusal), Tamil
  suggestions, the history window, the labelled basic answer incl. duplicates / pesticide / Tamil, the keyword
  provider in farmer mode, starters, the screen helpers, tile / More sheet / routes); updated tile and More-sheet
  expectations in `FarmerPortalUiTests` / `FarmerPortalRouteTests`.
- Smoke: `python tools/farmer-portal-check/smoke_task5.py [--phone ...] [--cap-phone ...]` (local API without a key:
  401 / 403, validation, basic answers, sources, another farmer's 404s, delete, the cap incl. 8 parallel asks) and
  `--mode stub --record <file>` against `tools/farmer-portal-check/fake_anthropic.py`, a local stand-in for the
  Messages API (the Anthropic path, the request body, history, failure and refusal fallback). The stub never calls
  Anthropic.
- Screenshots: `python tools/farmer-portal-check/shoot_task5.py --out ... --set basic|stub`.
- `tools/farmer-portal-check/cleanup_task5_local.sql` removes the local test farmers' chats (resets their allowance).

### Left / for the owner

- Prod migration `V37_FarmerAssistant` (owner runs prod).
- Set `Assistant__AnthropicApiKey` for full answers in the farmer's language; until then farmers get labelled basic
  English answers from the library. Cost: see "Daily AI budget and kill switch" (~$26 a day typical, ~$120 worst at the
  default 2000 AI answers a day). **Also set a monthly spend limit on the Anthropic workspace / key used here** (Claude
  Console, workspace limits) as a second, independent brake.
- Prod migration `V39_FarmerAiBudget` (after V38). `FarmerAiUsages` grows by at most the daily limit (2000 rows a day);
  old rows can be deleted at any time (only today's are read).
- The library has few published items today; answers (the basic ones especially) are only as good as the library.
- An agronomist should read a sample of real answers (Tamil especially) before go-live.

## 6. Leaf check, the leaf-photo deficiency check (Task 6, 2026-11-28)

### What it does

- **Leaf check** `/farmer/leaf-check` (third home tile "Leaf check", More sheet after Ask SPIC AI, desktop sidebar under
  Ask SPIC AI). The farmer picks the crop (chips; profile crops first and the first one chosen), takes a photo ("Take a
  photo" opens the back camera: `<InputFile capture="environment">`) or chooses one from the gallery, sees the preview
  (Retake / Another photo), optionally says which leaves have the problem (Older / Young / All / Not sure) and taps
  "Check my leaf". Tips for a good photo: one leaf, daylight, plain background (white paper or plain cloth), sharp. The
  browser shrinks the photo to a 1600 px JPEG first (`RequestImageFileAsync`; falls back to the original file up to 8 MB).
- While it is checked, the preview shows a scanning line and "Checking your leaf..." with the three steps.
- **Result** (`Components/FarmerPortal/LeafCheckResultView.razor`): summary band (photo, condition, confidence bar with
  Quite sure / Fairly sure / Not sure, the top nutrients, "Checked by SPIC AI" or the gold **"Basic colour check"** tag and
  why), **Likely nutrients** (likelihood bars), **What we saw** (pattern, a six-step leaf colour chart with the score,
  green / yellow / brown shares, which leaves the farmer named, the symptoms), **What to do** (the steps, then per likely
  nutrient the recommended doses with their sources: Soil / Leaf spray, product, dose with grams per litre, note, the
  TNAU page it comes from; nitrogen links to Fertilizer advice), the soil-test strip, then Get a soil test / Ask my MDO / Check another leaf / My past checks and
  the disclaimer "AI suggestion from a photo. Confirm with a soil test or your MDO." (basic checks: "Basic colour check from
  the leaf colours only, not an expert diagnosis. ..."). Not a leaf: "This does not look like a leaf" with retake tips.
- **My past leaf checks** `/farmer/leaf-check/history` (latest 30, 240 px thumbnails) and `/farmer/leaf-check/history/{id}`
  (the saved result with the photo, and "Delete this check and its photo" with a confirm dialog).
- **Daily cap**: 10 checks per farmer per IST day (`FarmerPortal:LeafCheckDailyLimit`); the hero shows "N of 10 checks left
  today"; at the cap a "That's all for today" card. Deleted checks still count.

### Endpoints (`SpicAPI/Controllers/FarmerLeafCheckController.cs`, Farmer role, scoped to the caller)

| Method | Route | Notes |
|---|---|---|
| GET | `api/Farmer/leaf-check/status` | `LeafCheckStatusDto`: `dailyLimit`, `usedToday`, `leftToday`, `resetsAtUtc`, `fullCheck` (key set, switched on, budget left), `crops`, `maxPhotoBytes` |
| POST | `api/Farmer/leaf-check` (multipart `photo`, `crop`, `leafAge`) | 200 `LeafCheckResultDto`; 400 `{ message, errors: { photo / crop / leafAge } }` (no photo, over 8 MB, not JPEG / PNG / WebP by magic bytes, HEIC, unreadable or incomplete, under 64 px, JPEG over 60 MP, PNG / WebP over 20 MP or too little data for their size, unknown crop); 429 `{ message, retryAfterSeconds, resetsAtUtc, dailyLimit }` + `Retry-After` |
| GET | `api/Farmer/leaf-check/history` | latest 30 `LeafCheckSummaryDto` (condition, top nutrient, confidence, provider, colour score) |
| GET | `api/Farmer/leaf-check/{id}` | one check in full; 404 for anyone else's or a deleted one |
| GET | `api/Farmer/leaf-check/{id}/image[?thumb=true]` | the stored JPEG (owner only, `Cache-Control: private`); `thumb` = 240 px |
| DELETE | `api/Farmer/leaf-check/{id}` | 204; soft delete: the row stays (daily count), the photo file is removed |

Contracts: `SPIC.Core/DTOs/LeafCheckDtos.cs`. Client: `Services/FarmerLeafCheckApi.cs` (no toasts).

### How a check is made

1. Validate the form; read at most 8 MB; the format comes from the first bytes only (JPEG `FF D8 FF`, PNG, WebP
   `RIFF....WEBP`; HEIC gets its own message), never from the client's content type (`LeafCheckRules.ValidateUpload`).
2. `SpicAPI/Services/LeafImageProcessor.cs` (SkiaSharp 3.119.2, the version PDFtoImage already brought; explicit reference
   added): at most 3 decodes at a time per replica (`ProcessAsync`, a static gate; fix round 1); size refused from the
   header before decoding (JPEG > 60 MP, PNG / WebP > 20 MP, PNG / WebP > 4 MP with < 10 KB per MP); big JPEGs decoded
   at a reduced scale near 2048 px; drawn once, upright from the EXIF orientation and on white, straight into the at most
   1024 px result; re-encoded as JPEG quality 80 (no EXIF / GPS survives), plus a copy of at most 256 px for the
   metrics. Memory (final fix wave, #46, corrected): the decoded image is one full-size bitmap besides the upload bytes
   and the codec's own buffers, so the worst case is about 190 MB for one 20 MP PNG decode and about 0.6 GB per replica
   with all 3 decode slots busy (the API container has 2 GiB in prod).
3. Colour metrics (`SPIC.Core/FarmerPortal/LeafColorMetrics.cs`, pure; see below).
4. The photo is written to `PrivateUploads/FarmerLeaf/{userId}/{guid}.jpg` (fix round 1: a private root next to, not
   inside, the shared `Uploads` tree, because `api/DealerFile/view`, `api/Sas/file`, `api/Community/file` and the guest
   house image route serve any file under `Uploads` to any signed-in user; `FarmerPortal:LeafPhotoRoot` overrides the
   folder). Only `api/Farmer/leaf-check/{id}/image` (owner only) serves it. Defence in depth: `api/Community/file` refuses a
   FarmerLeaf folder and `api/DealerFile/view` now checks the path stays inside `Uploads` (it had no containment check, so
   `..` could have reached the private root). Then, under `pg_advisory_xact_lock(hashtextextended('fleaf:' + userId, 0))`,
   today's checks are counted and the row inserted (over the cap: the file is removed, 429).
5. Under 5 % leaf pixels: no AI call ("not a leaf"). Otherwise one unit of the shared daily AI budget
   (`IFarmerAiBudget`, kind `LeafCheck`); allowed: Claude vision (`LeafVisionService` through the shared
   `AnthropicMessagesClient`, same key / model / endpoint / `Assistant:FarmerEffort`): one user message with the image
   block (base64 JPEG) and a text block (crop, the farmer's leaf note, the metrics), `output_config.format` = the JSON
   schema (structured output), max 1500 tokens. The answer is validated by `LeafVision.Parse`.
6. No key / switched off / budget used up / unreadable or failed answer: the **basic colour check**
   (`LeafCheckRules.RuleDiagnosis`), labelled with the reason (`no-key`, `paused`, `budget`, `ai-failed`, `not-a-leaf`).
7. Correctives for the likely nutrients (likelihood >= 0.25, top three): the crop's own rows, else the general rows.
8. The result is saved as JSON on the row (`Provider` ai / basic, `Condition`, `TopNutrient`, `Confidence`).

### Colour metrics and rules (pinned by the harness)

- Leaf pixels: saturation >= 0.18 and value >= 0.12; green hue 70-170 deg, yellow 40-70 deg, brown below 40 deg (or a dark
  red-brown) with value <= 0.65 and within 6 % of the shorter side of green / yellow tissue. White / grey / black, blue,
  bright red, light tan (palm, card) and brown far from the leaf (table, soil) are background.
- Measured: leaf share of the photo, mean hue, green ratio G/(R+G+B), green / yellow / brown shares, brown share of the
  leaf's edge band (distance to the background <= max(2, 6 % of sqrt(leaf pixels)); the photo border is not an edge) and
  of the inside, mixed-block share (blocks of 1/24 of the shorter side with >= 15 % yellow that also hold >= 10 % green
  and >= 20 % yellow), uniformity = 1 - mixed share.
- Leaf colour score 1-6 (IRRI LCC idea, not calibrated): mean hue < 55 deg = 1; else by the brightness of the mean colour
  0.78+ = 1, 0.68+ = 2, 0.58+ = 3, 0.48+ = 4, 0.38+ = 5, darker = 6; a hue below 75 deg caps it at 2.
- Pattern: none (yellow < 8 %, brown < 5 %), margin (brown >= 5 %, edge band >= 25 % brown and >= 2x the inside),
  interveinal (yellow >= 8 %, mixed >= 40 %), uniform (yellow >= 60 %), patchy (other yellow), spots (brown only).
- Basic colour check (full table in `.superpowers/sdd/2026-11-27-farmer-portal/task-6-report.md`): uniform yellow on older /
  unknown leaves: N 0.6 (S 0.25), on young leaves: S 0.5 (N 0.3); interveinal on young leaves: Fe 0.55, Zn 0.45, Mn 0.3,
  on older: Mg 0.6; brown edges on older: K 0.6, on young: Ca / B; confidence always <= 0.5.

### Config keys

| Key | Meaning |
|---|---|
| `FarmerPortal:LeafCheckDailyLimit` | checks per farmer per IST day; empty = 10 (placeholder in `SpicAPI/appsettings.json`) |
| `FarmerPortal:LeafPhotoRoot` | folder for the leaf photos; empty = `<content root>/PrivateUploads` (in Azure: the `api-private` share mounted at `/app/PrivateUploads`). Never a folder under `Uploads` |
| `FarmerPortal:AiKindDailyLimit:LeafCheck` | (Task 5) optional sub-limit of photo checks inside the global AI budget |
| `FarmerPortal:AssistantEnabled`, `FarmerPortal:AssistantGlobalDailyLimit` | (Task 5) the kill switch and the global budget also cover leaf checks |
| `Assistant:AnthropicApiKey`, `Model`, `Endpoint`, `FarmerEffort` | (existing) the vision call uses the same settings |

### Tables (migration `V40_LeafCheck`)

- `LeafDiagnoses` (Id bigint, FarmerUserId, Crop varchar(40), LeafAgeHint, ImagePath varchar(200)?, ImageWidth / Height /
  Bytes, MetricsJson, ResultJson?, Provider ai / basic, BasicReason?, Condition?, TopNutrient?, Confidence?, CreatedAtUtc,
  IsDeleted, DeletedAtUtc?); index (FarmerUserId, CreatedAtUtc). No foreign keys, like the other farmer tables.
- `NutrientCorrectives` (Id, Nutrient, Crop? (null = general), Product, Method Soil / Foliar, Dose, Note, Source, SourceUrl,
  SortOrder, IsActive): 50 seeded rows (`Spic.Infrastructure/Data/NutrientCorrectiveSeed.cs`; general rows for all ten
  nutrients, own rows for Paddy, Cotton, Groundnut, Maize, Banana), read on TNAU Agritech pages through the Internet
  Archive. Fix round 1: every dose is the TNAU page's own value (general urea 1 %, MgSO4 2 % + 1 % urea, FeSO4 1 %; no
  citric acid figure); a row that is not a TNAU value must have no link and the Source "General guidance (not a TNAU
  value); ask your SPIC officer" (none today; the in-app "top-dress per Fertilizer advice" row has no link either).

### Cost (Claude Sonnet 5: $2 / $10 per million input / output tokens)

One check: image ~1,050 tokens (1024 x 768) + prompt, schema and metrics ~1,000 = ~2,100 input ($0.004) + JSON answer and
low-effort thinking ~500 output ($0.005) = **~$0.01 typical, ~$0.02 worst** (1500 output tokens). 10 a day per farmer =
~$0.10. Leaf checks share `AssistantGlobalDailyLimit` (2000 AI calls a day) with the chat.

### Tests and tools

- Harness: `FarmerPortalLeafCheckTests` (pixel classes; metrics on synthetic bitmaps: all green, half yellow, uniform
  yellow, interveinal stripes, brown edges, brown spots, a leaf on white, a brown table, a blank page; LCC mapping;
  pattern thresholds; the rule fallback; JSON parsing incl. fences, truncated / array / unknown condition, codes,
  percentages, duplicates, limits; magic bytes and sizes; the image pipeline incl. EXIF orientation 6 and no EXIF / GPS in
  the output, PNG transparency, WebP, corrupt and tiny files; the vision request; the correctives seed and choice; the
  result labels; screen helpers, tile, More sheet and routes); updated tile / More-sheet expectations.
- `python tools/farmer-portal-check/make_leaves.py --out <dir>` draws the test photos (healthy, yellow, interveinal and
  brown-edged leaves, a printed page, an EXIF-rotated photo with GPS, a 2400 px PNG, a PDF named .jpg). Nothing downloaded.
- Smoke: `python tools/farmer-portal-check/smoke_task6.py --leaves <dir>` (no key: 72 checks), `--mode stub --record <f>`
  against `fake_anthropic.py` (now answers image requests with vision JSON; `POST /__mode {"vision": "auto|malformed|fail|
  refuse|notleaf"}`), `--mode kill`. `cleanup_task6_local.sql` resets the test farmers (delete
  `SpicAPI/PrivateUploads/FarmerLeaf` by hand).
- Screenshots: `python tools/farmer-portal-check/shoot_task6.py --out ... --set stub|basic --leaves <dir>`.

### Left / for the owner

- Prod migration `V40_LeafCheck` (after V39). The API container needs SkiaSharp's Linux native library: the explicit
  `SkiaSharp.NativeAssets.Linux.NoDependencies` 3.119.2 reference (already brought by PDFtoImage) covers it.
- **Provision the private photo share before deploying the API with Task 6** (fix round 1): `infra/azure/main.bicep` adds
  the Azure Files share `api-private` (50 GB quota), its Container Apps environment storage and the API volume mount at
  `/app/PrivateUploads` (the Dockerfile creates the folder). Run the infra deployment (what-if first) before or with the
  API release. Without the mount the photos land on the container's own disk: lost on restart, and with two replicas a
  photo saved on one is "not found" on the other. Photos are about 100-200 KB each; a deleted check removes its file;
  nothing purges old photos yet.
- **An agronomist should sign off the correctives.** The general rows now use TNAU's strengths (urea 1 %, MgSO4 2 % + 1 %
  urea, FeSO4 1 %) instead of the brief's examples (urea 1-2 %, MgSO4 1 %, FeSO4 0.5 % + citric acid), which no fetched
  TNAU page gives; use the brief's values only once an agronomist approves them (then with no TNAU link).
- The basic colour check is a hint: lighting changes the colour score, and a brown background right next to the leaf
  (soil, a dark hand) reads as dry edges. The tips ask for a plain background.
- Android WebView camera capture (`capture="environment"`) was not tried on a device in this task.

## 7. Harvest yield forecast (Task 7, 2026-11-28)

### What it does

- **AI Harvest Yield Prediction** `/farmer/yield` (fourth home tile "Harvest forecast", More sheet after Leaf check, desktop
  sidebar under Leaf check). The title follows the owner's sketch, but **no AI model is called**: the estimate is the
  documented rule model `YieldEstimator` over seeded crop norms, and the disclaimer says so ("Estimate from crop norms and
  your inputs, not a guarantee. This is a model estimate, not a field visit or a satellite reading ...").
- Inputs like the sketch, in two cards. **Your crop and field**: crop chips (eight crops with a norm), cultivated area in
  acres (with "= 1.21 ha"), irrigation method (Canal / Borewell Irrigated, Rainfed, Drip, Sprinkler; Rainfed is greyed out
  for sugarcane and banana, which have no rainfed norm). **This season**: Satellite canopy vigour (NDVI) 0.35-0.92, default
  0.72, with "Not sure? Pick how your crop looks: Sparse / Medium / Dense" (0.45 / 0.62 / 0.78, small field pictures);
  Seasonal rainfall 400-1400 mm, default 850, zones from the chosen crop's band; Recommended NPK applied 50-120 %, default
  90 %. Crop, area and irrigation are prefilled from the profile (first profile crop with a norm, else Paddy; area else 3.0
  acres; canal / borewell / mixed / no answer = Canal / Borewell Irrigated).
- **NPK prefill**: stays at the sketch's 90 %. A fertilizer run (Task 4) says what to apply, not what was applied, so there is
  no meaningful mapping to "% applied"; the slider hint names the latest advice instead ("Your last fertilizer advice:
  Paddy, 28 Nov. Applied all of it? Set 100 %.").
- **Result** (`Components/FarmerPortal/YieldResultView.razor`): summary band (expected tonnes, quintals, t/ha and t/acre, the
  low - expected - high range bar, the confidence ring and why the range is that wide; range, good-management, Tamil Nadu
  average and your t/ha), **What shapes your yield** (one bar per factor, 100 % = best, what each costs in kg / t, the
  biggest loss marked), **How to get more** (2-3 tips with the gain, links to Fertilizer advice / Leaf check, plus warnings
  for over 100 % NPK or a very dense canopy), **How we worked this out** (norm x factors = t/ha, x hectares = t, the
  sources), actions and the disclaimer.
- **My past forecasts** `/farmer/yield/history` (latest 20) and `/farmer/yield/history/{id}` (one saved forecast in full).

### Endpoints (`SpicAPI/Controllers/FarmerYieldController.cs`, Farmer role, scoped to the caller)

| Method | Route | Notes |
|---|---|---|
| GET | `api/Farmer/yield/options` | `YieldOptionsDto`: crops (product, a norm per irrigation class: typical / low / high t/ha, rain band), methods, the NDVI / rainfall / NPK sliders, the looks, `prefill` (crop, area, method, NPK, `*FromProfile`, `lastFertilizerCrop` / `lastFertilizerAtUtc`) |
| POST | `api/Farmer/yield/predict` `{ crop, method, areaAcres, ndvi, ndviSource: value / look, rainfallMm, npkPercent }` | 200 `YieldPredictionDto` (saved, `id`); 400 `{ message, errors }` (crop, method incl. "rainfed sugarcane", areaAcres 0.1-1000, ndvi 0.35-0.92, ndviSource, rainfallMm 400-1400, npkPercent 50-120). Crop and method are matched without case |
| GET | `api/Farmer/yield/history` | latest 20 `YieldPredictionSummaryDto` |
| GET | `api/Farmer/yield/history/{id}` | one of the caller's forecasts in full; 404 for anyone else's |

Contracts: `SPIC.Core/DTOs/YieldDtos.cs`. Client: `Services/FarmerYieldApi.cs` (no toasts). No config keys.

### The model (`SPIC.Core/FarmerPortal/YieldEstimator.cs`, pinned by the harness)

`expected t/ha = norm x f_ndvi x f_rain x f_npk x f_irrigation`; `total t = t/ha x acres x 0.4047`.

- **Norm**: the crop's typical yield with good management in Tamil Nadu for its irrigation class (drip and sprinkler use the
  Irrigated row, rainfed the Rainfed row).
- **f_ndvi** (canopy vigour), piecewise linear through (0.35, 0.45), (0.60, 0.85), (0.72, 1.00), (0.88, 1.00), (0.92, 0.96):
  a sparse canopy catches too little light, a full one (0.72-0.88) gives the norm, a very lush one risks lodging.
- **f_rain** against the crop's band: inside 1.0; below, the FAO water-production rule `1 - Ya/Ym = Ky (1 - ETa/ETm)` with
  the relative deficit `(low - rain) / low`: rainfed `1 - Ky d` (at least 0.30), irrigated only 30 % of that loss (the brief's
  buffer); above, `1 - 0.35 (rain - high) / high` (at least 0.60) for both (waterlogging, leaching, disease).
- **f_npk**, diminishing returns: `1 - 0.20 ((100 - p) / 50)^1.5` up to 100 % (50 % 0.80, 75 % 0.93, 90 % 0.98), 1.0 above
  with an over-application warning.
- **f_irrigation**: canal / borewell and rainfed 1.00, drip 1.05, sprinkler 1.02, paddy under drip or sprinkler 0.90
  (aerobic rice). Model assumptions.
- **Range** +/- 12 % with an NDVI value (`ndviSource` "value": the farmer moved the slider or typed it), 20 % when picked by
  look ("look") or left untouched at 0.72 ("default", also when the field is not sent; reason "Crop vigour was left at the
  default; move the slider or pick how your crop looks."), +4 % rain outside the band, +3 % NPK under 70 %, at most 25 %.
  Ring = 100 - 2.5 x range (70+ High, 40-69 Medium, under 40 Low confidence). So the sketch as a farmer first sees it
  (NDVI untouched) is +/- 20 %, Medium confidence (fix round 1).
- **Factor loss** = expected / f - expected (the yield that factor costs on the whole area); tips are the largest gains
  (full NPK, fuller canopy, rain), drip for non-paddy crops on canal / borewell, or "close to the best" when nothing costs
  yield. Always 2-3 tips: when fewer than two gain tips exist, plain ones are added in this order: check the canopy (only
  when crop vigour was left at the default), plan labour / bags / transport around the range (final fix wave: the
  never-reached soil-test filler was removed; the drip tip says its 5 % is an assumption). The owner's sketch (Paddy,
  3 acres, canal, 0.72, 850 mm, 90 %) gives 5.70 t/ha, **6.92 t (69 quintals)**: 5.53-8.30 t, medium confidence with the
  NDVI untouched; 6.09-7.75 t, high confidence with 0.72 entered.

### Tables (migration `V41_YieldForecast`)

- `CropYieldNorms` (Id, Crop, IrrigationClass Irrigated / Rainfed, TypicalTPerHa, LowTPerHa, HighTPerHa, StateAverageTPerHa?,
  RainLowMm, RainHighMm, WaterNeedMinMm, WaterNeedMaxMm, YieldResponseFactor (Ky), Product, Unit "t", Notes, Source, SourceUrl,
  SortOrder, IsActive); unique (Crop, IrrigationClass); 14 rows from `Spic.Infrastructure/Data/CropYieldNormSeed.cs`:

  | Crop | Irrigated t/ha (range) | Rainfed t/ha (range) | Rain band mm | Ky | TN average 2022-23 |
  |---|---|---|---|---|---|
  | Paddy (grain) | 5.8 (4.5-7.0) | 3.6 (2.5-4.5) | 800-1300 | 1.10 (assumed) | 3,500 kg rice = about 5.2 t paddy |
  | Maize (grain) | 7.5 (5.5-9.0) | 5.0 (3.5-6.0) | 500-900 | 1.25 | 7.0 |
  | Cotton (kapas) | 2.0 (1.4-2.6) | 1.2 (0.7-1.8) | 600-1100 | 0.85 | 313 kg lint (not shown) |
  | Groundnut (pods) | 2.6 (1.8-3.2) | 2.0 (1.2-2.6) | 500-800 | 0.70 | 2.6 |
  | Sugarcane (cane) | 115 (85-140) | none | 800-1400 | 1.20 | 111 |
  | Banana (bunches) | 50 (35-70) | none | 800-1400 | 1.30 | 39.4 |
  | Black gram | 0.9 (0.6-1.1) | 0.75 (0.45-0.9) | 450-700 | 1.15 | 0.68 |
  | Green gram | 1.0 (0.7-1.25) | 0.8 (0.35-1.0) | 450-700 | 1.15 | 0.36 |

  Sources (named on every row): TNAU variety / research-station pages (rice CO 51 6,623 and ADT 45 5,900 kg/ha; ARS
  Paramakudi ANNA (R) 4 3.7 t/ha, PMK (R) 3 3.2-3.5 t/ha; maize COH(M) 8 7,500-8,000 irrigated / 5,000-5,500 rainfed; cotton
  CO 14, CCH 2623, SVPR 6, Sumangala; groundnut VRI 8 and TMV 14 irrigated / rainfed; sugarcane Co 86032 110 and CoC 24 133
  t/ha; PRS Vamban VBN 10 / VBN 8; green gram VBN 4), ICAR-NRCB (Robusta 47.2 t/ha conventional planting), DES Chennai
  Statistical Hand Book of Tamil Nadu 2022-23 tables 4.3 / 4.20 (state averages, read from the PDF), FAO Irrigation Water
  Management manual 3 table 5 (seasonal water need) and FAO Irrigation and Drainage Paper 33 (Ky). Rice is not in FAO 33, so
  its Ky is assumed and paddy's source says "Ky assumed"; the pulses' source says "Ky of FAO's bean as a pulses proxy"; only
  the other rows say "Ky (FAO I&D paper 33)" (pinned by the harness). "How we worked this out" also says the rain band, the
  curves and the irrigation factors are the model's assumptions. The rain bands are model choices (the season rainfall in which the norm holds), not published figures.
  Read 2026-11-28; agritech.tnau.ac.in refused direct connections, so the TNAU figures come from search extracts of those
  pages and of the TNAU station pages.
- `YieldPredictions` (Id bigint, FarmerUserId, NormId, Crop, Method, IrrigationClass, AreaAcres, Ndvi, NdviSource, RainfallMm,
  NpkPercent, ExpectedT, LowT, HighT, ConfidenceLabel, ResultJson, CreatedAtUtc); index (FarmerUserId, CreatedAtUtc). No
  foreign keys, like the other farmer tables.

### Tests and tools

- Harness: `FarmerPortalYieldTests` (NDVI curve points, strictly increasing to 0.72 and never falling to 0.88, the lodging
  drop; NPK 0.80 / 0.93 / 1.0, increasing with diminishing returns, the warning; rain band, Ky deficit, the 30 % irrigated
  buffer, excess and floors; irrigation factors and norm choice; the sketch defaults inside paddy's range and equal to norm x
  factors x acres x 0.4047; every norm's sketch values inside its own range; low <= expected <= high over 1,000+ input
  combinations; range widths and confidence bands; factor losses, biggest loss, tips; validation; profile mapping and
  prefill; options; seed integrity and sources; screen helpers incl. the crowded slider labels, tile, More sheet and
  routes); updated tile / More-sheet expectations in `FarmerPortalUiTests` / `FarmerPortalRouteTests`.
- Smoke: `python tools/farmer-portal-check/smoke_task7.py` (local API only; 42 checks: access 401 / 403, options and prefill,
  the sketch, low inputs by look, the NPK warning, validation, history scoped to the caller).
  `cleanup_task7_local.sql` removes the local test farmers' forecasts.
- Screenshots: `python tools/farmer-portal-check/shoot_task7.py --out ... [--set farmer|empty|error]` (`--set empty` with a
  farmer who has no forecasts; `--set error` with `--storage-in` from a `--storage-out` run, while the API is stopped).

### Left / for the owner

- Prod migration `V41_YieldForecast` (after V40). No config keys; no AI budget is used.
- **An agronomist should sign off the norms and the curves** before go-live: the typical yields and ranges, the rain bands,
  rice's assumed Ky, the drip / sprinkler factors (1.05 / 1.02) and aerobic paddy (0.90), and the NDVI values behind
  Sparse / Medium / Dense.
- NDVI is typed by the farmer or picked by look: there is no satellite feed yet. A Sentinel-2 NDVI for the farmer's field
  (from the profile's GPS) would narrow the range.
- Crops without a confirmed norm (coconut, turmeric, chilli, onion, tomato, wheat, soybean) are not offered; add a seed row
  with its sources to offer one.

## Hardening (final fix wave, 2026-11-28)

The whole-branch review found that open phone sign-up gives anyone a Farmer JWT, and most staff APIs only check
`[Authorize]`. This wave closes that and the go-live gaps. Commits: Group A (security), B (data and config), C (go-live
gates), D (polish).

### Farmer deny-by-default (`SpicAPI/Controllers/FarmerAccessAttribute.cs`)

`FarmerDenyByDefaultFilter` is registered globally (`AddControllers(o => o.Filters.Add<...>())`). It answers **403**
`{ "message": "This is not available in the farmer app." }` when the caller's role claim is `Farmer` and neither the action
nor its controller carries `[FarmerAccess]`, whatever else the endpoint says. Since the residual fix (R1) that includes
`[AllowAnonymous]` endpoints and endpoints without `[Authorize]`: several of them accept "any signed-in user" in their own
code (the IFMS relay, the Excel import), which a public Farmer token must not be. A caller with no token is unaffected
(still anonymous there), and so is every staff / dealer caller. `IfmsAutomationController` and `ExcelBulkUpload/import`
also refuse the Farmer role in their own code (`FarmerDenyByDefaultFilter.IsSignedInStaff`). A refusal is logged at
Information with the verb and route template only (no user id, phone or query string).

`SPIC.RegressionHarness/FarmerPortalHardeningTests` walks every SpicAPI controller by reflection and pins the list
below exactly, so a new `[FarmerAccess]` (or a lost one) fails the harness until the list is changed on purpose. The list
was built from the farmer pages, `Fp*` components, farmer services, the shell (MainLayout, AuthHttpMessageHandler) and the
local request log (`AppRequestLogs` rows with role Farmer), then confirmed by `walk_final.py` (every farmer page, no 403).

The Farmer allow-list (signed-in endpoints a Farmer token may call):

| Area | Endpoints |
|---|---|
| Shell | `GET api/Authentication/permissions`, `POST api/Authentication/logout` |
| Anonymous endpoints a signed-in farmer's app calls with its token (pinned separately) | `POST api/FarmerAuth/otp/request`, `POST api/FarmerAuth/otp/verify`, `POST api/Authentication/refresh`, `POST api/Telemetry/batch`; every other anonymous endpoint (staff login, IFMS relay, Excel import, Lab exports, ContactUs, seed-default-user) answers 403 to a Farmer token |
| Farmer portal | every action of FarmerProfile (`GET/PUT/DELETE api/Farmer/profile`), FarmerConnect (dealers, contacts, contacts/requests, contacts/{id}/request), FarmerTrends (trends, weather), FarmerFertilizer (options, soil-report, recommend, history, history/{id}, latest), FarmerAssistant (status, conversations, conversations/{id} GET/DELETE, ask), FarmerLeafCheck (status, POST, history, {id} GET/DELETE, {id}/image), FarmerYield (options, predict, history, history/{id}) |
| Community | stats, recent, discussions (GET, POST), near, discussions/{id} (GET, PUT, DELETE), discussions/similar, discussions/{id}/status, discussions/{id}/replies, replies/{id} (DELETE), discussions/{id}/like / save / follow, replies/{id}/like, discussions/{id}/attachments, replies/{id}/attachments, attachments/{id} (DELETE), file/{*path}, me, me/avatar (POST, DELETE), products, products/{name}/join, lookups |
| Digital Library | `GET api/Library/{id}`, `GET api/Library/file/{*path}` (item pages linked from SPIC AI answers) |
| SAS lab reports | `GET api/Lab/languages`, `GET api/Lab/reports`, `GET api/Lab/reports/{id}`, `GET api/Lab/reports/{id}/pdf` |
| SAS samples | `GET api/Sas/collections`, `GET api/Sas/collections/{id}`, `GET api/Sas/consignments/{id}`, `GET api/Sas/lookups`, `GET api/Sas/samples/{itemId}/results` (all scoped to the farmer by the API) |
| SAS payments | `GET api/Sas/payments`, `/me`, `/stats`, `/{id}`, `/{id}/proof` (farmer read-only mode, scoped by the API) |
| Lookups | `GET api/State`, `GET api/District/byState/{stateId}`, `GET api/Region/byState/{stateId}`, `GET api/PincodeLookup/{pincode}` |

Closed to farmers on purpose (checked by the harness and `smoke_final.py`): `api/User/*`, `api/EmployeeRegistration`,
`api/DealerFile/view`, `api/CSR2/*` (the farmer phone in `by-csr1`), **`api/Library/assistant/*`** (unbudgeted AI; farmers use
SPIC AI with its budget), `api/FarmerRequests` (staff side), `api/Help/*`, `api/Metrics/*`, `api/Profile`, `api/Sas/file`,
`api/Sas/farmers`, `api/Lab/reports/{id}/xlsx`, `POST api/Community/products/{name}/image`.

Note for the owner: a Farmer account that also has a designation (older SAS accounts) keeps the staff page rules in the UI,
but now gets 403 from any staff API outside this list. That is intended: the Farmer role is the public role.

### UserController

No page in this repository calls `api/User/create-user`, `update-user`, `delete-user/{id}` or `update-status/{id}` (git grep
over every `.razor`, `.cs`, `.js`, `.py` and `.ps1`; no rows for them in the local request log). They now carry
`[Authorize(Roles = "Admin,SuperAdmin,CorporateAdmin")]`, and a SuperAdmin or Farmer role can only be given by a SuperAdmin
(403 otherwise, before anything is created). `seed-default-user` (anonymous, fixed password) is unchanged: owner item.

### Daily caps (`SPIC.Core/FarmerPortal/FarmerDailyCapRules.cs`)

Per farmer per IST day, counted and inserted under a per-farmer `pg_advisory_xact_lock` (`SpicAPI/Services/FarmerDailyLock.cs`),
429 with a plain message the farmer screens show and a `Retry-After` header:

| What | Cap | Config key |
|---|---|---|
| Community discussions | 5 (deleted ones count) | `FarmerPortal:CommunityDailyPosts` |
| Community replies | 30 | `FarmerPortal:CommunityDailyReplies` |
| Community attachment megabytes | 20 MB (on the farmer's own discussions and replies) | `FarmerPortal:CommunityDailyAttachmentMb` |
| Fertilizer recommendations | 50 | `FarmerPortal:FertilizerDailyLimit` |
| Harvest forecasts | 50 | `FarmerPortal:YieldDailyLimit` |
| Call-back requests (across officers) | 10 (the 3-open-per-officer cap stays) | fixed |

Farmers attach photos (JPG, PNG, WEBP) and PDFs only; staff keep DOC / DOCX. Staff and dealers have no Community caps.
Moderation is unchanged: the author, Admin and CorporateAdmin can delete (soft delete) a discussion or reply; there is no new
moderation screen (owner decision). Fertilizer and yield now save in one `SaveChanges`: the stored result has no id, and the
history detail puts the row's id and time back.

### Refresh tokens

`FarmerPortal:RefreshExpiryDays` (default 30) is used for Farmer refresh tokens only, so a farmer who opens the app within a
month needs no new SMS code. Every other role keeps `Jwt:RefreshExpiryDays` (default 2).

### Privacy notice, consent and account deletion

**The privacy notice wording is a DRAFT for SPIC legal review.** It lives on `/farmer/privacy` (public, before sign-in;
`Pages/FarmerPortal/FarmerPrivacy.razor`): what is kept (phone, name, village / GPS, crops, soil values, leaf photos, chat
text, call-backs, Community posts, page and error logs without the phone), why, who sees it (SPIC staff in the farmer's
area for call-backs, the SPIC lab, Community members, service providers with only what they need), retention ("until you
delete your account"; sign-in codes one day), how to change or delete, and how to ask (My SPIC team). Version
`FarmerPrivacyRules.Version` = `2026-11-28`.

- The login card says "By continuing you agree to the Privacy notice" with the link; the profile form says the same above Save.
- Consent: `FarmerProfiles.PrivacyAcceptedAt` (UTC) and `PrivacyVersion` (migration V42) are set at the first profile save and
  at a sign-in when the recorded version is older (a new farmer has no profile row until onboarding is saved).
- **Delete my account** (My profile, "Your data" card, outlined button; confirm sheet with the list of what is removed and
  kept, "This cannot be undone", and an "I understand" box): `DELETE api/Farmer/profile` (Farmer, the caller only,
  `SpicAPI/Services/FarmerAccountDeletion.cs`). In one transaction: profile, chats and messages, leaf checks, fertilizer
  runs and yield forecasts are deleted; the AI usage rows are kept with the farmer id replaced by `deleted-account` (kind
  and time only) and the number's OTP challenges are left to the existing one-day purge, because the global AI ceiling and
  the OTP send caps count them (residual fix R2: otherwise sign-up, use, delete, sign-up would reset both limits; the
  privacy notice and the deletion sheet say so); open call-backs are deleted, handled ones
  are kept (closed) for the officer, whose view shows "Farmer" with no phone once the profile is gone (since the recheck
  fix B7 the message text is cleared too); the farmer's Community discussions and replies are soft-deleted with the author name set to
  "Deleted account" and the place cleared, their attachments (rows, and the files after the commit; recheck B7) deleted,
  reactions and product memberships deleted (like counts adjusted); the SAS farmer
  record is **unlinked**, never deleted; refresh tokens are deleted; `AppRequestLogs` / `AppErrorLogs` / `AppPageViews` (recheck
  B7) rows of the user keep their numbers but lose the user id and name; finally the Identity user is deleted, so the number can sign up fresh. Leaf
  photos (`PrivateUploads/FarmerLeaf/{userId}`) and the Community photo are deleted after the commit. The app then signs out.
- `/farmer/delete-account`: public web page explaining in-app deletion and listing the same items (the Google Play
  "delete account" link).
- Known limits: other members' reply photos under a deleted farmer's discussion stay (they are theirs); a JWT already issued
  keeps working until it expires (`Jwt:ExpiryMinutes`, 480 in prod) but finds no profile or data.
- Telemetry rows now keep a farmer's `f<mobile>` user name masked (`f98xxxxxx21`), so the notice's "your phone number is
  never written to these logs" holds (`TelemetryHttp.SafeUserName`).
- `POST api/Telemetry/batch` from a Farmer token gets the anonymous batch rate, 60 batches a minute, counted per farmer
  (residual fix R3; per farmer because the web host posts every web farmer's batches from one IP). Staff are unchanged.

### Corrective doses (migration `V42_FarmerPortalHardening`)

Every active corrective is product per litre or kg of product per hectare / acre. The manganese spray (was "1-5 kg Mn per
hectare in about 200 litres", an ~8 % spray at the top) is now TNAU's **0.5 % MnSO4 spray, 5 g manganese sulphate per
litre**, with a soil row of 5-10 kg MnSO4 per hectare (TNAU Agritech, Groundnut manganese deficiency:
`https://agritech.tnau.ac.in/agriculture/plant_nutri/gnut_mangan.html`, read 2026-11-28 through the Internet Archive). TNAU's
rice page gives manganese only as kg Mn per hectare, so the Paddy Mn row is inactive and paddy gets the general rows. The
other kg-of-nutrient rows (Paddy P "15-30 kg P", Paddy B "0.5-3 kg B", Maize S and B) are inactive too; those crops get the
general product rows. Banana's mixed spray also gives grams per litre (5 g + 2 g + 2 g + 1 g). The seed class is in step,
so a fresh database gets the same values; the agronomist sign-off still applies.

### Infra (`infra/azure/main.bicep`, `deploy/azure/common.ps1`)

New optional parameters, all empty by default. Empty means the env entry and secret are not added at all, so a deploy without
them produces exactly today's apps (what-if: only the new parameters, no resource change):

| Parameter | Key Vault secret | Env (API) | Env (web) |
|---|---|---|---|
| `farmerTrustedClientKey` (secure) | `farmer-trusted-client-key` | `FarmerPortal__TrustedClientKey` | `FarmerPortal__TrustedClientKey` |
| `farmerOtpPepper` (secure) | `farmer-otp-pepper` | `FarmerPortal__OtpPepper` | |
| `smsProvider` | | `Sms__Provider` | |
| `msg91AuthKey` (secure) | `msg91-auth-key` | `Sms__Msg91__AuthKey` | |
| `msg91TemplateId` | | `Sms__Msg91__TemplateId` | |
| `msg91SenderId` | | `Sms__Msg91__SenderId` | |
| `anthropicApiKey` (secure) | `assistant-anthropic-key` | `Assistant__AnthropicApiKey` | |
| `farmerWeatherApiKey` (secure) | `farmer-weather-key` | `FarmerPortal__WeatherApiKey` | |

`Assistant__AnthropicApiKey` was not wired before: a value set by hand on the container app is wiped by the next infra deploy.
`deploy/azure/common.ps1` reads the five secrets back from Key Vault on every deploy (like the IFMS secrets), so once stored
they persist. The three plain values belong in `infra/azure/prod.parameters.json`.

### Weather key

`FarmerPortal:WeatherApiKey`: when set, the forecast uses `https://customer-api.open-meteo.com/v1/forecast` with
`&apikey=` (escaped); `FarmerPortal:WeatherUrl` still wins when set. The `OpenMeteo` HTTP client has no HTTP loggers
(`RemoveAllLoggers`), and failures log only the status code or exception type, so the key never reaches a log.

### Leaf photo root

At startup the API logs an ERROR and uses the default private root when `FarmerPortal:LeafPhotoRoot` resolves inside
`Uploads` or `wwwroot` (both served by file routes), and in Production a WARNING when the root does not exist or is not
writable (the `api-private` share is not mounted). `.dockerignore` excludes `SpicAPI/PrivateUploads/`.

### New config keys (all optional)

`FarmerPortal:RefreshExpiryDays` (30), `FarmerPortal:FertilizerDailyLimit` (50), `FarmerPortal:YieldDailyLimit` (50),
`FarmerPortal:CommunityDailyPosts` (5), `FarmerPortal:CommunityDailyReplies` (30), `FarmerPortal:CommunityDailyAttachmentMb`
(20), `FarmerPortal:WeatherApiKey` (empty = free endpoint).

### Tests and tools

- Harness: `FarmerPortalHardeningTests` (filter, pinned allow-list by reflection, UserController roles, V42 doses, weather URL,
  photo root guard, bicep wiring, caps, refresh lifetime, privacy rules and routes, telemetry masking).
- `python tools/farmer-portal-check/smoke_final.py [--group A,C] [--leaves <make_leaves folder>]` against the local API:
  Group A (staff APIs 403 for a farmer token, farmer APIs still answer, staff untouched, account-admin roles) and Group C
  (consent, refresh lifetime, every cap, one-save runs, account deletion end to end with re-sign-up). It uses throw-away
  `600xxxxxxx` numbers and deletes them through the API; `cleanup_final_local.sql` removes leftovers.
- `python tools/farmer-portal-check/walk_final.py --api-log <api console log>`: clicks every farmer page on the local web host
  and fails on any Farmer 403 in the request log or a "Farmer role refused" log line.
- `python tools/farmer-portal-check/shoot_final.py --out .superpowers/sdd/2026-11-27-farmer-portal/shots/final`.
- Re-running the Task 2-7 smoke scripts on one day now meets the daily caps for the shared test farmers: delete their
  call-backs / runs / forecasts / leaf checks first (the cleanup scripts or the SQL in the final fix report).

### Owner go-live checklist

1. Merge, then `dotnet ef migrations has-pending-model-changes --context AppDbContext` and dry-run the full chain (V34..V42 plus
   any teammate migrations) on a local copy of the prod schema (`deploy/azure/copy-db.ps1`).
2. Store the farmer secrets once (they are then read back on every deploy): pass them to the first infra deploy, for example by
   adding them to the Key Vault (`farmer-trusted-client-key`, `farmer-otp-pepper`, `msg91-auth-key`, `assistant-anthropic-key`,
   `farmer-weather-key`) before running `deploy.ps1`, and put `smsProvider` (`Msg91`, last, only when everything else is
   ready), `msg91TemplateId` and `msg91SenderId` in `infra/azure/prod.parameters.json`.
3. what-if, then the infra-only deploy (`api-private` share, env storage, API volume, the new env entries), then migrations
   V34..V42, then the API image, then the web image. Never `-Quick` before the mount exists. Check the API log for the leaf
   photo root warning.
4. Send the same `TrustedClientKey` to API and web (the bicep does). In staging confirm the web circuit passes the browser IP.
5. Confirm the first live SPIC AI answer comes from Anthropic (`claude-sonnet-5`, `FarmerEffort=low`); set an Anthropic
   workspace spend limit.
6. Open-Meteo licence: buy the commercial plan and set `farmerWeatherApiKey`, or confirm the free tier is acceptable.
7. SPIC legal reviews the privacy notice text (`/farmer/privacy`, DRAFT) and the deletion list; decide retention if not
   "until deletion"; add a contact address if wanted.
8. Agronomist signs off the correctives (including the V42 manganese change), norms and curves.
9. Google Play: the "delete account" URL is `https://<web host>/farmer/delete-account`.
10. Only then set `Sms__Provider=Msg91`.
11. Out of scope but urgent: Razorpay keys in `SpicAPI/appsettings.json`, the anonymous `seed-default-user` endpoint, a staff
    cap on `api/Library/assistant/ask`, an Admin support view for the farmer portal (M1), identity sequences for seeded
    tables before an editor exists (M5).

## Recheck fixes (2026-11-28)

The owner asked for one more check. Two fresh reviews (`.superpowers/sdd/2026-11-27-farmer-portal/recheck-backend-review.md`
B1-B8 and `recheck-ui-review.md` U1-U9) found the items below; B4 (teammate migration on `origin/Abirami`) is the owner's
merge. Harness: `FarmerPortalRecheckTests`. Smoke: `smoke_final.py --group R` (plus the B7 checks in Group C).

### Group 1: data exposure

- **B1 shared SAS collections.** One collection can hold several farmers' samples. For a Farmer caller,
  `SasController` now builds the collection detail, the consignment detail and every collection summary (name, sample
  count, sample types) from the caller's own samples only (`FarmerItemScopeAsync`), `GET api/Sas/samples/{itemId}/results`
  answers 404 unless the sample itself is the caller's, and the list search (`q=`) matches farmer names / mobiles only on
  the caller's own samples. Staff answers are unchanged.
- **B2 file routes.** `api/Community/file/*` and `api/Library/file/*` serve a Farmer token only `Uploads/Community`
  (attachments, avatars, product images) and `Uploads/Library` (covers, videos, documents): `SpicAPI/Services/FarmerFileScope.cs`,
  checked on the resolved path. Anything else (dealer KYC under `DealerRegistration`, SAS payment proofs, guest-house ID
  proofs) answers 404 like a missing file. **Owner item:** staff still read the whole `Uploads` tree through these two
  routes (pre-existing, unchanged).
- **B7 deletion.** Deleting the account now also deletes the farmer's Community attachments (on their discussions and
  replies; rows in the transaction, files after the commit), clears `UserId` / `UserName` on `AppPageViews`, and clears the
  `Message` of the kept (handled) call-backs. `FarmerPrivacyRules`, the privacy page and the "Hardening" text say so.
  Ruling: EXIF stripping of farmer Community photos is not done (see the recheck report).

### Group 2: broken flows

- **U1 farmer refresh token.** `SessionPersistence.TryRestoreAsync(store, login, http)` (Login.razor, FarmerLogin.razor):
  when the stored JWT is a **Farmer** JWT that is expired or has under a minute left and a refresh token is stored, it
  calls `api/Authentication/refresh` before showing the form; the stored refresh token is cleared only when the API refuses
  it (residual fix N3: offline / timeout / 5xx keep it). MainLayout restores a page refresh the same way, and its 5-second expiry tick refreshes a farmer session
  silently 3 minutes before expiry (`FarmerRefreshAhead`, at most once a minute, before the 2-minute warning) and tries
  once more at expiry before AutoLogout (residual fix N3: AutoLogout only after a refusal; Unreachable retries every 30 s). Ruling: Farmer role only; staff sessions behave as before (owner decides).
  Checked with `tools/farmer-portal-check/verify_recheck_session.py` against an API run with `Jwt__ExpiryMinutes=4`.
- **U2 Android camera.** `INativeCamera` (Shared) with `MauiCamera` (MAUI host, `MediaPicker.CapturePhotoAsync`,
  available on Android only) and `NoNativeCamera` (web host). On Android the leaf check's "Take a photo" / "Retake" are
  buttons that open the camera; the photo goes up as taken (the server turns it upright and re-encodes it). The Android
  manifest has the CAMERA permission, an optional `android.hardware.camera` feature and the IMAGE_CAPTURE `<queries>`
  entry. Web and iOS keep `InputFile capture="environment"`.
- **U3 SPIC AI thread loading.** A load version: only the newest thread load clears "Opening your chat...", early
  returns clear it, and New chat ends any load.
- **B3 phone spelling.** `FarmerProfiles.Phone` gets `FarmerPhone.ProfilePhone` (the 10 digits). At OTP sign-in a Farmer
  account whose `PhoneNumber` is another spelling of the verified number (`FarmerPhone.IsOtherSpelling`, for example
  "+91 98765 43210") is rewritten to the 10 digits; the unlinked SAS records that carried the old spelling are linked to
  the account first, so they keep showing up. The profile save answers 409 only for a unique violation (23505); any other
  `DbUpdateException` is logged (type and SQL state only) and answers 500.
- **U5 farmer sign-in page.** Log out, AutoLogout, the expiry dialog and a 401 send a farmer to `/farmer/login` (role read
  before the session is cleared); staff still go to `/login`. A sign-in stores `spic_last_signin_farmer` (persistent, not
  cleared on sign-out, removed by a staff sign-in), so `/` and a signed-out link go to `/farmer/login` on a farmer's
  device; a signed-out `/farmer/*` link always does.

### Group 3: minors

- **U4** Leaf check, fertilizer and harvest forecast `SubmitAsync` return at once while a submit is running (a double
  tap no longer costs two checks or saves two rows).
- **U6** The phone / tablet Menu drawer (`MobileSidebar`, opened by the tablet rail's Menu button) lists the farmer tools
  for the Farmer role, as the desktop menu does, plus **My call-back requests** (`MobileSidebar.FarmerMenu`).
- **U7** SPIC AI: deleting a chat after the page was left (Android back with the confirm open) does nothing instead of
  reading a disposed token (`LoadToken` / `_disposed`, as on the leaf-check history).
- **U8** The sign-in phone box takes 20 characters, so a pasted "+91 98765 43210" or "0091 98765 43210" is not cut.
- **U9** Fertilizer, harvest and leaf-check history: a load version, so a stale detail load never ends the list's loading
  state or leaves its error behind.
- **B5 weather data** A forecast without any rain amount or chance is `Unavailable`; "A dry week ahead" needs the rain
  amount and chance of every day, and "Good days for field work" needs the rain, chance and wind of both days. Warnings
  still use the values that are there. The harness check that pinned "missing values read as dry / calm" was changed on
  purpose.
- **B6 weather abuse** One farmer may cause `FarmerWeatherRules.FetchesPerFarmerPerHour` (10) uncached Open-Meteo fetches
  an hour (then "weather unavailable" for a new point, nothing cached, cached points still answer). The forecast cache is
  the service's own `MemoryCache` with `SizeLimit` = `CacheEntryLimit` (20,000 entries, size 1 each); the app-wide
  `IMemoryCache` is untouched (its other users set no entry size).
- **B8 trends** `CropFarmersAsync` counts farmer profiles in SQL (one row per district and stored crop list with a count,
  `TrendCropGroup`); only the profiles of SAS-linked farmers with samples in the window are read one by one, so a person
  with a profile and a SAS record is still counted once. The crop card is unchanged (harness: the grouped path gives the
  same card as the old one on 400 generated farmers).

Tools: `smoke_final.py --group R` (B1, B2, B3; Group C has the B7 checks), `verify_recheck_session.py` (U1 / U5, needs
`Jwt__ExpiryMinutes=4` on the local API), `shoot_recheck.py` (screenshots), `reset_smoke_day_local.sql` (resets the shared
test farmers' daily allowances and OTP rows so the Task 1-7 smoke scripts can run again on one day; local DB only).

Left for the owner: staff still read the whole `Uploads` tree through `Community/file` and `Library/file` (B2 ruling);
staff sessions keep the old refresh behaviour (U1 ruling); the Android camera path is built but not tried on a device;
B4 (teammate migration) is the owner's merge.

### Recheck residual fix (after the re-review)

- **N1 Android 7-12L camera.** MAUI's capture also needs StorageWrite below Android 13. The manifest declares
  `WRITE_EXTERNAL_STORAGE` and `READ_EXTERNAL_STORAGE` with `android:maxSdkVersion="32"`, and `MauiCamera` asks for it
  (below API 33 only) before the capture. A refused camera, a refused storage permission and any other failure each get
  their own message (a `PermissionException` after both were granted is "We could not open the camera").
- **M1 capture size.** The capture asks MediaPicker for at most 2048 px, JPEG quality 85, turned upright, without EXIF /
  GPS (`MaximumWidth` / `MaximumHeight` / `CompressionQuality` / `RotateImage` / `PreserveMetaData`, MAUI 10.0.110).
- **N2 "Keep me signed in".** The sign-in records `spic_remembered` ("1" in both tiers when ticked, "0" in the session
  tier when not; cleared with the session). A refreshed farmer session (silent refresh, cold start, the expiry dialog,
  the 401 handler) is written to persistent storage (localStorage on the web) only when the sign-in was ticked, so a farmer
  who unticked it never gets a token or refresh token in localStorage and a new browser session restores nothing. Staff
  refreshes are stored as before.
- **N3 transient failures.** `SessionPersistence.TryRefreshAsync` returns `Refreshed` / `Refused` (400 / 401 / 403 from
  `api/Authentication/refresh`, or no refresh token) / `Unreachable` (offline, timeout, 5xx, any other failure). Only
  `Refused` forgets the refresh token or signs a farmer out. Unreachable: the cold start shows the sign-in form and keeps
  the stored session (the next start retries); the layout keeps the farmer in the app past expiry and retries every 30 s
  (`FarmerRetryAfterUnreachable`); the expiry dialog no longer leaves a farmer's page at expiry (`LeaveOnExpiry`), and its
  Continue signs out only on a refusal; the 401 handler keeps a farmer's session when its own refresh call could not
  reach the API. Staff behaviour is unchanged.
- **M4 timeout.** Every farmer refresh has its own 10 s timeout (`ColdStartRefreshTimeout`), counted as Unreachable.
- Tools: `tools/farmer-portal-check/flaky_proxy.py` (local proxy that can make the refresh call answer 503 or drop the
  connection) and `verify_recheck_session.py --residual` (N2 / N3 in the browser, web host with
  `--ApiBaseUrl=http://127.0.0.1:5121/`).
