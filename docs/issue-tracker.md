# Issue Tracker

## Who can do what

| Who | Raise | See | Change status |
|---|---|---|---|
| Anyone on the login page (`/report-issue`) | Yes, with captcha and SMS code | Reference number only | No |
| Admin | Yes (`/IssueTracker`) | Own issues | No |
| SuperAdmin | Yes | All issues | Yes |
| Other staff | Only if their designation has the **IssueTracker** page | Own issues | No |
| Farmer accounts | No (signed in) | - | - |

Statuses: Open, In progress, Completed. Each change can carry a remark, which the raiser sees.

A report has a module name, a description (up to 2,000 characters) and up to 3 PNG, JPEG or WebP
screenshots of 2 MB each. The reference number is `ISS-000123`.

## Public form protection (checked by the API)

- A captcha (self-hosted, one try each, 5 minutes) is needed before a code is sent.
- The SMS code follows the farmer sign-in limits (`FarmerOtpRules`): 6 digits, 5 minutes, 5 tries,
  30 s between codes, 5 an hour and 10 a day per number, plus per-IP and overall hourly caps.
- The issue is saved only with a correct, unused code.

## Before deploying

1. Apply the migration `V58_IssueTracker` (five new tables, nothing else changes):
   run `deploy/azure/migrate.ps1` as for earlier releases.
2. SMS must be a real provider (`Sms:Provider`), or the public form answers 503 in Production.
   With MSG91 the code goes out on the existing OTP template: check its wording suits this use.
3. Set `FarmerPortal:TrustedClientKey` to the same value on the web app and the API if it is not
   set already. Without it every web visitor shares the web server's IP, so the per-IP cap
   (20 codes an hour) applies to all of them together.
4. Screenshots are stored in `PrivateUploads/IssueTracker` under the API's content root. In Azure that
   is the existing private share; make sure it is mounted and backed up.

Optional settings: `IssueTracker:OtpPerIpHourlyCap` (20), `IssueTracker:OtpGlobalHourlyCap` (500).

## Not included

- No SMS, email or in-app alert when an issue is raised or updated.
- A person who raised an issue before login cannot look up its status online.
