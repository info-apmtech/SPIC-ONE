# Notification Service Plan 4: Module Moves Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the foundation's five deferred items, then route every existing sender in SPIC ONE through `SPIC.Notifications` behind a per-module switch that defaults to OFF, without changing what any user receives.

**Architecture:** Part A hardens the library (recipient lookup rules, per-channel dispatch lanes, attachment clean-up, "nothing was sent" failures, Meta error codes). Part B adds one switch per module under `Notifications:Modules:<Name>`; each module keeps its own business logic (who, which template, when) and its old sending code, and only the last step (the actual send) branches: old sender when the switch is off, `INotificationService` when it is on.

**Tech Stack:** .NET 10, EF Core 10 + Npgsql (PostgreSQL 17), MailKit, console test app `SPIC.RegressionHarness` (`Check.That` / `Check.Equal`, no test framework).

**Spec:** `docs/superpowers/specs/2026-12-12-notification-service-design.md` (sections 5.5, 5.9, 5.11, 5.12). Guide to keep current: `docs/notification-service.md`.

**This is plan 4 of 4.** Base: `claude/exciting-bohr-c25773` at 48a0e012 (plans 1 to 3). Branch: `claude/youthful-chebyshev-5142be`.

## Global Constraints

- Nothing is pushed, merged or deployed. No other branch is touched. Commit only by explicit path (`git add <path> ...`), never `git add -A` / `git add .` / `git commit -a`.
- Tests run only against the local database: `SPIC_TEST_PG="Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=1234"`. The connection strings and credentials in `SpicAPI/appsettings*.json` point at LIVE servers: never start the API with them, never print their values, never read them into a test.
- No real provider delivery in any test: every channel and every legacy sender is faked.
- Full test run: `dotnet run --project SPIC.RegressionHarness` with `SPIC_TEST_PG` set. The baseline is **exactly 9 old failures** (CorporateAdmin grant, IfmsAutomation grant, three open-route pairs for SalesAudit / ExtensionRequests / FarmDashboard, GpsSettings last member) and **0 SKIP** lines. A task is not done if it adds a failure or a SKIP.
- Every PostgreSQL test leaves no rows behind: use a rolled-back transaction, or tag rows with a unique `SourceModule = "test-" + Guid` and delete them in `Dispose`. After a run all `Notification*` tables in `spicone_dev` are empty.
- With the default configuration (every `Notifications:Modules:*` switch absent or `false`) each module's old code path runs unchanged. The old code is not deleted in this plan.
- The new path must produce the same recipient, the same subject or template (name, language, parameters) and the same body as the old path. Where the new path cannot represent a message exactly (subject longer than 200 characters, attachments over `Notifications:MaxAttachmentBytes`, a request `EnqueueAsync` rejects with `ArgumentException`), the module sends that one message by the old path and logs one warning (no addresses, no numbers).
- Owner decisions that bind every task: retries are `Notifications:MaxRetries` = 5 then status `NotSent`; SMS, WhatsApp and sensitive messages are never resent automatically after an unclear provider answer (status `Unknown`); OTP goes only through `SendNowAsync` and no OTP code, password or token is ever stored in a notification row; full phone numbers and device tokens are never logged.
- Do not introduce a new recipient fallback (for example to the Identity phone number). Where two modules read different sources today, each keeps its own.
- `SPIC.WhatsApp` library internals are left alone unless a task says "additive change".
- No migration is expected. If one becomes necessary it must be additive, named `V47_<Name>` (V45 is reserved by an unmerged branch), generated with `--context AppDbContext`, and dry-run on `spicone_dev` only.
- Harness suites are registered by adding an `XxxTests.Run()` line to `SPIC.RegressionHarness/Program.cs`, next to the other notification suites.

## Survey: every sender that exists today

| # | Module | Send call | Channel | Recipient today | Subject / template and body | Failure handling today | Moved by |
|---|---|---|---|---|---|---|---|
| 1 | Farmer Portal OTP | `SpicAPI/Controllers/FarmerAuthController.cs:165` `_sms.SendOtpAsync(phone, code, RequestAborted)` | SMS (`ISmsSender`: Log / Msg91 / ApmGateway) | request `dto.Phone` through `FarmerPhone.Normalise` (10 digits, `^[6-9][0-9]{9}$`) | Msg91 DLT flow template `Sms:Msg91:TemplateId`, variable `otp`; APM gateway makes its own code and text | challenge row committed first; `!Success` gives 502; no retry. Gates before the send: Production with a non-real sender 503; 30 s cooldown; 5/hour and 10/day per number; per-IP and global hourly caps (429 + `Retry-After`); staff and dealer numbers 409 | Task 10 |
| 2 | Guest House | `SpicAPI/Services/GuestHouseWhatsAppNotifier.cs:178` in `SendOnceAsync` | WhatsApp template (`IWhatsAppService`) | first guest by Id: `GuestHouseBookingGuest.PhoneNumber`, raw, normalised by `WhatsAppService.NormalizePhoneNumber(raw, WhatsApp:DefaultCountryCode)` | `room_booking_confirmation` ({{1}} guest name, {{2}} check-in `dd-MM-yyyy`); `room_cancellation_tirupathi` / `room_cancellation_tnagar` ({{1}} booking reference); `checkout_room` ({{1}} guest name); language from `GuestHouseWhatsApp:*:LanguageCode` (required); parameters whitespace-collapsed, max 100 chars | never throws; once-only by unique `(GuestHouseBookingId, NotificationType)` in `GuestHouseWhatsAppNotifications`; a Failed row is re-claimed when the event fires again; no automatic retry | Task 8 |
| 3 | Welfare | `SpicAPI/Services/WelfareWhatsAppNotifier.cs:395` in `SendOnceAsync` | WhatsApp template | dealer: `DealerRegistration.WhatsAppNumber`; staff (RM by region, SMM by state, holders of `SDWA` / `SDWAAdmin`): `EmployeeInformation.OfficialPhoneNumber` only; all through `WhatsAppService.NormalizePhoneNumber`, de-duplicated by normalised number | `welfare_scheme_submitted`, `welfare_pending_rm`, `welfare_pending_smm`, `welfare_pending_hod_mdcs`, `welfare_scheme_approved_sdwa_admin`, `welfare_scheme_approved`, `welfare_scheme_rejected` with the parameters in `WelfareWhatsAppOptions`; language required | never throws; each recipient isolated; once-only by unique `(WelfareApplicationId, NotificationType, CycleNo, Recipient)`; Failed re-claimed on a repeat event; no automatic retry | Task 9 |
| 4 | Contact Us | `SpicAPI/Controllers/ContactUsController.cs:66` `_mail.SendAsync(...)` | Email (`ContactUsMailService`, MailKit) | config list `Alerts:Email:To`, all on one message; Reply-To = the enquirer's address and name | subject `Contact Us Enquiry - {EnquiryType} - {Subject}`; inline HTML, values HTML-escaped | missing Host or To throws; any failure gives 500 to the caller; no retry | Task 6 |
| 5 | Stock Reconciliation report | `SpicAPI/Controllers/StockReconciliationController.cs:483` (`SendReportAsync`) | Email + `.xlsx` (`IContactUsMailService.SendWithAttachmentAsync`) | user-typed `to` and `cc`, split on `; , \r \n`, all on one message | subject typed, else `State-wise Global Stock Reconciliation - {dd-MM-yyyy}`; HTML body `BuildEmailBody`; one workbook | `SendReportAsync` returns `Sent=false` + message; `send-email` 502 | Task 6 |
| 6 | Stock Reconciliation daily mail | `StockReconciliationController.cs:364` | Email + `.xlsx` | as #5 | subject typed, else `Urea & GFL Stock - {dd-MM-yyyy}`; HTML `BuildCombinedHtmlBody` | 502 with the error text | Task 6 |
| 7 | Compliance (user actions) | `SpicAPI/Services/Compliance/ComplianceNotifier.cs:76` `mail.TrySendAsync` inside `Task.Run` | Email (`ComplianceMailService`) + in-app rows | `ComplianceWorkflow.Recipients` (stage approvers or creator, plus watchers, minus the actor); address = `AspNetUsers.Email` only, trimmed, de-duplicated ignoring case; one message per address | subject `SPIC ONE Compliance: {title} — {docType}`; HTML `<p>{message}</p><p>Open SPIC ONE…</p>` | never throws; fire-and-forget; no retry; only when `Compliance:EmailEnabled` is exactly `true` (absent today, so off) | Task 7 |
| 8 | Compliance expiry job | `ComplianceExpiryService.cs:116` (calls #7) | Email | as #7 | as #7 | as #7; job runs only when `Compliance:ExpiryJobEnabled` is `true` | Task 7 |
| 9 | IFMS run summary, relay notices, test email | `SPIC.Ifms.Automation` `EmailAlertSink`, `WhatsAppAlertSink` | Email (own SMTP, DB settings), WhatsApp (generic HTTP gateway, off) | `IfmsAlertSettings` row or `Alerts:Email:*`; `Alerts:WhatsApp:Recipients` | `[IFMS OK/PARTIAL/FAILED] …` HTML summary with report attachments; `[IFMS ACTION]` notices | sink errors caught per sink by `AlertDispatcher`; no retry | **Not moved** (spec section 2 non-goals) |
| 10 | IFMS push hook | `SPIC.Ifms.Automation` `PushAlertSink` posts to `api/IfmsAutomation/notify` | none today (the endpoint does nothing) | nobody | title and body of the summary / notice / CAPTCHA wait | errors caught per sink | Task 11 |
| 11 | IFMS OTP forwarding | relay app to `api/IfmsAutomation/sms` | inbound only | n/a | n/a | n/a | **Not moved** (not a send) |
| 12 | Report `send-mail` stubs | `StockReportController`, `StockDetailsController`, `ProductWiseStockAvailabilityController`, `PendingAckController`, `AgeingReportController` (501), `AckCycleController` (204) | none | n/a | n/a | n/a | **Not moved** (nothing to move) |

Help Desk, Publicity, SAS / Lab, Community, Farmer Connect and password reset send nothing today (Publicity writes in-app rows only). They are not touched: the spec's "adds push" for Publicity and Compliance would be a new delivery and is outside "without changing what any user receives".

## Planner's rulings (each with its cost if wrong)

1. **Modules pass the addresses and numbers their own code resolves today**, except Compliance, which passes user ids with the lookup rule "Identity email only". Cost: Welfare and Guest House rows have no `TargetUserId`.
2. **Phone numbers of Guest House and Welfare are normalised by the WhatsApp library's rule, not the notification library's Indian-only rule** (request option `PhoneFormat = International`). Cost if wrong: none for Indian numbers; without it a foreign guest's number would be dropped.
3. **A message for several addresses stays one email** (request option `EmailAsOneMessage`): Contact Us and Stock Reconciliation send one message with all To and Cc addresses today. Cost: the admin list shows only the first address in the Recipient column (the rest are in the payload).
4. **Contact Us, Stock Reconciliation and Compliance get no `SourceKey`**: they have no once-only rule today, so every call sends, as now. Cost: no idempotency for them.
5. **Attachment bytes are emptied on every final status** (Sent, Failed, NotSent, Skipped, Expired, Unknown). An administrator's Resend of a row whose attachment was emptied is refused (`400`, "The attachment is no longer stored. Send it again from the module."); a repeat enqueue of the same `SourceKey` stores the new request's bytes again. Cost: a failed email with an attachment cannot be resent from the admin screen.
6. **Meta codes**, from Meta's error-code page read on 2026-12-14: retryable = 130429, 131056, 131000, 133004, 131016, 2, 4, 80007. **131048 is removed** (Meta gives no retry advice: it is a quality restriction) and becomes Failed. 131049 stays Failed (Meta says wait at least 24 hours; our retry schedule is faster). Cost: a 131048 row needs a person to resend.
7. **"Nothing was sent" is only**: the HTTP connection never opened (`HttpRequestException.HttpRequestError` is `NameResolutionError`, `ConnectionError` or `SecureConnectionError`), or the sender / service could not be created. Timeouts and everything else stay `Unknown`. Cost: fewer automatic retries than possible.
8. **The switch is one boolean per module**: `Notifications:Modules:GuestHouse`, `:Welfare`, `:Compliance`, `:ContactUs`, `:StockReconciliation`, `:FarmerOtp` (API) and `Notifications:Modules:Ifms` (in `SPIC.Ifms.Automation`'s own configuration, since it is a separate process). Read on every send, so an environment variable change plus restart switches a module.
9. **IFMS**: only the push hook moves (spec 5.12). Switching it on creates push messages that do not exist today; that is its purpose and needs the push channels to be live first.
10. **Per-channel dispatch** is one lane per channel kind inside the existing hosted service; no new hosted service and no new setting.

## Review Focus

1. A guest phone number that is not a 10-digit Indian number (foreign guest, 8 to 15 digits): the new path must hand Meta the same digits as the old path. Pinned in Task 1 and Task 8.
2. An email subject longer than 200 characters (Contact Us and Stock Reconciliation subjects are typed by a person): the message must still arrive unchanged, by the old path. Pinned in Task 6 and Task 7.
3. A switch turned on and later off again: the old path must not send what the new path already sent (and the reverse). Pinned in Task 8 and Task 9.
4. The notification tables missing or the database briefly failing while the switch is OFF: the old path must still send (the cross-check is fail-open and is the only new code on the old path). Pinned in Task 8 and Task 9.
5. A WhatsApp or SMS send stuck for its full timeout while emails are due: emails must go out within one poll. Pinned in Task 2.

## File Structure

| File | Responsibility |
|---|---|
| `SPIC.Notifications/Recipients/INotificationContactResolver.cs`, `NotificationContactResolver.cs` (new) | user id to email / phone, by rule |
| `SPIC.Notifications/Abstractions/INotificationService.cs` | request gains `ContactRule`, `PhoneFormat`, `EmailAsOneMessage` |
| `SPIC.Notifications/Dispatch/NotificationDispatcher.cs`, `INotificationQueue.cs`, `PostgresNotificationQueue.cs` | per-channel lanes |
| `SPIC.Notifications/Channels/Sms/SmsChannel.cs`, `Channels/WhatsApp/WhatsAppChannel.cs` | not-attempted failures, Meta codes |
| `SPIC.Notifications/Modules/NotificationModules.cs` (new) | module names and the switch reader |
| `SpicAPI/Notifications/Modules/*.cs` (new) | one small class per module that builds the `NotificationRequest` for that module |
| `SpicAPI/Services/GuestHouseWhatsAppNotifier.cs`, `WelfareWhatsAppNotifier.cs`, `Services/Compliance/ComplianceNotifier.cs`, `Controllers/ContactUsController.cs`, `StockReconciliationController.cs`, `FarmerAuthController.cs` | the branch on the switch |
| `SPIC.Ifms.Automation/Alerts/PushAlertSink.cs` (path as found) | post to the outside door when switched on |
| `SPIC.RegressionHarness/Notification*Tests.cs`, `ModuleMove*Tests.cs` (new) | tests |

---

### Task 1: Recipient lookup rules and PostgreSQL tests (A1)

**Files:**
- Create: `SPIC.Notifications/Recipients/INotificationContactResolver.cs`, `SPIC.Notifications/Recipients/NotificationContactResolver.cs`
- Modify: `SPIC.Notifications/Abstractions/INotificationService.cs`, `SPIC.Notifications/NotificationService.cs`, `SPIC.Notifications/NotificationServiceExtensions.cs`, `SPIC.Notifications/Channels/WhatsApp/WhatsAppChannel.cs` (number length check only)
- Test: `SPIC.RegressionHarness/NotificationRecipientPostgresTests.cs` (new), `SPIC.RegressionHarness/NotificationEnqueueTests.cs`, `SPIC.RegressionHarness/Program.cs`

**Interfaces:**
- Produces:
  ```csharp
  public enum NotificationEmailSource { IdentityThenEmployee = 0, IdentityOnly = 1 }
  public enum NotificationPhoneSource { OfficialThenIdentity = 0, OfficialOnly = 1 }
  public sealed record NotificationContactRule(NotificationEmailSource Email, NotificationPhoneSource Phone)
  { public static readonly NotificationContactRule Default = new(NotificationEmailSource.IdentityThenEmployee, NotificationPhoneSource.OfficialThenIdentity); }
  public enum NotificationPhoneFormat { Indian = 0, International = 1 }
  // on NotificationRequest:
  public NotificationContactRule ContactRule { get; set; } = NotificationContactRule.Default;
  public NotificationPhoneFormat PhoneFormat { get; set; } = NotificationPhoneFormat.Indian;

  public sealed record NotificationContact(string? Email, string? Phone);
  public interface INotificationContactResolver
  {
      Task<IReadOnlyDictionary<string, NotificationContact>> ResolveAsync(
          IReadOnlyCollection<string> userIds, NotificationContactRule rule, NotificationPhoneFormat format, AppDbContext db, CancellationToken ct);
  }
  ```
- `NotificationService` uses the resolver instead of its private `LoadContactsAsync` (delete that method). The defaults keep today's library behaviour exactly, so every existing test stays green.

- [ ] **Step 1: Write failing tests** in `NotificationRecipientPostgresTests` (SKIP line and return when `SPIC_TEST_PG` is blank, as `NotificationQueuePostgresTests` does). Every test seeds its users, employee rows, logins, designations, dealer and compliance settings inside one transaction and rolls it back. Tests:
  - `Pg_Contact_Default_IdentityEmailWinsThenEmployeeEmail` and `Pg_Contact_Default_OfficialPhoneWinsThenIdentityPhone`: today's library behaviour, on PostgreSQL.
  - `Pg_Contact_IdentityOnly_NoEmployeeEmailFallback`: user with empty `Users.Email` and a filled `EmployeeInformation.Email` gets `Email == null`.
  - `Pg_Contact_OfficialOnly_NoIdentityPhoneFallback`: user with empty `OfficialPhoneNumber` and a filled `Users.PhoneNumber` gets `Phone == null`.
  - `Pg_Contact_UsesNewestActiveLogin`: two logins, the higher `Id` active one decides the employee row; an inactive newest login is ignored.
  - `Pg_Audience_RoleHqPermission`: the real `NotificationAudienceResolver` for role, HQ (`HeadquartersId` and `HeadquartersIds`), permission, role AND HQ, inactive user excluded.
  - `Pg_Parity_ComplianceEmails`: for seeded users, the set from `ContactRule.Email = IdentityOnly` equals what `ComplianceNotifier`'s own address query returns for the same ids (call the module's query code; if it is private, extract it to an `internal static` method without changing it).
  - `Pg_Parity_WelfareStaffPhones`: for seeded RM, SMM and SDWA users, `OfficialOnly` + `International` equals the numbers `WelfareWhatsAppNotifier`'s own recipient resolution yields (same extraction rule).
  - `PhoneFormat_International_MatchesWhatsAppLibrary` (no database): for `"9876543210"`, `"+91 98765 43210"`, `"09876543210"`, `"00447911123456"`, `"+1 415 555 2671"`, `"12345678"`, `"1234567"`, `""`, the row's `Recipient` for a listed number with `PhoneFormat.International` equals `WhatsAppService.NormalizePhoneNumber(raw, "91")`, and no row when that returns null.
  - `PhoneFormat_Indian_Unchanged`: the existing `PhoneNumbers_Normalize_Table` expectations still hold for the default.
- [ ] **Step 2: Run** `dotnet run --project SPIC.RegressionHarness` with `SPIC_TEST_PG` set. Expected: the new tests FAIL (types missing: build error counts as the failing state).
- [ ] **Step 3: Implement.** `NotificationContactResolver` holds the moved queries; `IdentityOnly` and `OfficialOnly` skip the fallback. `International` normalises listed numbers and looked-up phones with `WhatsAppService.NormalizePhoneNumber(raw, <WhatsApp:DefaultCountryCode from IOptionsMonitor<WhatsAppOptions>>)` (the method is public static; no change to `SPIC.WhatsApp`). `WhatsAppChannel.IsPlausibleNumber` accepts 8 to 15 digits (was 10 to 15) so it agrees with the library. Register the resolver scoped.
- [ ] **Step 4: Record the differences.** In the task report, list every place where today's modules read a different source, login row, active filter or normalisation from each other or from the library default (at least: Welfare staff phone, Compliance email, dealer number, Guest House guest number, Farmer OTP phone, Contact Us and Stock Reconciliation addresses). This list goes into the owner's final report verbatim.
- [ ] **Step 5: Run the full harness.** Expected: 9 baseline failures, 0 SKIP.
- [ ] **Step 6: Commit**
  ```bash
  git add SPIC.Notifications/Recipients SPIC.Notifications/Abstractions/INotificationService.cs SPIC.Notifications/NotificationService.cs SPIC.Notifications/NotificationServiceExtensions.cs SPIC.Notifications/Channels/WhatsApp/WhatsAppChannel.cs SPIC.RegressionHarness/NotificationRecipientPostgresTests.cs SPIC.RegressionHarness/NotificationEnqueueTests.cs SPIC.RegressionHarness/Program.cs
  git commit -m "feat(notifications): recipient lookup rules and PostgreSQL tests"
  ```
  (add any module file touched only by an `internal static` extraction, by path).

### Task 2: Per-channel dispatch lanes (A2)

**Files:**
- Modify: `SPIC.Notifications/Dispatch/NotificationDispatcher.cs`, `INotificationQueue.cs`, `PostgresNotificationQueue.cs`, `NotificationSignal.cs` (only if needed)
- Test: `SPIC.RegressionHarness/NotificationDispatchTests.cs` (its `InMemoryQueue` fake gains the new methods), `NotificationQueuePostgresTests.cs`

**Interfaces:**
- Produces, on `INotificationQueue`:
  ```csharp
  Task<IReadOnlyList<NotificationChannelKind>> DueKindsAsync(CancellationToken ct);
  Task<IReadOnlyList<NotificationClaim>> ClaimKindAsync(NotificationChannelKind kind, int limit, TimeSpan lockFor, CancellationToken ct);
  ```
  `ClaimBatchAsync` stays (existing tests use it).
- Behaviour: the hosted service keeps one coordinator loop (stale-lock sweep, `DueKindsAsync`, failure back-off, signal / poll wait, all as today). For each due kind it makes sure that kind's lane is running. A lane claims up to `PerChannelConcurrency - inFlight` rows (never more than `BatchSize` in one claim) for its kind only, starts each send, and claims again whenever a send finishes; it ends when nothing is due and nothing is in flight. The coordinator never awaits a lane. Shutdown keeps today's rule: Email and push sends are cut off, SMS / WhatsApp / sensitive sends in flight are awaited.

- [ ] **Step 1: Write failing tests** in `NotificationDispatchTests`:
  - `Lanes_SlowWhatsAppDoesNotDelayEmail`: WhatsApp channel that blocks until released, Email channel that returns at once; enqueue 1 WhatsApp row, start the dispatcher, then enqueue an Email row and signal: the Email row is `Sent` while the WhatsApp send is still blocked.
  - `Lanes_SlowRowDoesNotBlockItsOwnChannelBeyondConcurrency`: `PerChannelConcurrency = 2`, one blocked Email send and three quick ones: the three quick ones finish while the first is blocked.
  - `Lanes_NeverExceedPerChannelConcurrency`: 10 rows of one kind, `PerChannelConcurrency = 3`: the fake channel's highest simultaneous count is 3.
  - `Lanes_QueueFailureBacksOffAndRecovers`: the existing failing-queue test still passes with `DueKindsAsync` throwing; a `ClaimKindAsync` failure in one lane does not stop another lane and is logged once per streak.
  - `Lanes_ShutdownAwaitsSmsButCutsEmail`: the existing shutdown expectations, with lanes.
  - In `NotificationQueuePostgresTests`: `Pg_ClaimKind_OnlyThatKindAndHonoursLimit`, `Pg_ClaimKind_TwoConnectionsNeverShareARow` (two connections claim the same kind at once: the id sets are disjoint), `Pg_DueKinds_OrderAndOnlyDue`.
- [ ] **Step 2: Run** the harness. Expected: new tests FAIL.
- [ ] **Step 3: Implement** the two queue methods (reuse `DueKindsSql` / `ClaimSql`) and the lanes. No new option. Keep the `BackoffWait` and `SendTimeout` test hooks.
- [ ] **Step 4: Run** the full harness. Expected: 9 baseline failures, 0 SKIP.
- [ ] **Step 5: Commit** (`git add` the four library files and two test files by path) with message `feat(notifications): per-channel dispatch lanes`.

### Task 3: Empty attachment bytes on every final status (A3)

**Files:**
- Modify: `SPIC.Notifications/Dispatch/PostgresNotificationQueue.cs`, `SPIC.Notifications/NotificationService.cs` (requeue path), `SPIC.Notifications/Channels/WhatsApp/WhatsAppReceiptHandler.cs` only if it can finalise a row with attachments (it cannot today: say so in the report and leave it), `SpicAPI/Notifications/NotificationAdminService.cs`
- Test: `SPIC.RegressionHarness/NotificationQueuePostgresTests.cs`, `NotificationAdminPostgresTests.cs`, `NotificationDispatchTests.cs` (`InMemoryQueue` mirrors the rule), `NotificationEnqueueTests.cs`

**Interfaces:**
- Final statuses: `Sent, Delivered, Read, Failed, NotSent, Skipped, Expired, Unknown`. Emptied means `Content = ''::bytea`; the attachment row (file name, type) stays.
- Admin Resend / Resend anyway on a row that has an attachment with empty content: `400`, message `The attachment is no longer stored. Send it again from the module.`, nothing changed, no audit row.

- [ ] **Step 1: Write failing tests:**
  - `Pg_Record_FinalStatusEmptiesAttachment`, one case each for Failed, NotSent, Skipped, Expired, Unknown: content length 0 afterwards; and `Pg_Record_QueuedForRetryKeepsAttachment`: a retryable failure leaves the bytes.
  - `Pg_AdminCancel_EmptiesAttachment` (Cancel writes Skipped / `CANCELLED`).
  - `Pg_AdminResend_RefusedWhenAttachmentEmptied`: status unchanged, `RequeueCount` unchanged, no `NotificationAdminActions` row.
  - `Enqueue_RepeatOfFailedRowStoresAttachmentAgain`: a Failed row with an emptied attachment, the same `SourceKey` enqueued again with bytes: row Queued and the content equals the new bytes (one attachment row, not two).
  - `Pg_StaleSweep_UnknownEmptiesAttachment` only if a non-sensitive row with attachments can become Unknown by the sweep; otherwise state in the report why it cannot (Email is resendable).
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.** One SQL condition on the final-status list in the record path; the same list as a shared constant used by the admin service and the in-memory fake.
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): empty attachment bytes on every final status`.

### Task 4: "Nothing was sent" failures retry, and the Meta code table (A4, A5)

**Files:**
- Modify: `SPIC.Core/Interfaces/ISmsSender.cs` (additive enum value), `Spic.Infrastructure/Services/Sms/Msg91SmsSender.cs`, `ApmGatewaySmsSender.cs`, `SPIC.WhatsApp/Models/WhatsAppMessageResponse.cs` and `SPIC.WhatsApp/Services/WhatsAppService.cs` (additive change: one new property set in the existing `catch (HttpRequestException)`), `SPIC.Notifications/Channels/Sms/SmsChannel.cs`, `SPIC.Notifications/Channels/WhatsApp/WhatsAppChannel.cs`
- Test: `SPIC.RegressionHarness/NotificationSmsChannelTests.cs`, `NotificationWhatsAppChannelTests.cs`, `WhatsAppTests.cs`

**Interfaces:**
- Produces: `SmsFailureKind.NotAttempted` (added last, existing values keep their numbers); `WhatsAppMessageResponse.NotAttempted` (`bool`, default false).
- "Not attempted" is set only when a caught `HttpRequestException` has `HttpRequestError` equal to `NameResolutionError`, `ConnectionError` or `SecureConnectionError`. A timeout, a cancelled call, a response of any kind, or any other exception is not "not attempted".
- `SmsChannel`: `NotAttempted` gives `RetryableFailure`, code `SmsNotAttempted`. `WhatsAppChannel`: `response.NotAttempted` gives `RetryableFailure`, code `NotAttempted`; a failure to create the scope or resolve `IWhatsAppService` (before any call) gives the same. On a sensitive or `SendNowAsync` row a retryable failure already ends `Failed` (not retried): unchanged.
- Meta codes: `RetryableCodes = { 130429, 131056, 131000, 133004, 131016, 2, 4, 80007 }`; 131048 removed. Replace the "NOT from a live read" comment with: checked against Meta's error-code page on 2026-12-14, with the one-line reason per code from ruling 6.

- [ ] **Step 1: Write failing tests:**
  - SMS: `Msg91_DnsFailure_IsNotAttempted` and `ApmGateway_ConnectionRefused_IsNotAttempted` (stub handler throwing `new HttpRequestException(HttpRequestError.NameResolutionError, ...)` / `ConnectionError`); `Msg91_Timeout_StaysAmbiguous`; `Msg91_ResponseEndedEarly_StaysAmbiguous` (`HttpRequestError.ResponseEnded`); `SmsChannel_NotAttempted_IsRetryable`; processor level: a `NotAttempted` SMS row goes back to `Queued` with `NextAttemptAt` set, and an `Ambiguous` one still ends `Unknown`; a sensitive `SendNowAsync` with `NotAttempted` ends `Failed`.
  - WhatsApp: `WhatsAppService_ConnectionError_SetsNotAttempted` and `WhatsAppService_Timeout_DoesNotSetNotAttempted` (in `WhatsAppTests`, against the existing fake handler); `Channel_NotAttempted_IsRetryable`; `Channel_ServiceResolutionFailure_IsRetryable`; `Channel_NoStatusWithoutNotAttempted_StillThrows`.
  - Codes: one case per retryable code above expecting `RetryableFailure` whatever the HTTP status (include 500 with code 2 and 503 with 131016); `Code131048_IsPermanent`; `Code131049_IsPermanent`; the existing 131026 / 131021 invalid-recipient cases unchanged.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.** No phone number, URL or exception message in any new log line or stored error text (type name only, as the existing code does).
- [ ] **Step 4: Run** the full harness (the existing Farmer OTP, WhatsApp, Guest House and Welfare suites must stay green). Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): retry sends that never left, correct Meta retryable codes`.

### Task 5: Module switches and one email to several addresses

**Files:**
- Create: `SPIC.Notifications/Modules/NotificationModules.cs`
- Modify: `SPIC.Notifications/NotificationOptions.cs`, `SPIC.Notifications/Abstractions/INotificationService.cs`, `Abstractions/INotificationChannel.cs` (`NotificationPayload.AlsoTo`), `SPIC.Notifications/NotificationService.cs`, `SPIC.Notifications/Channels/Email/EmailChannel.cs`, `SPIC.Notifications/NotificationServiceExtensions.cs`, `SpicAPI/appsettings.json` (add the `Modules` block with all six set to `false`; touch nothing else in the file and print none of it)
- Test: `SPIC.RegressionHarness/NotificationEnqueueTests.cs`, `NotificationEmailChannelTests.cs`, `NotificationWiringTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public static class NotificationModules
  {
      public const string GuestHouse = "GuestHouse", Welfare = "Welfare", Compliance = "Compliance",
          ContactUs = "ContactUs", StockReconciliation = "StockReconciliation", FarmerOtp = "FarmerOtp", Ifms = "Ifms";
  }
  public interface INotificationModuleSwitch { bool IsOn(string module); }   // singleton, reads IOptionsMonitor<NotificationOptions> on every call
  // NotificationOptions:
  public Dictionary<string, bool> Modules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
  // NotificationRequest:
  public bool EmailAsOneMessage { get; set; }
  // NotificationPayload:
  public List<string> AlsoTo { get; set; } = new();
  ```
- `IsOn` is false for a missing key, an unknown name, or a value that is not `true`.
- `EmailAsOneMessage = true` (listed `EmailAddresses` only; `ArgumentException` if the request also has `UserIds` or an `Audience`, or lists no address): exactly one Email row, `Recipient` = the first address, `AlsoTo` = the others in order, de-duplicated ignoring case. `EmailChannel` adds `AlsoTo` to `To` after the recipient. The outside door (`NotificationsController`) does not expose the option.

- [ ] **Step 1: Write failing tests:** `ModuleSwitch_DefaultOff`, `ModuleSwitch_OnWhenTrue_CaseInsensitiveName`, `ModuleSwitch_ReadsLiveValue` (change the monitor's value between calls); `Wiring_AppSettingsModulesAllFalse` (read `SpicAPI/appsettings.json` as JSON, assert only that `Notifications:Modules` has the six names and each is `false`; do not print the file); `Enqueue_EmailAsOneMessage_OneRowWithAlsoTo`; `Enqueue_EmailAsOneMessage_RejectsUserIds`; `EmailChannel_AlsoTo_AllOnToHeader_CcKept` (To has the three addresses in order, Cc unchanged, one message handed to the transport); `EmailChannel_NoAlsoTo_Unchanged`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): per-module switches and one email to several addresses`.

### Task 6: Contact Us and Stock Reconciliation email

**Files:**
- Create: `SpicAPI/Notifications/Modules/ModuleEmail.cs`
- Modify: `SpicAPI/Controllers/ContactUsController.cs`, `SpicAPI/Controllers/StockReconciliationController.cs`, `SpicAPI/Services/ContactUsMailService.cs` (only to expose, unchanged, the message building and the address splitting for the parity tests: extract to `internal static` methods the old send methods then call)
- Test: `SPIC.RegressionHarness/ModuleMoveEmailTests.cs` (new), `Program.cs`

**Interfaces:**
- Consumes: `INotificationModuleSwitch`, `NotificationModules.ContactUs` / `.StockReconciliation`, `EmailAsOneMessage`, `INotificationService.EnqueueAsync`.
- Produces: `ModuleEmail` with
  ```csharp
  // null when the message cannot be represented exactly (see Global Constraints): the caller then uses the old path.
  static NotificationRequest? ContactUs(ContactUsMailOptions mail, string replyToEmail, string replyToName, string subject, string htmlBody);
  static NotificationRequest? StockReport(string to, string? cc, string subject, string htmlBody, string fileName, byte[] content, string contentType, long maxAttachmentBytes);
  ```
- Switch ON behaviour:
  - Contact Us: the same checks the old service makes for a missing `Host` or empty `To` still give the same 500 before anything is queued. Otherwise enqueue (no `db`, no `SourceKey`, `SourceModule = "ContactUs"`); `ArgumentException` or any enqueue failure gives the same 500 as an old-path failure. Success answers exactly as today.
  - Stock Reconciliation (#5 and #6): enqueue with `SourceModule = "StockReconciliation"`; the response fields are those of a successful old send (`Sent = true` and the same text); an enqueue failure maps to the same `Sent = false` / 502 shape with the exception message. The owner is told in the guide that "sent" then means "queued".
  - Subject over 200 characters, or an attachment over the limit: old path for that message, one warning.

- [ ] **Step 1: Write failing tests** (fake `INotificationService` recording requests, fake `IContactUsMailService` recording old-path calls, real controllers as the existing module tests build them):
  - `ContactUs_SwitchOff_UsesOldServiceOnly` and `StockReport_SwitchOff_UsesOldServiceOnly`: zero requests to the notification service, old call arguments as today.
  - `ContactUs_SwitchOn_SameMessage`: build the old `MimeMessage` (extracted builder) and the new one (`EmailChannel` with a recording transport, given the request's row and payload): equal From, To list (order), Reply-To address and name, Subject, HTML body; no Cc; no attachment.
  - `StockReport_SwitchOn_SameMessage`: same comparison plus Cc list and the attachment's file name, content type and bytes; `to` = `"a@x.com; b@x.com,c@x.com"`, `cc` = `"d@x.com\ne@x.com"`.
  - `StockDaily_SwitchOn_SameMessage` for `send-daily-mail`.
  - `ContactUs_SwitchOn_MissingHostStill500`, `ContactUs_SwitchOn_EnqueueThrows500`.
  - `ContactUs_SwitchOn_Subject201Chars_UsesOldPath`; `StockReport_SwitchOn_AttachmentOverLimit_UsesOldPath`.
  - `StockReport_SwitchOn_EnqueueThrows_Returns502Shape`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): Contact Us and Stock Reconciliation email behind module switches`.

### Task 7: Compliance email

**Files:**
- Create: `SpicAPI/Notifications/Modules/ComplianceEmail.cs`
- Modify: `SpicAPI/Services/Compliance/ComplianceNotifier.cs`, `SpicAPI/Services/Compliance/ComplianceMailService.cs` (only an unchanged `internal static` extraction of the message building, if the parity test needs it)
- Test: `SPIC.RegressionHarness/ModuleMoveComplianceTests.cs` (new), `Program.cs`

**Interfaces:**
- Consumes: `NotificationContactRule` (`IdentityOnly`), the module switch.
- Switch ON, and only when `Compliance:EmailEnabled` is exactly `true` and the old path would have sent (same conditions, same recipient user ids): `EnqueueAsync` with `UserIds` = the same users, `ContactRule = new(IdentityOnly, OfficialThenIdentity)`, `Channels = { Email }`, `Title` = the subject, `HtmlBody` = the body, `SourceModule = "Compliance"`, no `SourceKey`, own scope (not the caller's `db`: today the mail is sent after the event is saved and never rolls back with it). Never throws into the caller. In-app rows are written exactly as today in both paths. No push is added.
- Subject over 200 characters: old path for that event.

- [ ] **Step 1: Write failing tests:**
  - `Compliance_SwitchOff_OldPathOnly`; `Compliance_SwitchOn_EmailDisabled_SendsNothing` (neither path).
  - `Compliance_SwitchOn_SameRecipientsSubjectBody`: seeded approvers, watcher, creator and actor, one user with an empty Identity email and a filled employee email (must get nothing), two users sharing an address in different case (one message): the set of row recipients equals the old path's address list (compare ignoring case, as the old de-duplication does), and each row's subject and HTML body equal the old ones; From equals the old From.
  - `Compliance_SwitchOn_EnqueueThrows_DoesNotThrow_InAppRowsStillWritten`.
  - `Compliance_SwitchOn_LongSubject_UsesOldPath`.
  - `Compliance_Expiry_SwitchOn_GoesThroughService` (the scanner path reaches the same code).
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness (`ComplianceTests` stays green). Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): Compliance email behind its module switch`.

### Task 8: Guest House WhatsApp

**Files:**
- Create: `SpicAPI/Notifications/Modules/WhatsAppMoveGuard.cs`
- Modify: `SpicAPI/Services/GuestHouseWhatsAppNotifier.cs`, `SpicAPI/Program.cs` (constructor wiring only, if needed)
- Test: `SPIC.RegressionHarness/ModuleMoveGuestHouseTests.cs` (new), `Program.cs`; `GuestHouseWhatsAppNotificationTests.cs` must stay green unchanged except for constructor arguments

**Interfaces:**
- Produces (used again by Task 9):
  ```csharp
  public static class WhatsAppMoveGuard
  {
      // Statuses in which the outbox already owns the message: Queued, Sending, Sent, Delivered, Read, Unknown.
      // Fail-open: any exception is logged once (type name only) and the answer is false.
      public static Task<bool> OutboxHasAsync(AppDbContext db, string sourceModule, string sourceKey, string? recipient, ILogger log, CancellationToken ct);
      public static string GuestHouseKey(int bookingId, string notificationType);          // "booking:{id}:{type}"
      public static string WelfareKey(int applicationId, string notificationType, int cycleNo); // "app:{id}:{type}:c{cycle}"
  }
  ```
- The notifier keeps all of its logic up to the point where it has (booking, type, raw phone, template name, language, parameters). Then:
  - **Switch OFF (old path):** first `OutboxHasAsync("GuestHouse", key, null, …)`; true means skip (the new path already owns it); false or an error means carry on exactly as today.
  - **Switch ON (new path):** look at the old table first: a row for `(GuestHouseBookingId, NotificationType)` whose status is not Failed means skip (the old path sent it or is sending it). Otherwise `EnqueueAsync` with `PhoneNumbers = { raw phone }`, `PhoneFormat = International`, `Channels = { WhatsApp }`, `WhatsAppTemplate` = the same name, language and parameters, `Title` = `"Guest House: " + notificationType`, `SourceModule = "GuestHouse"`, `SourceKey = GuestHouseKey(...)`, own scope. The old table is not written. Never throws.
  - A repeat event after a Failed / NotSent outbox row requeues it (the library's rule), matching today's re-claim of a Failed row.

- [ ] **Step 1: Write failing tests** (real notifier on EF InMemory, `FakeWhatsApp`, fake or real `NotificationService` on the same InMemory database with the fake WhatsApp behind `WhatsAppChannel`):
  - `GuestHouse_SwitchOff_OldPathUnchanged`: old table row written, nothing in `NotificationMessages`.
  - `GuestHouse_SwitchOn_SameTemplateAndRecipient`, for each of the four templates: run the event once with the switch off and once (fresh fixture) with it on and the row dispatched through `WhatsAppChannel`: the `WhatsAppTemplateMessageRequest` reaching the fake (`To`, `TemplateName`, `LanguageCode`, `BodyParameters`) is identical.
  - `GuestHouse_SwitchOn_ForeignNumber_SameDigits` with guest phone `"+44 7911 123456"`, and `GuestHouse_SwitchOn_UnusableNumber_NothingQueued` with `"12345"` (the old path sends nothing for it too: assert both).
  - `GuestHouse_SwitchOn_RepeatEvent_OneRow`; `GuestHouse_SwitchOn_AfterFailedRow_Requeued`.
  - `GuestHouse_OnThenOff_OldPathSkips` (outbox row Sent, switch off, event fires: fake gets no second call); `GuestHouse_OffThenOn_NewPathSkips` (old row Sent); `GuestHouse_OffThenOn_OldRowFailed_NewPathSends`.
  - `GuestHouse_SwitchOff_OutboxCheckThrows_StillSends` (a context whose `NotificationMessages` query throws: the old send still happens).
  - `GuestHouse_SwitchOn_EnqueueThrows_NotifierDoesNotThrow`.
  - `GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): Guest House WhatsApp behind its module switch`.

### Task 9: Welfare WhatsApp

**Files:**
- Modify: `SpicAPI/Services/WelfareWhatsAppNotifier.cs`, `SpicAPI/Program.cs` (wiring only, if needed)
- Test: `SPIC.RegressionHarness/ModuleMoveWelfareTests.cs` (new), `Program.cs`; `WelfareWhatsAppNotificationTests.cs` stays green

**Interfaces:**
- Consumes: `WhatsAppMoveGuard` (Task 8), `PhoneFormat.International`.
- Same shape as Task 8, per recipient: the notifier's own recipient resolution, de-duplication, cycle number, committed-status re-check and per-recipient isolation all stay. For each (recipient number as the notifier normalises it today, template, parameters):
  - OFF: `OutboxHasAsync("Welfare", WelfareKey(appId, type, cycle), recipient, …)` first (fail-open), then today's code.
  - ON: skip if the old table has a non-Failed row for `(WelfareApplicationId, NotificationType, CycleNo, Recipient)`; otherwise one `EnqueueAsync` per recipient with `PhoneNumbers = { number }`, `PhoneFormat = International`, `Title = "Welfare: " + notificationType`, `SourceModule = "Welfare"`, `SourceKey = WelfareKey(...)`. One recipient's failure does not stop the others.

- [ ] **Step 1: Write failing tests:**
  - `Welfare_SwitchOff_OldPathUnchanged`.
  - `Welfare_SwitchOn_SameRecipientsTemplatesParameters` for each of the seven templates: the multiset of (`To`, `TemplateName`, `LanguageCode`, `BodyParameters`) reaching the fake equals the old path's, including the per-recipient name parameter of `welfare_scheme_approved_sdwa_admin` and two staff sharing one number (one message).
  - `Welfare_SwitchOn_StaffWithoutOfficialPhone_GetsNothing` (Identity phone filled: still nothing, as today).
  - `Welfare_SwitchOn_NewCycleAfterResubmit_SendsAgain`; `Welfare_SwitchOn_RepeatEventSameCycle_OneRowPerRecipient`.
  - `Welfare_OnThenOff_OldPathSkips`; `Welfare_OffThenOn_NewPathSkips`; `Welfare_SwitchOff_OutboxCheckThrows_StillSends`.
  - `Welfare_SwitchOn_OneRecipientEnqueueThrows_OthersStillQueued`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): Welfare WhatsApp behind its module switch`.

### Task 10: Farmer Portal OTP

**Files:**
- Modify: `SpicAPI/Controllers/FarmerAuthController.cs` (the one send call and the constructor)
- Test: `SPIC.RegressionHarness/ModuleMoveFarmerOtpTests.cs` (new), `Program.cs`; `FarmerOtpApmGatewayTests.cs`, `FarmerPortalAuthTests.cs`, `FarmerPortalHardeningTests.cs` stay green (some read the controller's source text: keep the strings they look for)

**Interfaces:**
- Switch ON replaces only `_sms.SendOtpAsync(phone, code, RequestAborted)` with
  ```csharp
  var r = await _notifications.SendNowAsync(new NotificationRequest {
      PhoneNumbers = { phone }, Channels = { NotificationChannelKind.Sms }, Title = "Farmer portal sign-in code",
      SourceModule = "FarmerOtp", Sensitive = true }, secretText: code, HttpContext.RequestAborted);
  ```
  and maps `r.Success` / `r.ProviderGeneratedCode` onto the same variables the old result feeds (502 on failure, re-hash to the provider's code). Every line before the send (the Production 503 gate, cooldown, per-number, per-IP and global caps, staff / dealer refusal, the committed challenge row) and after it is untouched and runs in both paths.

- [ ] **Step 1: Write failing tests:**
  - `FarmerOtp_SwitchOff_CallsSmsSenderDirectly` (no notification row).
  - `FarmerOtp_SwitchOn_SameSenderCall`: the fake `ISmsSender` receives the same `(phone, code)` as in the old path, once.
  - `FarmerOtp_SwitchOn_RowIsSensitive`: exactly one row; `Sensitive` true; `Body` and `HtmlBody` null; `Title` = "Sensitive message"; `Recipient` shows only the last four digits; `SourceKey` null; the code appears in no column and not in `PayloadJson`.
  - `FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies` (APM-style fake returning its own code: verifying with that code succeeds, with the generated one fails).
  - `FarmerOtp_SwitchOn_SenderFails_502` and `FarmerOtp_SwitchOn_SenderAmbiguous_502_RowUnknown`.
  - `FarmerOtp_SwitchOn_GatesUnchanged`: Production + Log sender still 503 with no row and no send; the second request inside 30 s still 429; the sixth in an hour still 429; a staff number still 409: all identical in status code and body to the switch-off run.
  - `FarmerOtp_SwitchOn_DispatcherDisabled_StillSends` (`DispatcherEnabled = false`: `SendNowAsync` is inline).
  - `FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502` (documents the prerequisite).
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): Farmer OTP through SendNowAsync behind its module switch`.

### Task 11: IFMS push hook to the outside door

**Files:**
- Modify: the `PushAlertSink` class and its options in `SPIC.Ifms.Automation` (find by name), that project's `appsettings.json` (add `Notifications:Modules:Ifms: false` and an empty `Alerts:Push:NotificationKey`; no secret value)
- Test: `SPIC.RegressionHarness/ModuleMoveIfmsTests.cs` (new; reference the automation project only if the harness already does, otherwise test through a linked source file or the smallest project reference that builds), `Program.cs`

**Interfaces:**
- Switch OFF: byte-for-byte today's request to `api/IfmsAutomation/notify`.
- Switch ON: `POST {ApiBaseUrl}/api/notifications/send` with header `X-Notify-Key: <Alerts:Push:NotificationKey>` and a body in the shape documented in `docs/notification-service.md` ("Outside callers"): `toMyAudience: true`, the four push channels, the same title and body text the sink sends today, `route` to the IFMS automation page (the route the app's menu uses: find it, do not invent it), `sourceKey` unique per event (run id for a summary, title + UTC minute for a notice, challenge id + round for a CAPTCHA wait). If `NotificationsController` does not accept `route`, add it there as an optional field (additive) with a test. A missing key with the switch on: nothing is sent, one warning. Failures are caught as today. The key never appears in a log line.
- Email and WhatsApp alert sinks are not touched.

- [ ] **Step 1: Write failing tests** (stub `HttpMessageHandler`): `Ifms_SwitchOff_PostsToNotifyAsToday` (URL, headers, body equal a recorded old request); `Ifms_SwitchOn_PostsToOutsideDoor` (URL, `X-Notify-Key`, JSON fields above; title and body equal the old request's); `Ifms_SwitchOn_NoKey_SendsNothing`; `Ifms_SwitchOn_Http500_DoesNotThrow`; `Ifms_SwitchOn_SourceKeyStablePerEvent`; and, if `route` was added to the door, `OutsideApi_RouteStoredOnRow`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full harness. Expected: baseline only.
- [ ] **Step 5: Commit** by path, message `feat(notifications): IFMS push hook can post to the notification door`.

### Task 12: Guide, clean-up check and final run

**Files:**
- Modify: `docs/notification-service.md`

- [ ] **Step 1: Update the guide.** New section "Moving modules onto the service": the switch table (setting, what it routes, what stays on the old path, prerequisites, how to check it worked on the admin screen, how to switch back); the order to turn them on (Contact Us, Stock Reconciliation, Compliance, Welfare, Guest House, Farmer OTP, IFMS) with one line of reason each; what the owner must do before each; the differences a switched-on module shows (retries, "sent" meaning "queued" for Stock Reconciliation, admin resend refused for emptied attachments). Update "Channel rules" (not-attempted retries; the corrected Meta codes with the check date), the dispatcher paragraph and `PerChannelConcurrency` row (lanes), the attachment rule, and "Sending from a module" (`ContactRule`, `PhoneFormat`, `EmailAsOneMessage`).
- [ ] **Step 2: Run the full harness** with `SPIC_TEST_PG`. Expected: exactly the 9 baseline failures, 0 SKIP.
- [ ] **Step 3: Check the tables are empty:** with `psql` from `D:\Program Files\PostgreSQL\17\bin` against `spicone_dev`, `SELECT count(*)` on `NotificationMessages`, `NotificationAttachments`, `NotificationDevices`, `NotificationApiClients`, `NotificationAdminActions`: all 0.
- [ ] **Step 4: Confirm no migration is pending:** `dotnet ef migrations has-pending-model-changes --context AppDbContext --project Spic.Infrastructure --startup-project SpicAPI` with `ConnectionStrings__DefaultConnection` set to the local test string for that one command. Expected: no pending changes.
- [ ] **Step 5: Commit** `docs/notification-service.md`, message `docs(notifications): module switches and the order to turn them on`.
