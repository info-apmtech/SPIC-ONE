# Notification Service Admin Screen Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The administrator's "single service window": one admin page (and the API behind it) to see every notification, act on stuck ones, manage outside API clients and push devices, and see channel health.

**Architecture:** A JWT-only controller `api/NotificationAdmin` in `SpicAPI`, guarded by a new page permission `NotificationAdmin` (Admin / SuperAdmin roles, or an active designation holding the key; Farmer never). Queries and actions live in `SpicAPI/Notifications/NotificationAdminService.cs`; every action locks the row (`SELECT ... FOR UPDATE` on PostgreSQL), checks the status rule from a pure class in `SPIC.Core`, changes the row and writes one row in the new audit table `NotificationAdminActions`, all in one transaction. The dispatcher's write fence gains `RequeueCount`, so a hung old send can never overwrite a row an administrator has resent. One web page `/NotificationAdmin` with four tabs in the shared Blazor UI.

**Tech Stack:** .NET 10, EF Core 10 + Npgsql, Blazor (SPIC.MauiBlazorApp.Shared, hosted by `.Web` and the MAUI app), `SPIC.RegressionHarness`.

**Spec:** `docs/superpowers/specs/2026-12-12-notification-service-design.md` (sections 5.3, 5.4, 5.5, 5.8, 5.9, 5.10). Guide: `docs/notification-service.md`. This is plan 3; plans 1 and 2 are in this folder.

## Global Constraints

- Branch `claude/exciting-bohr-c25773`, cut from `claude/notification-push-channels-eacde7` at `981bef28`. Commit by explicit path only (never `git add -A` / `git commit -a`). Do not push, merge or deploy. Commit messages end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- `SpicAPI/appsettings*.json` and `.claude/launch.json` point at LIVE servers: never start the API or web app with them, never print secret values.
- Database work only against local `spicone_dev`: `Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=1234`. Export it as `ConnectionStrings__DefaultConnection` for `dotnet ef` and as `SPIC_TEST_PG` for the harness. The server is normally stopped: start with `"D:/Program Files/PostgreSQL/17/bin/pg_ctl.exe" -D "D:/Program Files/PostgreSQL/17/data" start` as the current user (find the data dir with `pg_ctl status` / the service definition if different) and stop it when done.
- `dotnet ef` flags: `--context AppDbContext --project Spic.Infrastructure --startup-project SpicAPI`.
- Migration name `V46_NotificationAdmin` (V44 is the notifications foundation; `V45_MetricsAnalytics` is taken on an unmerged branch). One migration only.
- Tests: `internal static class XTests { public static void Run() }` in `SPIC.RegressionHarness`, `Check.That` / `Check.Equal` / `Check.Throws`, one line each in `SPIC.RegressionHarness/Program.cs`. Run: `SPIC_TEST_PG=... dotnet run --project SPIC.RegressionHarness`. Baseline 5233 passed, exactly 9 failed (CorporateAdmin no grant; IfmsAutoImport grant; three "no longer an open-to-all route" and three "must not appear in OpenAccessRoutes" for SalesAudit, ExtensionRequests, FarmDashboard; "GpsSettings is the last PagePermission member"). A task passes when its checks pass and the failure list is still exactly those 9, with no `SKIP` line.
- The "GpsSettings is the last PagePermission member" check already fails (ComplianceReports is last). It is NOT edited: appending `NotificationAdmin` keeps it failing for the same reason.
- Statuses (enum values): Queued 0, Sending 1, Sent 2, Delivered 3, Read 4, Failed 5, NotSent 6, Skipped 7, Expired 8, Unknown 9.
- Sensitive rows (OTP): body null, recipient masked, title "Sensitive message". The admin API never offers or performs an action on them.
- Raw `ErrorMessage` is shown to administrators only (this API). Outside callers keep their generic text.
- API client keys: only `NotifyKeys.Hash(key)` is stored; the plain key appears once, in the create / rotate response, and is never logged.
- Device tokens and token hashes are never returned by any admin endpoint. Full phone numbers and tokens are never logged.
- All timestamps UTC. Times shown in the UI are converted to the device's local time.
- No new NuGet packages.

## Review Focus

1. **An administrator clicks Cancel at the instant the dispatcher claims the row** (two replicas): the claim wins or the cancel wins, never both; a row that became Sending is untouched and the admin gets "being sent right now". Pinned in Task 3 (`AdminPg_CancelWaitsForClaimAndRefusesSending`).
2. **A hung old send answers after an administrator chose "resend anyway" on its Unknown row**: the late answer must not overwrite the new attempt. Pinned in Task 1 (`Queue_RecordFencedByRequeueCount`) and Task 3 (`AdminPg_LateOldClaimCannotOverwriteResend`).
3. **Two administrators (or a double click across two replicas) resend the same Failed row at once**: one resend, `RequeueCount` + 1 once, one audit row. Pinned in Task 3 (`AdminPg_ConcurrentResendsApplyOnce`).
4. **Recipient search on a sensitive row with the full phone number**: no match (only the masked form is stored); searching the last four digits finds it. Pinned in Task 2 (`AdminList_SensitiveSearchMatchesMaskedOnly`).
5. **Resend of an Expired row whose `ExpiresAt` is in the past**: it must not expire again at once; `ExpiresAt` is cleared and the audit row says so. Pinned in Task 2 (`AdminAction_ResendExpiredClearsPastExpiry`).

---

## File Structure

```
SPIC.Core/Entities/Userinfo.cs                          + PagePermission.NotificationAdmin (Task 2)
SPIC.Core/Entities/Notifications.cs                     + NotificationAdminAction entity (Task 2)
SPIC.Core/DTOs/NotificationAdminDtos.cs                 HTTP contracts (Task 2, 4)
SPIC.Core/Notifications/NotificationAdminRules.cs       pure action rules (Task 2)
Spic.Infrastructure/Data/AppDbContext.cs                DbSet + config (Task 2)
Spic.Infrastructure/Migrations/*_V46_NotificationAdmin.cs (Task 2)
SPIC.Notifications/Dispatch/INotificationQueue.cs       NotificationClaim + RequeueCount (Task 1)
SPIC.Notifications/Dispatch/PostgresNotificationQueue.cs fence on RequeueCount (Task 1)
SPIC.Notifications/Dispatch/NotificationProcessor.cs    fence on RequeueCount (Task 1)
SpicAPI/Notifications/NotificationAdminAccess.cs        who may use the page (Task 2)
SpicAPI/Notifications/NotificationAdminService.cs       queries + message actions (Task 2, 3), clients/devices/health (Task 4)
SpicAPI/Controllers/NotificationAdminController.cs      api/NotificationAdmin (Task 4)
SpicAPI/Program.cs                                      DI registrations (Task 2, 4)
SPIC.MauiBlazorApp.Shared/Services/NotificationAdminApi.cs           client wrapper (Task 5)
SPIC.MauiBlazorApp.Shared/Pages/Admin/NotificationAdmin.razor(.css)  page + tabs (Task 5)
SPIC.MauiBlazorApp.Shared/Components/NotificationAdmin/*.razor       tabs, detail sheet (Task 5)
SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor, Components/Shell/MobileSidebar.razor,
  Services/ShellNavigation.cs                           menu entries (Task 5)
SPIC.MauiBlazorApp.Web/Program.cs, SPIC.MauiBlazorApp/MauiProgram.cs  AddScoped<NotificationAdminApi> (Task 5)
SPIC.RegressionHarness/NotificationAdmin*Tests.cs       one file per task
docs/notification-service.md                            administrator's section (Task 6)
```

---

### Task 1: Dispatcher fence includes RequeueCount

Why: the fence is `AttemptCount` alone; a resend resets it to 0, so a send that hung past its lock (row swept to Unknown) and the first claim after an admin resend can carry the same count. Adding `RequeueCount` to the fence makes every requeue (admin or repeat enqueue) a new generation.

**Files:**
- Modify: `SPIC.Notifications/Dispatch/INotificationQueue.cs`, `PostgresNotificationQueue.cs`, `NotificationProcessor.cs`
- Test: `SPIC.RegressionHarness/NotificationQueuePostgresTests.cs` (add cases), `NotificationDispatchTests.cs` (one case)

**Interfaces:**
- Produces: `public sealed record NotificationClaim(Guid Id, NotificationChannelKind Channel, int AttemptCount, int RequeueCount = 0);` `ClaimSql` returns `RequeueCount`; `RecordSql` and `ReleaseSql` add `AND "RequeueCount" = @requeued`; the processor's "claim lost" check also compares `m.RequeueCount != claim.RequeueCount`; every `new NotificationClaim(m.Id, m.Channel, m.AttemptCount)` in the processor passes `m.RequeueCount`.

- [ ] **Step 1: Write failing PG tests** in `NotificationQueuePostgresTests`:
  - `Queue_ClaimReturnsRequeueCount`: insert a Queued row with `RequeueCount = 3`; claim; `Check.Equal(..., 3, claim.RequeueCount)`.
  - `Queue_RecordFencedByRequeueCount`: claim a row (AttemptCount 1, RequeueCount 0); simulate admin resend by SQL `UPDATE ... SET "Status"=0,"AttemptCount"=0,"RequeueCount"=1,"LockedUntil"=NULL`; claim again (AttemptCount 1, RequeueCount 1); `RecordAsync(oldClaim, Sent)` returns false; row still Sending; `RecordAsync(newClaim, Sent)` returns true.
  - `Queue_ReleaseFencedByRequeueCount`: same set-up, `ReleaseAsync(oldClaim)` returns false.
  The fixture `Rows.Insert` gains an optional `requeueCount = 0` parameter.
- [ ] **Step 2: Run; expect compile failure** (`RequeueCount` missing on the claim).
- [ ] **Step 3: Implement** the Interfaces block.
- [ ] **Step 4: Dispatch test** `Processor_ClaimLostWhenRequeueCountDiffers` in `NotificationDispatchTests` (in-memory): a Sending row with RequeueCount 1 processed with a claim carrying RequeueCount 0 is not sent (fake channel call count 0).
- [ ] **Step 5: Full harness run with `SPIC_TEST_PG`**; baseline rule; commit `feat(notifications): fence dispatcher writes on RequeueCount`.

---

### Task 2: Permission, audit table, rules, access and message queries/actions

**Files:**
- Modify: `SPIC.Core/Entities/Userinfo.cs` (append after `ComplianceReports`, with a dated comment, no `[PageModule]`): `NotificationAdmin`
- Modify: `SPIC.Core/Entities/Notifications.cs`: entity `NotificationAdminAction`
- Create: `SPIC.Core/Notifications/NotificationAdminRules.cs`, `SPIC.Core/DTOs/NotificationAdminDtos.cs`
- Modify: `Spic.Infrastructure/Data/AppDbContext.cs`; Create migration `V46_NotificationAdmin`
- Create: `SpicAPI/Notifications/NotificationAdminAccess.cs`, `SpicAPI/Notifications/NotificationAdminService.cs`; register both `AddScoped` in `SpicAPI/Program.cs` next to the other notification registrations
- Test: `SPIC.RegressionHarness/NotificationAdminTests.cs` (in-memory)

**Interfaces:**
- Entity:
  ```csharp
  public class NotificationAdminAction
  {
      public long Id { get; set; }
      public DateTime At { get; set; }              // UTC
      public string UserId { get; set; } = "";      // 450
      public string UserName { get; set; } = "";    // 256
      public string Action { get; set; } = "";      // 50, one of NotificationAdminActionNames
      public string TargetType { get; set; } = "";  // 20: "Message" | "Client" | "Device"
      public string TargetId { get; set; } = "";    // 100 (Guid "D" or int as text; no FK: survives retention / delete)
      public string? Detail { get; set; }           // 1000, e.g. "Failed -> Queued; expiry cleared"
  }
  ```
  `DbSet<NotificationAdminAction> NotificationAdminActions`; indexes `(TargetType, TargetId)` and `(At)`. Kept indefinitely (no retention).
- `SPIC.Core.Notifications.NotificationAdminRules` (pure, static):
  - `enum NotificationAdminMessageAction { Resend, ResendUnknown, MarkSent, Cancel }`
  - `IReadOnlyList<NotificationAdminMessageAction> ActionsFor(NotificationStatus status, bool sensitive)` — sensitive: none. Failed / NotSent / Expired / Skipped: `Resend`. Unknown: `MarkSent`, `ResendUnknown`. Queued: `Cancel`. Everything else (Sending, Sent, Delivered, Read): none.
  - `bool IsAllowed(NotificationAdminMessageAction a, NotificationStatus s, bool sensitive)`.
  - `const string CancelledCode = "CANCELLED"`, `CancelledMessage = "Cancelled by an administrator."`, `MarkedSentCode = "MARKED_SENT"`, `MarkedSentMessage = "Marked as sent by an administrator."`.
  - `static class NotificationAdminActionNames` with string constants `Resend`, `ResendUnknown`, `MarkSent`, `Cancel`, `ClientCreate`, `ClientUpdate`, `ClientEnable`, `ClientDisable`, `ClientRotateKey`, `ClientDelete`, `DeviceDeactivate`.
- DTOs (`SPIC.Core.DTOs`, camelCase over the wire by the API's default):
  - `NotificationAdminQuery { NotificationStatus? Status; NotificationChannelKind? Channel; string? SourceModule; int? ClientId; DateTime? FromUtc; DateTime? ToUtc; string? Recipient; int Page = 1; int PageSize = 25 }`
  - `NotificationAdminMessageRowDto { Guid Id; NotificationChannelKind Channel; string Recipient; string? TargetUserId; string Title; string SourceModule; string? SourceLabel; NotificationStatus Status; bool Sensitive; int AttemptCount; int RequeueCount; string? ErrorCode; DateTime CreatedAt; DateTime? SentAt; DateTime NextAttemptAt; List<string> Actions }`
  - `NotificationAdminMessageDetailDto` = row fields + `string? SourceKey; string? Body; string? HtmlBody; string? PayloadJson; int? ClientId; string? ClientName; int? DeviceId; string? DevicePlatform; string? DeviceName; string? TargetUserName; NotificationPriority Priority; string? ProviderMessageId; string? ErrorMessage; DateTime? LockedUntil; DateTime? DeliveredAt; DateTime? ReadAt; DateTime? ExpiresAt; List<NotificationAdminAttachmentDto> Attachments (FileName, ContentType, long SizeBytes); List<NotificationAdminAuditDto> History }`
  - `NotificationAdminAuditDto { DateTime At; string UserName; string Action; string? Detail }`
  - `NotificationAdminCountDto { NotificationChannelKind Channel; NotificationStatus Status; int Count }`
  - `NotificationAdminActionRequest { bool ConfirmDuplicate }`
  - `NotificationAdminActionResult { bool Success; string Message; NotificationAdminMessageDetailDto? Row; [JsonIgnore] NotificationAdminOutcome Outcome }` with `enum NotificationAdminOutcome { Ok, NotFound, Conflict, BadRequest }` (the controller maps it to 200 / 404 / 409 / 400).
  - List response: existing `PageResult<NotificationAdminMessageRowDto>` (`SPIC.Core/DTOs/LibraryDtos.cs`).
- `NotificationAdminAccess` (scoped, like `Spic.Infrastructure/Services/Telemetry/MetricsAccess.cs`): `Task LoadAsync(ClaimsPrincipal user, CancellationToken ct)`; `bool CanUse` = authentication type is not `NotifyKeys.Scheme` AND role is not Farmer AND (role Admin or SuperAdmin OR active designation with `RoleAccessPermissions.HasPage(roleAccess, PagePermission.NotificationAdmin)`); `string UserId`, `string UserName`. Test seam: `static bool Decide(string? authenticationType, AppRole? role, string? designationRoleAccess, bool designationActive)`.
- `NotificationAdminService` (scoped; ctor `AppDbContext db, IOptionsMonitor<NotificationOptions> options, IEnumerable<INotificationChannel> channels, ILogger<NotificationAdminService> log`):
  - `Task<PageResult<NotificationAdminMessageRowDto>> ListAsync(NotificationAdminQuery q, CancellationToken ct)` — newest `CreatedAt` first, then `Id`; `PageSize` clamped 1..100, `Page` >= 1; `Recipient` filter is a case-insensitive contains on the stored `Recipient` (`ToLower().Contains`, works on both providers), trimmed, ignored when blank, at most 200 chars; `FromUtc` inclusive, `ToUtc` exclusive on `CreatedAt`; `ClientId` filters `ClientId`; `SourceModule` exact. `SourceLabel` = client name when `ClientId` resolves, `"Deleted client <n>"` for an `ext:id:<n>` module with no client, else null. `Actions` = `NotificationAdminRules.ActionsFor(...)` names.
  - `Task<List<NotificationAdminCountDto>> CountsAsync(NotificationAdminQuery q, CancellationToken ct)` — same filters as the list EXCEPT `Status`, grouped by (Channel, Status).
  - `Task<List<string>> ModulesAsync(CancellationToken ct)` — distinct `SourceModule`, sorted.
  - `Task<NotificationAdminMessageDetailDto?> DetailAsync(Guid id, CancellationToken ct)` — history = audit rows for `("Message", id.ToString("D"))`, newest first; attachments without content.
  - `Task<NotificationAdminActionResult> ApplyAsync(Guid id, NotificationAdminMessageAction action, bool confirmDuplicate, string userId, string userName, CancellationToken ct)` — in one transaction: load the row with a row lock (`FromSqlRaw("SELECT * FROM \"NotificationMessages\" WHERE \"Id\" = {0} FOR UPDATE", id)` when `db.Database.IsNpgsql()`, a plain tracked load otherwise); not found -> `Success=false, Message="Message not found."` (controller maps to 404); Sending -> `"This message is being sent right now. Try again in a minute."` (409); sensitive -> `"Sensitive messages cannot be changed."` (400); rule refused -> `"This action is not available for a <Status> message."` (409); `ResendUnknown` without `confirmDuplicate` -> `"Confirm that the recipient may get this message twice."` (400). Effects:
    - Resend / ResendUnknown: `Status=Queued, AttemptCount=0, RequeueCount+1, NextAttemptAt=UtcNow, LockedUntil=null, ErrorCode=null, ErrorMessage=null`; if `ExpiresAt <= UtcNow` set it null (detail notes "expiry cleared").
    - MarkSent: `Status=Sent, LockedUntil=null, ErrorCode=MarkedSentCode, ErrorMessage=MarkedSentMessage`; `SentAt` left as is (unknown); attachment `Content` emptied (final state, like a real Sent).
    - Cancel: `Status=Skipped, LockedUntil=null, ErrorCode=CancelledCode, ErrorMessage=CancelledMessage`.
    - Audit row: `Action` name, `TargetType="Message"`, `Detail="<old> -> <new>"` (+ "; expiry cleared"). Commit. Success result carries the fresh detail. Log one Information line with id, action, user id (no recipient).

- [ ] **Step 1: Write failing tests** in `NotificationAdminTests` (in-memory db, like `NotificationEnqueueTests`' fixture):
  - `Rules_Matrix`: for every status x sensitive, `ActionsFor` equals the table above (sensitive always empty; Sending empty).
  - `Access_Decide`: Admin, SuperAdmin true with no designation; Farmer false even with a designation granting `NotificationAdmin.View`; MDO true only with an active designation holding `NotificationAdmin.View`; inactive designation false; authenticationType `"NotifyKey"` false even for Admin; null role without designation false.
  - `Permission_AppendedAtEnd`: `Enum.GetValues<PagePermission>()[^1] == PagePermission.NotificationAdmin` and `(int)NotificationAdmin == (int)ComplianceReports + 1`.
  - `AdminList_NewestFirstAndPaged`: 30 rows with distinct `CreatedAt`; page 2 size 10 returns rows 11..20 newest-first, `Total == 30`.
  - `AdminList_Filters`: status, channel, module, client id, date range (from inclusive / to exclusive) each narrow exactly; `PageSize` 1000 clamps to 100.
  - `AdminList_SensitiveSearchMatchesMaskedOnly`: sensitive row with `Recipient="******3210"`; search `"+919876543210"` finds nothing, `"3210"` finds it.
  - `AdminCounts_IgnoreStatusFilter`: counts with `Status=Failed` still return all statuses for the other filters.
  - `AdminAction_AllowedAndRefused`: for each of the 10 statuses and each action, apply to a fresh row: allowed ones succeed with the effects above and one audit row; refused ones return Conflict (Sending: the "being sent" message) and change nothing (no audit row).
  - `AdminAction_SensitiveRefused`: sensitive Failed row, every action -> BadRequest, unchanged.
  - `AdminAction_ResendUnknownNeedsConfirmation`: without confirm -> BadRequest; with confirm -> Queued, RequeueCount +1.
  - `AdminAction_ResendExpiredClearsPastExpiry`: Expired row with past `ExpiresAt` -> Queued, `ExpiresAt == null`, audit detail contains "expiry cleared"; a Failed row with a future `ExpiresAt` keeps it.
  - `AdminDetail_HistoryAndNoAttachmentContent`: after a resend, detail `History` has one entry with the user name; attachment shows size, DTO has no content property.
- [ ] **Step 2: Run; expect compile failure.**
- [ ] **Step 3: Implement** the Interfaces block (entity, EF config with the lengths above, rules, DTOs, access, service).
- [ ] **Step 4: Migration.** Start local PostgreSQL. `dotnet ef migrations add V46_NotificationAdmin ...`; `dotnet ef migrations script V44_Notifications V46_NotificationAdmin ... -o "$TEMP/v46.sql"`; read it: only `CREATE TABLE "NotificationAdminActions"`, its indexes and the history insert (no ALTER/DROP of existing tables). `dotnet ef database update V46_NotificationAdmin ...` against `spicone_dev` (bring it to V44 first if behind); confirm the table with `psql`.
- [ ] **Step 5: Full harness run with `SPIC_TEST_PG`**; baseline rule; commit by path `feat(notifications): admin permission, audit table V46, message queries and actions`.

---

### Task 3: PostgreSQL concurrency tests for admin actions

**Files:**
- Create: `SPIC.RegressionHarness/NotificationAdminPostgresTests.cs` (pattern of `NotificationQueuePostgresTests`: `SPIC_TEST_PG`, unique `SourceModule` per test, rows deleted in `Dispose`; prints `SKIP` only when the env var is missing)
- Modify: `SPIC.RegressionHarness/Program.cs`

**Interfaces:**
- Consumes: `NotificationAdminService.ApplyAsync` (Task 2), `PostgresNotificationQueue` with `AfterKindClaimed` hook and `NotificationClaim.RequeueCount` (Task 1).

- [ ] **Step 1: Write the tests:**
  - `AdminPg_CancelWaitsForClaimAndRefusesSending`: one due Queued row; claim with `AfterKindClaimed` hook that starts `ApplyAsync(Cancel)` on a second `AppDbContext`, waits 500 ms and checks the cancel task has NOT completed (blocked on the row lock), then returns; after the claim commits, the cancel result is Conflict with the "being sent" message; row is Sending; no audit row.
  - `AdminPg_CancelBeforeClaimWins`: cancel a Queued row, then claim: zero claims, row Skipped with `CANCELLED`.
  - `AdminPg_ConcurrentResendsApplyOnce`: one Failed row; 8 parallel `ApplyAsync(Resend)` on separate contexts; exactly one Ok, the rest Conflict ("not available for a Queued message"); `RequeueCount == 1`; one audit row.
  - `AdminPg_LateOldClaimCannotOverwriteResend`: WhatsApp row claimed (claim A); force the lock past and `RecoverStaleAsync` -> Unknown; `ApplyAsync(ResendUnknown, confirm)` -> Queued; claim B; `RecordAsync(A, Sent)` false; `RecordAsync(B, Failed)` true; row Failed.
  - `AdminPg_MarkSentStopsLateWrite`: Unknown via sweep; `MarkSent` -> Sent; `RecordAsync(A, Failed)` false; row stays Sent with `MARKED_SENT`.
- [ ] **Step 2: Run with `SPIC_TEST_PG`**; they pass against Task 1 + 2 code (if one fails, fix the service, not the test).
- [ ] **Step 3: Full harness run**; baseline rule; check `SELECT count(*) FROM "NotificationMessages"`, `"NotificationAdminActions"`, `"NotificationApiClients"`, `"NotificationDevices"` are 0 on `spicone_dev` (tests clean up; delete leftovers they made). Commit `test(notifications): admin actions against the dispatcher on PostgreSQL`.

---

### Task 4: API clients, devices, channel health and the controller

**Files:**
- Modify: `SpicAPI/Notifications/NotificationAdminService.cs`, `SPIC.Core/DTOs/NotificationAdminDtos.cs`
- Create: `SpicAPI/Controllers/NotificationAdminController.cs`
- Test: `SPIC.RegressionHarness/NotificationAdminApiTests.cs`

**Interfaces:**
- DTOs:
  - `NotificationAdminClientDto { int Id; string Name; string KeyPrefix; NotificationChannelKind[] AllowedChannels; bool AllowUserTargeting; string? FixedAudienceRole; string? FixedAudiencePermission; int RateLimitPerMinute; bool IsActive; DateTime CreatedAt; DateTime? LastUsedAt; DateTime? RevokedAt; int MessageCount }` — never `KeyHash`.
  - `NotificationAdminClientEditDto { string Name; NotificationChannelKind[] AllowedChannels; bool AllowUserTargeting; string? FixedAudienceRole; string? FixedAudiencePermission; int RateLimitPerMinute }` — Name 1..100 trimmed; RateLimit 1..10000; FixedAudienceRole must parse as `AppRole` and not Farmer when set; FixedAudiencePermission must parse as `PagePermission` when set; at least one channel. Invalid -> 400 with the first problem.
  - `NotificationAdminClientKeyDto { NotificationAdminClientDto Client; string Key; string Notice }` — `Notice = "Copy this key now. It is not stored and will not be shown again."`
  - `NotificationAdminDeviceDto { int Id; string UserId; string? UserName; NotificationDevicePlatform Platform; string? AppVersion; string? DeviceName; bool IsActive; DateTime CreatedAt; DateTime LastSeenAt; DateTime? DeactivatedAt; string? DeactivatedReason }` — no Token, no TokenHash.
  - `NotificationAdminDeviceQuery { string? User; NotificationDevicePlatform? Platform; bool? Active; int Page = 1; int PageSize = 25 }` — `User` matches user id exactly or user name / email contains (case-insensitive).
  - `NotificationAdminChannelHealthDto { NotificationChannelKind Channel; bool Enabled; bool Registered; bool Configured; string State }` where State is `"Ready"`, `"Switched off"`, `"Not configured"` or `"Not installed"`; plus `NotificationAdminHealthDto { bool DispatcherEnabled; List<NotificationAdminChannelHealthDto> Channels }`. Built only from `NotificationOptions.IsChannelEnabled`, the registered `INotificationChannel.Kind` / `IsConfigured` (wrapped in try/catch -> false). No config value is read into the DTO.
- Service additions: `ListClientsAsync`, `CreateClientAsync(edit, userId, userName)` -> key DTO (key from `NotifyKeys.Generate()`, store `Hash` + `Prefix`, `IsActive=true`), `UpdateClientAsync(id, edit, ...)`, `SetClientActiveAsync(id, bool active, ...)` (disable: `IsActive=false, RevokedAt=UtcNow`; enable: `IsActive=true, RevokedAt=null`), `RotateClientKeyAsync(id, ...)` -> key DTO (old key stops at once), `DeleteClientAsync(id, ...)` (row removed; messages keep `SourceModule`, FK sets `ClientId` null, so no key can read them through the outside door), `ListDevicesAsync(query)` -> `PageResult<NotificationAdminDeviceDto>` (newest `LastSeenAt` first), `DeactivateDeviceAsync(id, ...)` (active only: `IsActive=false, DeactivatedAt=UtcNow, DeactivatedReason="admin"`; already inactive -> Conflict), `HealthAsync()`. Each change writes one audit row (`TargetType` "Client" / "Device", `Detail` lists changed fields, never a key or hash).
- Controller `[ApiController] [Route("api/NotificationAdmin")] [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`; every action first `await _access.LoadAsync(User)` and returns `403 { success=false, message="You are not authorized to manage notifications." }` when `!CanUse`. Routes:
  - `GET messages` (query) / `GET messages/counts` (query) / `GET messages/modules` / `GET messages/{id:guid}` (404 when missing)
  - `POST messages/{id:guid}/resend` (body `NotificationAdminActionRequest`; Unknown rows go to `ResendUnknown`), `POST messages/{id:guid}/mark-sent`, `POST messages/{id:guid}/cancel` — outcome -> 200 / 404 / 409 / 400 with `NotificationAdminActionResult`.
  - `GET clients`, `POST clients`, `PUT clients/{id:int}`, `POST clients/{id:int}/enable`, `POST clients/{id:int}/disable`, `POST clients/{id:int}/rotate-key`, `DELETE clients/{id:int}`
  - `GET devices` (query), `POST devices/{id:int}/deactivate`
  - `GET health`
  - Responses that carry a key set `Cache-Control: no-store`.

- [ ] **Step 1: Write failing tests** in `NotificationAdminApiTests` (controller called directly with a `ClaimsPrincipal` in `ControllerContext`, in-memory db, as `NotificationOutsideApiTests` does):
  - `Auth_JwtSchemeOnly`: the controller's `AuthorizeAttribute.AuthenticationSchemes == JwtBearerDefaults.AuthenticationScheme`; no action has `[AllowAnonymous]`; every public action method is covered (reflection loop).
  - `Auth_FarmerAndKeyRefused`: Farmer principal -> 403 on list, resend, clients, devices, health; principal with authentication type `NotifyKey` and role Admin -> 403; principal with no identity -> 403.
  - `Auth_AdminAllowed`: Admin principal -> 200 on list and health.
  - `Clients_KeyShownOnce`: create -> response key starts `ntf_`, `NotifyKeys.Hash(key) == stored KeyHash`, stored row holds no plain key (no column equals the key); list DTO JSON contains neither the key nor the hash; rotate returns a new key, old hash gone; the audit rows' `Detail` contain neither key nor hash.
  - `Clients_EditValidation`: rate limit 0 -> 400; no channels -> 400; FixedAudienceRole "Farmer" -> 400; valid edit -> 200 and stored flags equal the chosen channels.
  - `Clients_DisableEnableDelete`: disable sets `IsActive=false` and `RevokedAt`; enable clears; delete leaves its messages with `ClientId == null` and `SourceModule == "ext:id:<id>"`; list shows label "Deleted client <id>".
  - `Devices_NoTokenAndDeactivate`: device DTO JSON has no `token`; deactivate sets reason `admin`; second deactivate -> 409.
  - `Health_NoSecrets`: options with a push channel enabled but unconfigured -> State "Not configured"; DTO JSON does not contain any configured secret test value.
- [ ] **Step 2: Run; expect failure.** **Step 3: Implement.** **Step 4: Full harness run with `SPIC_TEST_PG`**; baseline rule.
- [ ] **Step 5: Commit** `feat(notifications): admin API for messages, clients, devices and channel health`.

---

### Task 5: Web page

**Files:**
- Create: `SPIC.MauiBlazorApp.Shared/Services/NotificationAdminApi.cs` (conventions of `MetricsApi.cs`: failures toast and return null; actions return the server's `NotificationAdminActionResult` message, including on 400 / 409)
- Create: `SPIC.MauiBlazorApp.Shared/Pages/Admin/NotificationAdmin.razor` + `.razor.css` (`@page "/NotificationAdmin"`, layout of `Pages/Admin/Metrics.razor`: `PageHeader`, no-access `EmptyState`, tabs kept in `?tab=` — `messages` | `clients` | `devices` | `channels`)
- Create: `SPIC.MauiBlazorApp.Shared/Components/NotificationAdmin/NaMessagesTab.razor`, `NaMessageSheet.razor` (detail in `BottomSheet`), `NaClientsTab.razor`, `NaDevicesTab.razor`, `NaChannelsTab.razor`, `NaText.cs` (labels: status "NotSent" shows "Not sent"; channel names; local-time formatting)
- Modify: `Layout/NavMenu.razor`, `Components/Shell/MobileSidebar.razor` (entry after Metrics, `bi-bell`, label "Notifications", gated by `CanSeeMenu(PagePermission.NotificationAdmin)`, and added to the Settings group's visibility OR list and search terms), `Services/ShellNavigation.cs` (`new("NotificationAdmin", "Notifications", "bi-bell", "/NotificationAdmin", nameof(PagePermission.NotificationAdmin)) { Group = GroupAdminTools, MoreOnly = true }`), `SPIC.MauiBlazorApp.Web/Program.cs` and `SPIC.MauiBlazorApp/MauiProgram.cs` (`AddScoped<NotificationAdminApi>()`)

Page content:
- Messages: summary strip (per-status totals from `counts`, Unknown highlighted, click sets the status filter); filters (status, channel, module dropdown from `modules`, date from/to, recipient search; collapsed on phone); table on desktop, cards on phone (<= 767.98px) like Metrics; pager. Row opens the sheet: all detail fields, raw error text in a `<pre>`, HTML body as escaped text only (never `MarkupString`), history list, and the action buttons the row's `Actions` allow. Every action goes through `ConfirmDialog`; "Resend anyway" on Unknown shows: "This message may already have reached the recipient. Sending it again can deliver it twice. Send it again anyway?" and sends `confirmDuplicate=true`. Sensitive rows show "Sensitive message: content is not stored and it cannot be resent." and no buttons.
- API clients: list; create / edit form (name, channel checkboxes, user targeting, fixed audience role / permission, rate limit); after create or rotate, a panel showing the key once with a copy button and the notice, cleared when closed or the tab changes; enable / disable / rotate / delete each confirmed (delete text says messages stay).
- Devices: user search, platform, active filter; table/cards; deactivate confirmed.
- Channels: dispatcher state line ("Sending is switched off in this environment" when disabled) and one row per channel with its State badge.

- [ ] **Step 1: Build** `dotnet build SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Web` and `dotnet build SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared` with no new warnings in the new files.
- [ ] **Step 2: Harness**: add `NotificationAdminUiTests` with `Nav_EntryRegistered` (ShellNavigation has an entry for `/NotificationAdmin` keyed `NotificationAdmin`) and `Route_GuardedByPermission` (`RouteAccess.Decide` for an MDO whose designation lacks the key redirects away from `/NotificationAdmin`; with `NotificationAdmin.View` it allows; Admin allows), using the helpers `RouteAccessTests.cs` already uses. Full harness run with `SPIC_TEST_PG`; baseline rule.
- [ ] **Step 3: Commit** by path `feat(notifications): admin page for messages, API clients, devices and channels`.

---

### Task 6: Guide, full verification

- [ ] **Step 1:** `docs/notification-service.md`: replace "Creating a client key" (no screen yet) with a pointer to the screen; add "## Administrator's screen": who can open it (Admin / SuperAdmin, or a designation granted `NotificationAdmin`; never Farmer, never an API key), each tab, the action table (status -> actions), the Unknown rule and the duplicate warning, cancel = Skipped `CANCELLED`, mark-as-sent = Sent `MARKED_SENT`, resend clears a past expiry, sensitive rows read-only, key shown once / rotate / delete behaviour, device deactivation reason `admin`, channel health states, audit table `NotificationAdminActions` (kept indefinitely), migration `V46_NotificationAdmin`.
- [ ] **Step 2:** Full harness run with `SPIC_TEST_PG`: only the 9 baseline failures, no `SKIP`; the five notification tables plus `NotificationAdminActions` empty; stop PostgreSQL if this work started it.
- [ ] **Step 3:** Commit `docs(notifications): administrator's screen`.

---

## Rulings made where the design is silent (owner away)

1. Access: Admin / SuperAdmin roles, or an active designation granted `NotificationAdmin`; Farmer always refused; an `X-Notify-Key` principal always refused (JWT scheme named on the controller). Cost if wrong: a designation grant gives non-admin staff the screen; the owner controls that grant.
2. Cancel has no status of its own: a cancelled row becomes `Skipped` with `CANCELLED` (resendable). Cost: "Skipped" mixes switched-off channels and cancels; the error code tells them apart.
3. "Mark as sent" sets `Sent` with `MARKED_SENT`, leaves `SentAt` empty (the real time is unknown). Cost: reports counting `SentAt` miss these rows.
4. Resend is the same row (design 5.10), attempts reset, `RequeueCount` + 1; a past `ExpiresAt` is cleared. Cost: an administrator can deliver a time-limited message late; the audit row records it.
5. The dispatcher's write fence adds `RequeueCount` (Task 1). Cost: a small change to plan-1 SQL; during a rolling deploy an old replica still fences on `AttemptCount` only.
6. Audit in a new table `NotificationAdminActions` (migration `V46_NotificationAdmin`); the only existing audit (`DataExplorerAuditLogs`) is private to Data Explorer and created ad hoc. Kept indefinitely. Cost: one more table; the model snapshot will conflict textually with the unmerged V45 branch and must be regenerated at merge.
7. "Test send" (design 5.10) is not built: the task's list for this plan omits it. Cost: an administrator tests a channel by other means until a later plan.
8. Disable sets `RevokedAt`, enable clears it; rotate stops the old key at once (no overlap). Cost: a caller must switch keys in one step.
9. Message detail shows `AttemptCount`, `RequeueCount`, times and the admin history; there is no per-attempt table. Cost: individual past attempts' errors are not kept (only the last).
