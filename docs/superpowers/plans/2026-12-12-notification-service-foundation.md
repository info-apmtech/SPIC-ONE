# Notification Service Foundation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the single notification service's core (outbox, dispatcher, retry), its three existing channels (email, SMS, WhatsApp), the outside HTTP door and device registration, with no change yet to any live module.

**Architecture:** A new `SPIC.Notifications` class library exposes `INotificationService`. Requests become rows in `NotificationMessages` (PostgreSQL); a `BackgroundService` hosted in `SpicAPI` claims rows with `FOR UPDATE SKIP LOCKED` and hands each to an `INotificationChannel` plug-in. Outside systems call `POST /api/notifications/send` with an API key.

**Tech Stack:** .NET 10, EF Core 10 + Npgsql, MailKit 4.17.0, existing `SPIC.WhatsApp` and `Spic.Infrastructure\Services\Sms`, `SPIC.RegressionHarness` console tests.

**Spec:** `docs/superpowers/specs/2026-12-12-notification-service-design.md`. Read it before any task. Section numbers below refer to it.

**This is plan 1 of 4.** It covers spec section 6 steps 1 to 3. Later plans, each written when this one is done: (2) push channels FCM / APNs / web push / Windows, (3) admin screen, (4) moving modules over. Nothing in this plan changes Guest House, Welfare, Compliance, Publicity, Contact Us, Stock Reconciliation, Farmer OTP or IFMS behaviour.

## Global Constraints

- Branch: `feature/notification-service` (cut from `Satham` after the Compliance merge). `main` is stale; never use it.
- Target framework `net10.0`. No new infrastructure (no Service Bus, Redis, Hangfire, Quartz).
- All new timestamps are `DateTime.UtcNow`. Table and column names are default EF PascalCase.
- User ids are ASP.NET Identity strings (max length 450).
- Entities go in `SPIC.Core\Entities`; EF configuration in `Spic.Infrastructure\Data\AppDbContext.cs`; one migration named `V44_Notifications`, directly after `20261210195737_V43_Compliance`.
- Database work uses only the local database: `Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=1234`, exported as env var `ConnectionStrings__DefaultConnection`. `dotnet ef` needs `--context AppDbContext --project Spic.Infrastructure --startup-project SpicAPI`. Never run against the connection string in `appsettings.json` (a live server).
- No test calls a real provider. Tests are `internal static class XTests { public static void Run() }` in `SPIC.RegressionHarness`, using `Check.That` / `Check.Equal` / `Check.Throws`, registered by one line in `SPIC.RegressionHarness\Program.cs`.
- Run tests with: `dotnet run --project SPIC.RegressionHarness`. Baseline before this plan: `3809 passed, 9 failed`; the 9 are pre-existing page-permission failures (`OpenAccessRoutes`, `PagePermission` last member, `IfmsAutoImport` grant). A task passes when its new checks pass and the failure list is still exactly those 9.
- Retries: `Notifications:MaxRetries` default `5`; `Notifications:RetryDelaysMinutes` default `[1, 5, 30, 120, 360]`. After the last retry fails the status is `NotSent`.
- Email, SMS and WhatsApp keep reading their existing config sections (`Alerts:Email`, `Sms`, `WhatsApp`). Do not rename or move them.
- Never store an OTP code, password or token in `NotificationMessages`. Never log a full phone number.
- Nothing in the notification path may throw into a caller's request, except argument validation in `EnqueueAsync`.
- Commit after each task on `feature/notification-service`. Do not push. Do not deploy. End commit messages with `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`.
- The working tree has a staged `.gitignore` change and untracked `docs/ifms`, `docs/mail` that belong to the owner. Commit by explicit path only; never `git add -A` or `git commit -a`.
- Disk space is under 5 GB, so tasks run one at a time in this checkout, not in parallel worktrees. Tasks 4 to 8 are independent of each other and may be done in any order.

## Review Focus

1. **Two API replicas claim at the same moment**: each row must be sent once. Pinned in Task 3 (`Queue_TwoClaimersNeverShareARow`).
2. **Process dies between "Sending" and the provider's answer** on WhatsApp or SMS: the row must become `Unknown`, never resent. Pinned in Task 3 (`Queue_StaleWhatsAppBecomesUnknown`).
3. **Provider is down for hours**: a user's request that enqueues must still return quickly and succeed. Pinned in Task 2 (`Enqueue_DoesNotTouchAnyChannel`).
4. **Outside caller sends a huge or malformed request** (10,000 recipients, 5 MB body, unknown channel): refused with 400, nothing queued. Pinned in Task 7 (`Send_RejectsOversizedAndUnknown`).
5. **Phone numbers arrive in mixed shapes** (`9876543210`, `+91 98765 43210`, `09876543210`): one normalised recipient, so idempotency holds. Pinned in Task 2 (`Enqueue_NormalisesPhoneForIdempotency`).

---

## File Structure

```
SPIC.Core/Entities/Notifications.cs                     entities + enums (Task 1)
Spic.Infrastructure/Data/AppDbContext.cs                DbSets + config (Task 1)
Spic.Infrastructure/Migrations/*_V44_Notifications.cs   (Task 1)
SPIC.Notifications/
  SPIC.Notifications.csproj                             (Task 1)
  NotificationOptions.cs                                (Task 1)
  Abstractions/INotificationService.cs                  request / receipt / result models (Task 1)
  Abstractions/INotificationChannel.cs                  plug-in contract (Task 1)
  NotificationServiceExtensions.cs                      AddSpicNotifications (Task 1)
  Recipients/PhoneNumbers.cs                            normalise + mask (Task 2)
  Recipients/INotificationAudienceResolver.cs + impl    (Task 2)
  NotificationService.cs                                EnqueueAsync (Task 2), SendNowAsync (Task 3)
  Dispatch/RetryPolicy.cs                               (Task 3)
  Dispatch/INotificationQueue.cs, PostgresNotificationQueue.cs   (Task 3)
  Dispatch/NotificationProcessor.cs                     (Task 3)
  Dispatch/NotificationDispatcher.cs, NotificationSignal.cs      (Task 3)
  Channels/Email/EmailChannel.cs, EmailOptions.cs       (Task 4)
  Channels/Sms/SmsChannel.cs                            (Task 5)
  Channels/WhatsApp/WhatsAppChannel.cs, WhatsAppReceiptHandler.cs (Task 6)
  Retention/NotificationRetentionService.cs             (Task 9)
SpicAPI/Notifications/NotifyKeyAuthenticationHandler.cs (Task 7)
SpicAPI/Notifications/NotifyRateLimiter.cs              (Task 7)
SpicAPI/Controllers/NotificationsController.cs          send + status (Task 7), devices (Task 8)
SPIC.Core/DTOs/NotificationDtos.cs                      HTTP contracts (Tasks 7, 8)
SpicAPI/Program.cs, appsettings.json                    wiring (Task 9)
SPIC.RegressionHarness/Notification*Tests.cs            one file per task
```

---

### Task 1: Project, entities and migration

**Files:**
- Create: `SPIC.Notifications/SPIC.Notifications.csproj`, `NotificationOptions.cs`, `Abstractions/INotificationService.cs`, `Abstractions/INotificationChannel.cs`, `NotificationServiceExtensions.cs`
- Create: `SPIC.Core/Entities/Notifications.cs`
- Modify: `Spic.Infrastructure/Data/AppDbContext.cs`, `SpicOne.sln`, `SpicAPI/SpicAPI.csproj`, `SPIC.RegressionHarness/SPIC.RegressionHarness.csproj`, `SPIC.RegressionHarness/Program.cs`
- Create: `Spic.Infrastructure/Migrations/<timestamp>_V44_Notifications.cs`
- Test: `SPIC.RegressionHarness/NotificationModelTests.cs`

**Interfaces — Produces** (every later task uses these exact names):

```csharp
// SPIC.Core.Entities
public enum NotificationChannelKind { Email = 1, Sms = 2, WhatsApp = 3, Fcm = 4, Apns = 5, WebPush = 6, Windows = 7 }
public enum NotificationStatus { Queued = 0, Sending = 1, Sent = 2, Delivered = 3, Read = 4, Failed = 5, NotSent = 6, Skipped = 7, Expired = 8, Unknown = 9 }
public enum NotificationPriority { Normal = 0, High = 1 }
public enum NotificationDevicePlatform { Android = 1, iOS = 2, MacCatalyst = 3, Web = 4, Windows = 5 }
[Flags] public enum NotificationChannelFlags { None = 0, Email = 1, Sms = 2, WhatsApp = 4, Fcm = 8, Apns = 16, WebPush = 32, Windows = 64 }

public class NotificationMessage      // table NotificationMessages; columns exactly as spec 5.4
{ Guid Id; NotificationChannelKind Channel; string Recipient; string? TargetUserId; int? DeviceId;
  string Title; string? Body; string? HtmlBody; string? PayloadJson; string SourceModule; string? SourceKey;
  int? ClientId; NotificationStatus Status; NotificationPriority Priority; bool Sensitive;
  int AttemptCount; int RequeueCount; DateTime NextAttemptAt; DateTime? LockedUntil;
  string? ProviderMessageId; string? ErrorCode; string? ErrorMessage;
  DateTime CreatedAt; DateTime? SentAt; DateTime? DeliveredAt; DateTime? ReadAt; DateTime? ExpiresAt;
  List<NotificationAttachment> Attachments; }
public class NotificationAttachment   // NotificationAttachments
{ int Id; Guid MessageId; string FileName; string ContentType; byte[] Content; }
public class NotificationDevice       // NotificationDevices
{ int Id; string UserId; NotificationDevicePlatform Platform; string Token; string TokenHash;
  string? AppVersion; string? DeviceName; bool IsActive; DateTime CreatedAt; DateTime LastSeenAt;
  DateTime? DeactivatedAt; string? DeactivatedReason; }
public class NotificationApiClient    // NotificationApiClients
{ int Id; string Name; string KeyHash; string KeyPrefix; NotificationChannelFlags AllowedChannels;
  bool AllowUserTargeting; string? FixedAudienceRole; string? FixedAudiencePermission;
  int RateLimitPerMinute; bool IsActive; DateTime CreatedAt; DateTime? LastUsedAt; DateTime? RevokedAt; }
```

```csharp
// SPIC.Notifications.Abstractions
public sealed class NotificationRequest
{
    public List<string> UserIds { get; set; } = new();
    public List<string> EmailAddresses { get; set; } = new();
    public List<string> PhoneNumbers { get; set; } = new();
    public NotificationAudience? Audience { get; set; }
    public List<NotificationChannelKind> Channels { get; set; } = new();
    public bool AllPushChannels { get; set; }              // the spec's "Push" shorthand
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public string? HtmlBody { get; set; }
    public string? Route { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? ReplyToEmail { get; set; }
    public string? ReplyToName { get; set; }
    public List<string> Cc { get; set; } = new();
    public List<NotificationAttachmentInput> Attachments { get; set; } = new();
    public WhatsAppTemplateInput? WhatsAppTemplate { get; set; }
    public bool AllowWhatsAppFreeText { get; set; }
    public string SourceModule { get; set; } = "";
    public string? SourceKey { get; set; }
    public NotificationPriority Priority { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public bool Sensitive { get; set; }
    public int? ClientId { get; set; }
}
public sealed record NotificationAudience(string? Role, int? HqId, string? Permission);
public sealed record NotificationAttachmentInput(string FileName, string ContentType, byte[] Content);
public sealed record WhatsAppTemplateInput(string TemplateName, string LanguageCode, List<string> BodyParameters);
public sealed record NotificationReceipt(IReadOnlyList<Guid> MessageIds, int Created, int Requeued, int AlreadyPresent);
public sealed record NotificationSendResult(Guid MessageId, bool Success, string? Error, string? ProviderGeneratedCode);

public interface INotificationService
{
    Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default);
    Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default);
}

public enum ChannelOutcome { Sent, RetryableFailure, PermanentFailure, InvalidRecipient, NotConfigured }
public sealed record ChannelSendResult(ChannelOutcome Outcome, string? ProviderMessageId = null,
    string? ErrorCode = null, string? ErrorMessage = null, string? ProviderGeneratedCode = null);
public sealed record NotificationDelivery(NotificationMessage Message, NotificationPayload Payload,
    IReadOnlyList<NotificationAttachment> Attachments, string? SecretText);
public sealed class NotificationPayload   // serialised into PayloadJson
{ string? Route; Dictionary<string,string>? Data; string? ReplyToEmail; string? ReplyToName; List<string> Cc;
  WhatsAppTemplateInput? WhatsAppTemplate; bool AllowWhatsAppFreeText; }
public interface INotificationChannel
{
    NotificationChannelKind Kind { get; }
    bool IsConfigured { get; }
    bool ResendAfterCrash { get; }        // true: Email + push; false: WhatsApp, SMS
    Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct);
}

// SPIC.Notifications
public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";
    public bool DispatcherEnabled { get; set; } = true;
    public int MaxRetries { get; set; } = 5;
    public int[] RetryDelaysMinutes { get; set; } = { 1, 5, 30, 120, 360 };
    public int PollSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 20;
    public int LockSeconds { get; set; } = 120;
    public int PerChannelConcurrency { get; set; } = 4;
    public int RetentionDays { get; set; } = 180;
    public int SensitiveRetentionDays { get; set; } = 7;
    public int MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;
    public Dictionary<string, bool> ChannelEnabled { get; set; } = new();   // key = NotificationChannelKind name; missing = true for Email/Sms/WhatsApp, false for the rest
}
public static IServiceCollection AddSpicNotifications(this IServiceCollection services, IConfiguration config);
```

`AddSpicNotifications` binds `NotificationOptions` and registers every non-abstract `INotificationChannel` in the `SPIC.Notifications` assembly as a singleton (reflection scan), so later channel tasks never edit this file.

- [ ] **Step 1: Create the project.** `SPIC.Notifications.csproj` (`net10.0`, nullable, implicit usings, `FrameworkReference Microsoft.AspNetCore.App`, `PackageReference MailKit 4.17.0`, project references to `SPIC.Core`, `Spic.Infrastructure`, `SPIC.WhatsApp`). Add it to `SpicOne.sln`; reference it from `SpicAPI.csproj` and `SPIC.RegressionHarness.csproj`.
- [ ] **Step 2: Write the failing test** `NotificationModelTests.Run()`:

```csharp
Check.Equal("NotSent is the after-retries status", 6, (int)NotificationStatus.NotSent);
Check.Equal("MaxRetries defaults to 5", 5, new NotificationOptions().MaxRetries);
Check.That("default delays are 1,5,30,120,360", new NotificationOptions().RetryDelaysMinutes.SequenceEqual(new[] { 1, 5, 30, 120, 360 }));
// EF model (InMemory AppDbContext): unique index and table names
var et = db.Model.FindEntityType(typeof(NotificationMessage))!;
Check.Equal("table name", "NotificationMessages", et.GetTableName());
Check.That("unique (SourceModule, SourceKey, Channel, Recipient)", et.GetIndexes().Any(i => i.IsUnique &&
    i.Properties.Select(p => p.Name).SequenceEqual(new[] { "SourceModule", "SourceKey", "Channel", "Recipient" })));
Check.That("device TokenHash unique", db.Model.FindEntityType(typeof(NotificationDevice))!.GetIndexes().Any(i => i.IsUnique && i.Properties.Single().Name == "TokenHash"));
```

- [ ] **Step 3: Run it; expect a compile failure** (types do not exist).
- [ ] **Step 4: Add the entities, enums, abstractions and options** exactly as in Interfaces. In `AppDbContext`: four `DbSet`s and configuration: lengths per spec 5.4 (`Recipient` 200, `Title` 200, `SourceModule` 50, `SourceKey` 200, `ProviderMessageId` 200, `ErrorCode` 50, `ErrorMessage` 1000, user ids 450); `PayloadJson` column type `jsonb`; unique index `(SourceModule, SourceKey, Channel, Recipient)` with filter `"SourceKey" IS NOT NULL`; indexes `(Status, NextAttemptAt)`, `(ProviderMessageId)`, `(TargetUserId, CreatedAt)`, `(CreatedAt)`; attachments cascade on message delete; device FK on message `SetNull`; client FK `SetNull`; unique `NotificationDevices.TokenHash`; unique `NotificationApiClients.KeyHash`.
- [ ] **Step 5: Run the test; expect PASS.**
- [ ] **Step 6: Create the migration and dry-run it locally.**

```bash
export ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=1234"
dotnet ef migrations add V44_Notifications --context AppDbContext --project Spic.Infrastructure --startup-project SpicAPI
dotnet ef migrations script V43_Compliance V44_Notifications --context AppDbContext --project Spic.Infrastructure --startup-project SpicAPI -o "$TEMP/v44.sql"
```

Read `v44.sql`: it must contain only `CREATE TABLE` / `CREATE INDEX` for the four new tables and the history insert. No `ALTER` or `DROP` on any existing table. If `spicone_dev` is behind V43, run `database update` (same flags) to bring it up, then confirm the four tables exist with `psql`.
- [ ] **Step 7: Full harness run** (baseline rule in Global Constraints), then commit the listed files by path: `feat(notifications): project, entities and V44 migration`.

---

### Task 2: Enqueue

**Files:**
- Create: `SPIC.Notifications/NotificationService.cs`, `Recipients/PhoneNumbers.cs`, `Recipients/INotificationAudienceResolver.cs`, `Recipients/NotificationAudienceResolver.cs`
- Test: `SPIC.RegressionHarness/NotificationEnqueueTests.cs`

**Interfaces:**
- Consumes: everything from Task 1.
- Produces:

```csharp
public static class PhoneNumbers
{
    public static string? Normalize(string? raw, string defaultCountryCode = "91");  // digits only, E.164 without '+': "919876543210"; null if not 10 local digits (after stripping a leading 0 or country code)
    public static string Mask(string normalized);                                    // "********3210"
}
public interface INotificationAudienceResolver
{ Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct); }
public sealed class NotificationService : INotificationService   // EnqueueAsync here; SendNowAsync throws NotImplementedException until Task 3
```

`NotificationService` constructor takes `IServiceScopeFactory`, `INotificationAudienceResolver`, `IOptionsMonitor<NotificationOptions>`, `NotificationSignal` (Task 3 creates it; until then inject a nullable `Action? onEnqueued`), `ILogger`.

**Rules `EnqueueAsync` implements (spec 5.3):**
1. Validate: `Title` and `SourceModule` required; at least one channel (or `AllPushChannels`); at least one recipient or an audience; total attachment bytes ≤ `MaxAttachmentBytes`; WhatsApp needs a template unless `AllowWhatsAppFreeText`. Violations throw `ArgumentException`.
2. Expand recipients per channel: Email → `EmailAddresses` plus the email of each resolved user; Sms / WhatsApp → normalised `PhoneNumbers` plus each user's phone; push kinds → each user's active `NotificationDevices` of the matching platform (Android→Fcm, iOS and MacCatalyst→Apns, Web→WebPush, Windows→Windows), `Recipient = "device:" + device.Id`. A user with no address for a channel produces no row for that channel. Resolve user email / phone the way `WelfareWhatsAppNotifier` and `ComplianceNotifier` do today (read those two files).
3. One row per (channel, recipient). De-duplicate within the request.
4. Idempotency when `SourceKey` is set: look up the existing row for `(SourceModule, SourceKey, Channel, Recipient)`. Status `Failed`, `NotSent`, `Skipped`, `Expired` → same row back to `Queued`, `AttemptCount = 0`, `RequeueCount++`, `NextAttemptAt = now`, errors cleared; count as `Requeued`. Any other status → leave; count as `AlreadyPresent`. A unique-violation on insert (two callers racing) is caught and treated as `AlreadyPresent`.
5. `Sensitive`: `Body` and `HtmlBody` stored null; phone recipients stored masked; `SourceKey` forced null.
6. When `db` is passed, add to it and do **not** call `SaveChanges` (the caller commits). Otherwise use a new scope and save.
7. Never resolve or call any `INotificationChannel`.

- [ ] **Step 1: Write the failing tests** (InMemory `AppDbContext`, seeded users and devices):

```csharp
Enqueue_CreatesOneRowPerChannelAndRecipient   // 2 emails x [Email] + 1 phone x [Sms, WhatsApp] => 4 rows, all Queued
Enqueue_SameSourceKeyTwice_OneRow             // receipt 2: Created 0, AlreadyPresent 1
Enqueue_RequeuesFailedRow                     // set row Failed, AttemptCount 5 => after: Queued, AttemptCount 0, RequeueCount 1, same Id
Enqueue_RequeuesNotSentSkippedExpired         // each of the three
Enqueue_DoesNotRequeueSentOrUnknown
Enqueue_NormalisesPhoneForIdempotency         // "9876543210", "+91 98765 43210", "09876543210" => one row, Recipient "919876543210"
Enqueue_PushFansOutToActiveDevices            // user with Android + Web + one inactive device, AllPushChannels => Fcm row + WebPush row only
Enqueue_AudienceResolvedToUsers               // fake resolver returns 3 ids => rows for 3 users
Enqueue_SensitiveStoresNoBodyAndMasksPhone    // Body null, Recipient "********3210", SourceKey null
Enqueue_WithCallerDb_DoesNotSave              // rows are in db.ChangeTracker as Added; a fresh context sees 0
Enqueue_DoesNotTouchAnyChannel                // a channel fake whose SendAsync throws is registered; enqueue succeeds
Enqueue_RejectsOversizedAttachments           // 10 MB + 1 byte => ArgumentException
Enqueue_WhatsAppWithoutTemplateRejected
PhoneNumbers_Normalize_Table                  // null for "12345", "abcd", ""
```

- [ ] **Step 2: Run; expect compile failure.**
- [ ] **Step 3: Implement `PhoneNumbers`, the resolver** (role and HQ via the user / employee tables, permission via the existing effective-permission logic in `SPIC.Core/Entities/PageAuthorization.cs` and its callers) **and `NotificationService.EnqueueAsync`.**
- [ ] **Step 4: Run; expect PASS. Full harness run. Commit:** `feat(notifications): enqueue with idempotency, fan-out and audiences`.

---

### Task 3: Dispatcher, retries and send-now

**Files:**
- Create: `SPIC.Notifications/Dispatch/RetryPolicy.cs`, `INotificationQueue.cs`, `PostgresNotificationQueue.cs`, `NotificationProcessor.cs`, `NotificationDispatcher.cs`, `NotificationSignal.cs`
- Modify: `SPIC.Notifications/NotificationService.cs` (`SendNowAsync`, signal), `NotificationServiceExtensions.cs` (register these)
- Test: `SPIC.RegressionHarness/NotificationDispatchTests.cs`, `NotificationQueuePostgresTests.cs`

**Interfaces:**
- Consumes: Task 1 types; `NotificationService` from Task 2.
- Produces:

```csharp
public static class RetryPolicy
{
    // attemptCount = attempts already made (>= 1 after the first try). Returns null when no retry is left.
    public static DateTime? NextAttempt(int attemptCount, NotificationOptions o, DateTime utcNow);
}
public interface INotificationQueue
{
    Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lockFor, CancellationToken ct);
    Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct);
}
public sealed class NotificationProcessor
{
    public Task ProcessAsync(Guid messageId, CancellationToken ct);                       // loads row, sends, records
    public Task<ChannelSendResult> SendAndRecordAsync(NotificationMessage m, string? secretText, CancellationToken ct);
}
public sealed class NotificationSignal { public void Notify(); public Task WaitAsync(TimeSpan max, CancellationToken ct); }
public sealed class NotificationDispatcher : BackgroundService
```

**Retry arithmetic (owner's rule: 5 retries, then Not sent).** The first try is attempt 1. With `MaxRetries = 5` there are at most 6 attempts. After failed attempt *n* (1-based): if `n <= MaxRetries`, `NextAttemptAt = now + RetryDelaysMinutes[min(n-1, last)]` and status `Queued`; if `n > MaxRetries`, status `NotSent`.

`AttemptCount` is incremented by the queue at claim time (see the SQL below), never by the processor. In the InMemory processor tests, simulate a claim by setting `Status = Sending` and incrementing `AttemptCount` before each `ProcessAsync` call. `SendNowAsync` writes its row with `AttemptCount = 1`.

**Processor outcomes:**

| Channel result | Row becomes |
|---|---|
| `Sent` | `Sent`, `SentAt = now`, `ProviderMessageId`, attachments' `Content` deleted |
| `RetryableFailure` | per retry arithmetic; `ErrorCode` / `ErrorMessage` kept (truncated to column length) |
| `PermanentFailure` | `Failed` |
| `InvalidRecipient` | `Failed`; if `DeviceId` set, that device `IsActive = false`, `DeactivatedReason = ErrorCode` |
| `NotConfigured`, channel disabled in `ChannelEnabled`, or no plug-in registered for the kind | `Skipped`, `ErrorMessage` says which |
| channel throws | treated as `RetryableFailure` |
| `ExpiresAt` passed before send | `Expired`, channel not called |

**Queue SQL (`PostgresNotificationQueue.ClaimBatchAsync`)**, one statement:

```sql
UPDATE "NotificationMessages" m
SET "Status" = 1, "LockedUntil" = now() AT TIME ZONE 'utc' + @lock, "AttemptCount" = m."AttemptCount" + 1
WHERE m."Id" IN (
    SELECT "Id" FROM "NotificationMessages"
    WHERE "Status" = 0 AND "NextAttemptAt" <= now() AT TIME ZONE 'utc'
    ORDER BY "Priority" DESC, "NextAttemptAt"
    LIMIT @batch
    FOR UPDATE SKIP LOCKED)
RETURNING m."Id";
```

`RecoverStaleAsync`: rows with `Status = Sending` and `LockedUntil < now` → `Queued` (with `NextAttemptAt = now`) when the channel is in `resendableKinds`, otherwise `Unknown` with `ErrorMessage = "Process stopped while sending; not resent automatically."`.

**Dispatcher loop:** if `DispatcherEnabled` is false, idle. Otherwise: `RecoverStaleAsync` (resendable = kinds whose plug-in has `ResendAfterCrash`), `ClaimBatchAsync`, process the batch with at most `PerChannelConcurrency` in flight per channel kind, then `NotificationSignal.WaitAsync(PollSeconds)` unless the batch was full. All exceptions are logged and swallowed; the loop never exits except on shutdown.

**`SendNowAsync` (spec 5.9):** exactly one channel and one recipient, else `ArgumentException`. Writes the row as `Sending` (rules of Task 2, including `Sensitive`), calls `SendAndRecordAsync` inline with `secretText`, returns `NotificationSendResult` (carrying `ProviderGeneratedCode`). A failure is recorded as `Failed`; it is never retried by the dispatcher.

- [ ] **Step 1: Write failing tests, InMemory + fake channel** (`NotificationDispatchTests`):

```csharp
Retry_FirstFiveFailuresReschedule   // n=1..5 => now+1m, +5m, +30m, +120m, +360m
Retry_SixthFailureIsNull            // n=6 => null
Retry_ReadsMaxRetriesFromOptions    // MaxRetries=2 => n=3 is null; delays array shorter than MaxRetries reuses last delay
Process_Sent_RecordsProviderIdAndClearsAttachmentContent
Process_Retryable_RequeuesWithDelay
Process_AfterFiveRetries_IsNotSent  // drive 6 failures; final Status == NotSent, AttemptCount == 6
Process_Permanent_IsFailed
Process_InvalidRecipient_DeactivatesDevice
Process_ChannelDisabled_IsSkipped   // ChannelEnabled["Email"] = false
Process_NoPluginForKind_IsSkipped   // Fcm row, no Fcm plug-in registered
Process_ChannelThrows_IsRetryable_AndDoesNotThrow
Process_Expired_NotSent_ChannelNotCalled
SendNow_ReturnsProviderCode_AndStoresNoSecret   // secretText "123456" appears in no column of the row
SendNow_MoreThanOneRecipient_Throws
```

- [ ] **Step 2: Write failing tests, real PostgreSQL** (`NotificationQueuePostgresTests`). They read env var `SPIC_TEST_PG`; when it is unset they print `  SKIP  notification queue (SPIC_TEST_PG not set)` and return. Each test inserts rows with a unique `SourceModule = "test-" + Guid` and deletes them at the end.

```csharp
Queue_ClaimsOnlyDueQueuedRows        // future NextAttemptAt and Sent rows are not returned
Queue_HighPriorityFirst
Queue_TwoClaimersNeverShareARow      // 200 rows, two tasks claiming batches of 20 in a loop on separate connections: union == 200, intersection empty
Queue_StaleEmailIsRequeued           // Sending, LockedUntil in the past, Email => Queued
Queue_StaleWhatsAppBecomesUnknown    // same for WhatsApp and Sms => Unknown
Queue_FreshLockIsLeftAlone
```

- [ ] **Step 3: Run both; expect compile failure.**
- [ ] **Step 4: Implement the six files and `SendNowAsync`; register in `AddSpicNotifications`** (`INotificationService` scoped, queue scoped, processor scoped, signal singleton; the hosted service is registered in Task 9, not here).
- [ ] **Step 5: Run with `SPIC_TEST_PG` set to the local `spicone_dev` connection string; expect PASS and no SKIP line.** Full harness run. Commit: `feat(notifications): dispatcher, retry policy and send-now`.

---

### Task 4: Email channel

**Files:**
- Create: `SPIC.Notifications/Channels/Email/EmailChannel.cs`, `EmailOptions.cs`, `IEmailTransport.cs`, `MailKitEmailTransport.cs`
- Test: `SPIC.RegressionHarness/NotificationEmailChannelTests.cs`

**Interfaces:**
- Consumes: `INotificationChannel`, `NotificationDelivery`, `ChannelSendResult`.
- Produces: `EmailChannel` (`Kind = Email`, `ResendAfterCrash = true`); `EmailOptions` bound to section `"Alerts:Email"` with the same property names as `SpicAPI/Services/ContactUsMailOptions.cs` (`Host`, `Port`, `UseStartTls`, `UserName`, `Password`, `FromAddress`, `FromName`); `interface IEmailTransport { Task SendAsync(MimeMessage message, EmailOptions options, CancellationToken ct); }`.

`EmailChannel` builds the `MimeMessage` (From, To = `Message.Recipient`, Cc and Reply-To from payload, subject = `Title`, HTML body = `HtmlBody`, else plain `Body`, attachments). `MailKitEmailTransport` connects exactly as `ContactUsMailService` does today (read lines 74-86 for the TLS and auth choices) with a 30 s timeout. Do not modify or delete `ContactUsMailService` or `ComplianceMailService`; plan 4 retires them.

Outcome mapping: `IsConfigured` false when `Host` or `FromAddress` is empty → `NotConfigured`. Unparseable recipient address → `InvalidRecipient`. SMTP 5xx recipient or content refusal (`SmtpCommandException` with status ≥ 500) → `PermanentFailure`. Authentication failure, connection, timeout, 4xx → `RetryableFailure`.

- [ ] **Step 1: Failing tests** with a recording `IEmailTransport` fake:

```csharp
Email_NotConfigured_WhenHostEmpty
Email_BuildsMessage_SubjectHtmlReplyToCcAttachment   // inspect the recorded MimeMessage
Email_PlainBodyWhenNoHtml
Email_BadAddress_IsInvalidRecipient                  // "not-an-email"
Email_Smtp550_IsPermanent, Email_Smtp451_IsRetryable, Email_Timeout_IsRetryable, Email_AuthFailure_IsRetryable
Email_NeverPutsPasswordInError                       // ErrorMessage does not contain the configured password
```

- [ ] **Step 2: Run; fail. Step 3: implement. Step 4: run; PASS; full harness. Commit:** `feat(notifications): email channel`.

---

### Task 5: SMS channel

**Files:**
- Modify: `SPIC.Core/Interfaces/ISmsSender.cs`, `Spic.Infrastructure/Services/Sms/Msg91SmsSender.cs`, `ApmGatewaySmsSender.cs`, `LogSmsSender.cs`, `SmsOptions.cs`
- Create: `SPIC.Notifications/Channels/Sms/SmsChannel.cs`
- Test: `SPIC.RegressionHarness/NotificationSmsChannelTests.cs`

**Interfaces:**
- Produces: a new member on `ISmsSender`:

```csharp
/// General (non-OTP) text. templateId is the provider's approved template; variables fill it.
Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default);
```

- `Msg91SmsSender.SendTextAsync`: same Flow API call as `SendOtpAsync` with `templateId` (required; without it return `new SmsSendResult(false, "MSG91 needs an approved template id")`) and `variables` as the recipient's fields.
- `ApmGatewaySmsSender.SendTextAsync`: returns `new SmsSendResult(false, "The APM gateway sends OTP only")`. Its registration endpoint cannot send free text.
- `LogSmsSender.SendTextAsync`: logs length and masked phone only, returns `Ok`.
- `SmsChannel` (`Kind = Sms`, `ResendAfterCrash = false`): when `delivery.SecretText` is set, calls `SendOtpAsync(localPhone, SecretText)` and passes `ProviderGeneratedCode` through; otherwise `SendTextAsync(localPhone, Body, Data["smsTemplateId"], Data)`. `localPhone` is the 10-digit form (strip the `91` prefix), because `ISmsSender` expects bare 10 digits. `IsConfigured` is false when `ISmsSender.DeliversRealSms` is false **and** the host environment is Production (keeps the existing "never the Log provider in production" rule).
- Outcome: `Success` → `Sent`; error text from the two fixed refusals above → `PermanentFailure`; anything else → `RetryableFailure`.

`SendOtpAsync` and every existing test in `FarmerOtpApmGatewayTests.cs` stay unchanged and green.

- [ ] **Step 1: Failing tests** with a fake `ISmsSender`:

```csharp
Sms_Otp_UsesSendOtp_AndReturnsProviderCode
Sms_Text_PassesTemplateIdAndVariables
Sms_StripsCountryCodeTo10Digits          // recipient "919876543210" => sender receives "9876543210"
Sms_ApmGatewayText_IsPermanentFailure
Sms_Msg91WithoutTemplate_IsPermanentFailure
Sms_LogProviderInProduction_NotConfigured
Sms_ResendAfterCrash_IsFalse
```

- [ ] **Step 2 to 4: fail, implement, PASS, full harness. Commit:** `feat(notifications): SMS channel and general text send`.

---

### Task 6: WhatsApp channel and receipts

**Files:**
- Create: `SPIC.Notifications/Channels/WhatsApp/WhatsAppChannel.cs`, `WhatsAppReceiptHandler.cs`
- Test: `SPIC.RegressionHarness/NotificationWhatsAppChannelTests.cs`

**Interfaces:**
- Consumes: `IWhatsAppService.SendTemplateAsync(WhatsAppTemplateMessageRequest, CancellationToken)`, `SendTextAsync(WhatsAppTextMessageRequest, CancellationToken)`, `WhatsAppMessageResponse { Success, MessageId, HttpStatusCode, ErrorCode, ErrorMessage }`, `IWhatsAppEventHandler { OnMessageReceivedAsync(WhatsAppIncomingMessage, CancellationToken); OnStatusUpdatedAsync(WhatsAppStatusUpdate, CancellationToken) }`, `WhatsAppDeliveryState { Sent, Delivered, Read, Failed, Other }`.
- Produces: `WhatsAppChannel` (`Kind = WhatsApp`, `ResendAfterCrash = false`); `WhatsAppReceiptHandler : IWhatsAppEventHandler`.

`WhatsAppChannel`: `IWhatsAppService` is scoped, so resolve it from a new scope per send. Template present → `SendTemplateAsync`; else if `AllowWhatsAppFreeText` → `SendTextAsync`; else `PermanentFailure` ("template required"). `IsConfigured` mirrors `WhatsAppOptions.CanSend`. Mapping: `Success` → `Sent` with `MessageId`; HTTP 429 or ≥ 500 or no HTTP status (network, timeout) → `RetryableFailure`; Meta error codes 131026 (not on WhatsApp) and 131021 / 100 with an invalid-parameter recipient → `InvalidRecipient`; other 4xx → `PermanentFailure`. Check the current Meta Cloud API error-code list (Context7 or Meta docs) before fixing the code table; record the codes used in a comment.

`WhatsAppReceiptHandler.OnStatusUpdatedAsync`: find the row by `ProviderMessageId`; `Delivered` → status `Delivered`, `DeliveredAt`; `Read` → `Read`, `ReadAt` (and `DeliveredAt` if empty); `Failed` → `Failed` with the error. Status only moves forward (`Sent` < `Delivered` < `Read`); a late `Delivered` after `Read` changes nothing. A row in `Unknown` is moved by a receipt. An unknown message id is ignored without error (old Guest House rows will not be found). `OnMessageReceivedAsync` logs, as today. It is registered in Task 9 **before** `AddWhatsAppIntegration`, which uses `TryAddSingleton`.

- [ ] **Step 1: Failing tests** (fake `IWhatsAppService`, InMemory db):

```csharp
WhatsApp_Template_Sent_StoresWamid
WhatsApp_NoTemplate_NoFreeTextFlag_IsPermanent
WhatsApp_FreeText_WhenAllowed
WhatsApp_429_And_500_And_Network_AreRetryable
WhatsApp_NotOnWhatsApp_IsInvalidRecipient
WhatsApp_Other400_IsPermanent
WhatsApp_ResendAfterCrash_IsFalse
Receipt_Delivered_Then_Read_MovesForward
Receipt_DeliveredAfterRead_ChangesNothing
Receipt_Failed_RecordsError
Receipt_MovesUnknownRowToDelivered
Receipt_UnknownMessageId_IsIgnored
```

- [ ] **Step 2 to 4: fail, implement, PASS, full harness (the existing `WhatsAppTests`, `GuestHouseWhatsAppNotificationTests`, `WelfareWhatsAppNotificationTests` must be untouched and green). Commit:** `feat(notifications): WhatsApp channel and delivery receipts`.

---

### Task 7: Outside door (API key, send, status)

**Files:**
- Create: `SpicAPI/Notifications/NotifyKeyAuthenticationHandler.cs`, `NotifyRateLimiter.cs`, `NotifyKeys.cs`, `SpicAPI/Controllers/NotificationsController.cs`, `SPIC.Core/DTOs/NotificationDtos.cs`
- Test: `SPIC.RegressionHarness/NotificationOutsideApiTests.cs`

**Interfaces:**
- Consumes: `INotificationService.EnqueueAsync`, `NotificationApiClient`.
- Produces:

```csharp
public static class NotifyKeys
{
    public const string Scheme = "NotifyKey";
    public const string Header = "X-Notify-Key";
    public const string ClientIdClaim = "notify_client_id";
    public static (string Key, string Hash, string Prefix) Generate();   // key = "ntf_" + 32 random bytes base64url; hash = SHA-256 hex; prefix = first 8 chars
    public static string Hash(string key);
}
// DTOs (SPIC.Core.DTOs)
public sealed class NotificationSendDto   // mirrors NotificationRequest minus: Sensitive, ClientId, AllowWhatsAppFreeText, Attachments' raw bytes (base64 string instead); plus bool ToMyAudience
public sealed class NotificationSendResponseDto { List<Guid> MessageIds; int Created; int Requeued; int AlreadyPresent; }
public sealed class NotificationStatusDto { Guid Id; string Channel; string Status; int AttemptCount; DateTime CreatedAt; DateTime? SentAt; DateTime? DeliveredAt; string? ErrorCode; string? ErrorMessage; }
```

Endpoints on `NotificationsController` (`[Route("api/notifications")]`):
- `POST send`: `[Authorize(AuthenticationSchemes = NotifyKeys.Scheme)]`
- `GET {id:guid}`: same scheme; 404 unless the row's `ClientId` is the caller's.

Rules:
1. Handler: missing header → no result; unknown, inactive or revoked key → fail (401). Compare by hash lookup. Sets `LastUsedAt` at most once a minute per client.
2. Every requested channel must be in the client's `AllowedChannels`, else 403 naming the channel.
3. `UserIds` or `Audience` need `AllowUserTargeting`, else 403. `ToMyAudience` needs a fixed audience on the client, else 400; it replaces any recipients in the body.
4. Limits (400 on breach): ≤ 100 recipients in total, `Title` ≤ 200, `Body` ≤ 4,000, `HtmlBody` ≤ 200,000, attachments ≤ `MaxAttachmentBytes`, request body ≤ 12 MB (`[RequestSizeLimit]`), channel names must parse.
5. WhatsApp from outside always needs a template (`AllowWhatsAppFreeText` is never set).
6. Rate limit: `NotifyRateLimiter` (singleton, in-memory fixed one-minute window per client id) → 429 past `RateLimitPerMinute`. It is per replica; with two replicas the effective ceiling is up to double. Accepted, documented in a comment.
7. `SourceModule` is forced to `"ext:" + client.Name`; `ClientId` set from the claim.
8. The global `FarmerDenyByDefaultFilter` only acts on farmer JWTs; confirm with a test that a `NotifyKey` principal passes it.

- [ ] **Step 1: Failing tests** (controller + handler constructed directly, InMemory db, fake `INotificationService` recording requests):

```csharp
Keys_GenerateAndHash_RoundTrip           // Hash(Generate().Key) == Generate().Hash; prefix is first 8 chars; key never equals hash
Auth_NoHeader_NoResult, Auth_UnknownKey_Fails, Auth_RevokedKey_Fails, Auth_ValidKey_SetsClientIdClaim
Send_ChannelNotAllowed_403
Send_UserIdsWithoutUserTargeting_403
Send_ToMyAudience_UsesClientFixedAudience
Send_ForcesSourceModuleAndClientId       // body SourceModule "GuestHouse" is ignored => "ext:ifms"
Send_RejectsOversizedAndUnknown          // 101 recipients; Title 201 chars; Body 4001; channel "Pigeon"; each => 400 and service not called
Send_WhatsAppWithoutTemplate_400
Send_RateLimited_429_AfterLimit          // RateLimitPerMinute 3 => 4th call 429
Status_OtherClientsMessage_404
Status_ReturnsStateOfOwnMessage
```

- [ ] **Step 2 to 4: fail, implement, PASS, full harness. Commit:** `feat(notifications): outside send and status API with API keys`.

---

### Task 8: Device registration

**Files:**
- Modify: `SpicAPI/Controllers/NotificationsController.cs`, `SPIC.Core/DTOs/NotificationDtos.cs`
- Test: `SPIC.RegressionHarness/NotificationDeviceTests.cs`

**Interfaces — Produces:**

```csharp
public sealed class RegisterDeviceDto { string Platform; string Token; string? AppVersion; string? DeviceName; }
public sealed class DeviceDto { int Id; string Platform; string? DeviceName; DateTime LastSeenAt; }
```

Endpoints (default JWT scheme, `[Authorize]`, user id from `ClaimTypes.NameIdentifier`):
- `POST devices` → `DeviceDto`. `TokenHash` = SHA-256 hex of `Token`. Existing hash: update `UserId` (moves the device to the caller), `LastSeenAt`, `AppVersion`, `DeviceName`, `IsActive = true`, clear deactivation fields. New hash: insert. Unique-violation race → re-read and update.
- `GET devices` → the caller's active devices.
- `DELETE devices/{id}` → deactivate (`DeactivatedReason = "user"`); 404 if not the caller's.
- Validation: `Platform` must parse to `NotificationDevicePlatform`; `Token` 1 to 8,192 characters. The token is never returned by any endpoint and never logged.
- Decide whether farmers may register devices: mark the three actions `[FarmerAccess]` (farmers use the same app and should receive push).

- [ ] **Step 1: Failing tests:**

```csharp
Device_Register_New_Creates
Device_Register_SameTokenSameUser_UpdatesLastSeen_OneRow
Device_Register_SameTokenOtherUser_MovesDevice
Device_Register_ReactivatesDeactivated
Device_Register_BadPlatformOrEmptyOrHugeToken_400
Device_List_OnlyOwnActive_AndNoTokenInDto        // DeviceDto has no Token property (reflection)
Device_Delete_OtherUsers_404
Device_Delete_Own_Deactivates
```

- [ ] **Step 2 to 4: fail, implement, PASS, full harness. Commit:** `feat(notifications): device registration endpoints`.

---

### Task 9: Retention, wiring and an end-to-end local check

**Files:**
- Create: `SPIC.Notifications/Retention/NotificationRetentionService.cs`
- Modify: `SpicAPI/Program.cs`, `SpicAPI/appsettings.json`, `SpicAPI/appsettings.Development.json`
- Create: `docs/notification-service.md`
- Test: `SPIC.RegressionHarness/NotificationWiringTests.cs`

**Interfaces — Produces:** `NotificationRetentionService : BackgroundService` with `public static Task<int> PurgeAsync(AppDbContext db, NotificationOptions o, DateTime utcNow, CancellationToken ct)`: deletes rows in a final state with `CreatedAt` older than `RetentionDays`, and `Sensitive` rows older than `SensitiveRetentionDays`. Same startup-delay and 24-hour timer shape as `SpicAPI/Services/TrackingRetentionCleanupService.cs`.

**`Program.cs` wiring**, next to the existing SMS / WhatsApp registrations (around line 117):

```csharp
builder.Services.AddSingleton<IWhatsAppEventHandler, WhatsAppReceiptHandler>();   // BEFORE AddWhatsAppIntegration (it uses TryAdd)
builder.Services.AddSpicNotifications(builder.Configuration);
builder.Services.AddHostedService<NotificationDispatcher>();
builder.Services.AddHostedService<NotificationRetentionService>();
builder.Services.AddSingleton<NotifyRateLimiter>();
```

and on the existing `AddAuthentication(...)` chain: `.AddScheme<AuthenticationSchemeOptions, NotifyKeyAuthenticationHandler>(NotifyKeys.Scheme, null)`. The default scheme stays JWT.

**`appsettings.json`**: add

```json
"Notifications": {
  "DispatcherEnabled": true,
  "MaxRetries": 5,
  "RetryDelaysMinutes": [ 1, 5, 30, 120, 360 ],
  "PollSeconds": 5,
  "BatchSize": 20,
  "RetentionDays": 180,
  "SensitiveRetentionDays": 7,
  "ChannelEnabled": { "Email": true, "Sms": true, "WhatsApp": true, "Fcm": false, "Apns": false, "WebPush": false, "Windows": false }
}
```

Do not touch any other section, and do not add or change any secret.

- [ ] **Step 1: Failing tests:**

```csharp
Retention_DeletesOldFinalRows_KeepsQueuedAndRecent
Retention_DeletesSensitiveAfter7Days
Wiring_ProgramRegistersReceiptHandlerBeforeWhatsAppIntegration   // source-text check on Program.cs, like the existing "wiring" checks in GuestHouseWhatsAppNotificationTests
Wiring_AppsettingsHasMaxRetries5                                 // parse SpicAPI/appsettings.json
Wiring_DiResolves_ServiceQueueProcessorAndThreeChannels          // build a ServiceCollection with AddSpicNotifications + InMemory db
```

- [ ] **Step 2 to 4: fail, implement, PASS, full harness.**
- [ ] **Step 5: End-to-end check against local `spicone_dev`.** With `ConnectionStrings__DefaultConnection` exported to the local string and `ASPNETCORE_ENVIRONMENT=Development`, start the API (`dotnet run --project SpicAPI --urls http://localhost:5199`) in the background. With `psql`, insert one `NotificationApiClients` row (hash from a small C# script or `sha256sum` of a key you choose; allow Email only). Before starting the API, switch the email channel off for this run with env var `Notifications__ChannelEnabled__Email=false`, so nothing leaves the machine. Then:

```bash
curl -s -X POST http://localhost:5199/api/notifications/send -H "X-Notify-Key: <key>" -H "Content-Type: application/json" \
  --data '{"emailAddresses":["dev@example.invalid"],"channels":["Email"],"title":"Local check","body":"hello","sourceKey":"e2e-1"}'
```

Expected: 200 with one message id; within 10 seconds `GET /api/notifications/<id>` reports `Skipped` (email channel switched off). Repeat the same POST: `alreadyPresent`/`requeued` reflects the Skipped-row requeue rule (`requeued: 1`). A wrong key returns 401. Stop the API (only the process you started) and delete the test rows.
- [ ] **Step 6: Write `docs/notification-service.md`**: how to call `EnqueueAsync` from a module (one example), the outside API (request, response, status values, limits), how to create a client key, the `Notifications` config keys, and the meaning of each status including "Not sent" (`NotSent`) and `Unknown`. Under 150 lines.
- [ ] **Step 7: Commit:** `feat(notifications): retention, wiring and docs`.

---

## After this plan

- The owner dry-runs `V44_Notifications` and deploys when ready; it only adds tables, and no live module calls the service yet, so the deploy is inert apart from the idle dispatcher.
- Plan 2 (push channels) needs the items in spec section 7 from the owner.
