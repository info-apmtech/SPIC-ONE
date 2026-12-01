# Farmer username/password sign-up and in-card mobile sign-in — design

Date: 2026-12-01. Builds on the Farmer Portal (docs/farmer-portal.md).

## Why

The MSG91 DLT template for the OTP SMS is not approved yet, so on live no farmer can get in (OTP answers 503).
The owner also wants username/password as a permanent second way in, next to mobile + OTP.
Separately, farmers should not be sent to a separate `/farmer/login` page: everything happens on the one login page.

## Goals

- A farmer can create an account with username + password from the login page and sign in with it on the
  normal Username/Password form.
- The mobile + OTP sign-in runs inside the login card (no page change).
- The mobile-code option only shows when the server can really send SMS, so live shows only username/password
  until MSG91 is set; it appears by itself afterwards.

## Non-goals

- Staff login behaviour, look and flow stay exactly as they are (no lockout change for staff, no new tab).
- Letting existing OTP farmers set a password, password reset for farmers, and verifying the mobile number from
  the profile page — later, once SMS works.
- No database migration.

## Anti-goals (a failure even if it works)

- A farmer seeing another farmer's SAS soil reports because they typed that farmer's number or chose a mobile
  number as username.
- Public sign-up becoming a bot / password-guessing hole.

## Approaches

- **A. One card that swaps in place (chosen by the owner).** The staff card stays the default. Below it the farmer
  bar offers "Sign in with mobile code" and "New farmer? Create account"; each swaps the card body, with "Back" to
  return. Password farmers use the normal form.
- B. Staff / Farmer tabs on the card. Clearer for farmers but changes every staff user's screen and duplicates the
  password form. Not chosen.
- C. Keep a separate sign-up page. The owner asked for everything on the login page. Not chosen.

## Design

### Login page (web and app — shared `Login.razor` / `LoginCard.razor`)

- The card has three modes: **sign in** (today's form, default), **mobile code** (mobile number → 6-digit code,
  the current OTP steps moved into a component), **create farmer account**.
- The green farmer bar under the card and the "Farmer sign in" button in the web top bar switch the card to
  mobile code when SMS is available, otherwise to create account; the bar also has "New farmer? Create account".
- `/farmer/login` stays as a route but only redirects to `/login?mode=mobile`, so old links, session-expiry
  redirects and the app's "last sign-in was a farmer" start page keep working. If mobile code is not available
  the page falls back to the sign-in form with a one-line note "Farmers: sign in with your username and password."
- After sign-up the farmer is signed in straight away and goes to onboarding, exactly like a new OTP farmer
  (name and farm are asked there, not on the sign-up form).

### Sign-up form

Fields: username, password, confirm password, mobile number (+91, required), "Keep me signed in", privacy notice
line (same as today's OTP screen).

Rules (enforced by the API, mirrored in the form):
- Username: 4–30 characters, letters, digits, `.` and `_`, must contain at least one letter, unique
  (case-insensitive). Usernames of the OTP pattern `f` + 10 digits are reserved.
- Password: at least 8 characters (the existing Identity rule), confirm must match.
- Mobile: valid 10-digit Indian number (same `FarmerPhone` rules). A staff/dealer number is refused (409, same
  message as OTP). A number that already belongs to a farmer account is refused with "This number already has a
  farmer account. Sign in with your username, or with the mobile code."
- The number is stored **unverified** (`PhoneNumberConfirmed = false`). Field staff still see it on call-backs,
  marked "not verified".

### API

- `POST api/FarmerAuth/signup { userName, password, phone }` → 200 normal login response + `profileComplete:false`,
  `isNewUser:true`; 400 rule failures (field + message); 409 staff number / taken number / taken username;
  429 too many sign-ups. Creates `UserInfo` with Role = Farmer, CreatedBy = "FarmerSignup", legacy plaintext
  `Password` column left empty.
- `GET api/FarmerAuth/options` → `{ mobileCodeAvailable }` (false in Production while `Sms:Provider = Log`).
- Both sit on `FarmerAuthController` (class-level `[AllowAnonymous]` + `[FarmerAccess]`); the harness pin test of
  the farmer allow-list is updated.
- Sign-up limits: per client IP (same trusted-IP rule as OTP) 5 per hour and all sign-ups 200 per hour, both
  configurable (`FarmerPortal:SignupPerIpHourlyCap`, `FarmerPortal:SignupGlobalHourlyCap`). Kept in memory
  (ASP.NET rate limiter) — no migration; a replica restart resetting the counters is acceptable.
- Login (`api/Authentication/login`): for **Farmer-role users only**, wrong passwords count towards the Identity
  lockout (5 tries, 15 minutes); a locked farmer gets "Too many wrong attempts. Try again in 15 minutes."
  Staff keep `lockoutOnFailure: false`.

### Soil-record matching (the anti-goal)

- `FarmerFertilizerController` and `FarmerAssistantContextLoader` match SAS records by username or phone. For
  accounts created by `FarmerSignup` the phone is only used when `PhoneNumberConfirmed` is true; the username match
  is harmless because sign-up usernames cannot be a mobile number. Legacy and OTP farmers are unchanged.
- No SAS record is linked (`SasFarmers.UserId`) at password sign-up.
- When SMS works and the same number signs in by OTP, the existing OTP code finds that account by phone, confirms
  the number and links SAS records — the phone owner proves ownership. (If someone signed up with another
  person's number, the real owner gets that account; acceptable.)

## Testing

- Regression harness: sign-up rules (username/phone/password), reserved usernames, staff-number refusal,
  per-IP/global limits, farmer lockout and staff no-lockout, unverified-phone not matching SAS, options endpoint,
  allow-list pin.
- Local only (spicone_dev, never live data): sign up, land on onboarding, sign out, sign in with password, wrong
  password ×5 lockout, mobile-code mode in Development (`Log` provider), `/farmer/login` redirect, desktop sizes
  checked after the login layout fix (1280×720 to 1920×1080) and phone layout.

## Left to the builder

Exact copy text, icons and spacing inside the card, component split, and test names.
