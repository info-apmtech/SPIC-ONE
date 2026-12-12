# SPIC ONE Notification Service: Design

Date: 2026-12-12
Status: approved by the owner 2026-12-12

## 1. Intent

Today every module that needs to tell someone something has built its own sender. There are four SMTP senders, an OTP-only SMS sender, two WhatsApp stacks, and two in-app bell tables. Nothing retries, almost nothing is logged, and FCM, APNs, web push and Windows notifications do not exist.

We want **one notification service** that owns every outbound channel, so that every module and every outside system sends through one door, with one log, one retry rule and one place to look when a message did not arrive.

## 2. Goals, non-goals, anti-goals

**Goals**

1. One library (`SPIC.Notifications`) with one send call that every module uses.
2. Seven channels behind it: email, SMS, WhatsApp, FCM (Android), APNs (iOS / Mac Catalyst), web push (browser), Windows.
3. Every send is saved first, then delivered by a background dispatcher with retries; its status is recorded and visible.
4. Outside systems can send through an authenticated HTTP endpoint.
5. Existing email, SMS and WhatsApp code is moved in and reused, not rewritten.
6. Existing modules (Guest House, Welfare, Compliance, Contact Us, Stock Reconciliation, Farmer OTP, IFMS automation) are moved onto the service one at a time, each behind a switch.
7. An admin screen lists every notification with status and error, and can resend.

**Non-goals (this version)**

- Unifying the two in-app bell tables (`PublicityNotifications`, `ComplianceNotifications`). They keep their tables, endpoints and polling. They gain push through the service; nothing else about them changes.
- Per-user notification preferences or opt-out screens.
- A template editor. Callers pass ready content, or a WhatsApp template name plus parameters.
- Inbound messaging (replying to WhatsApp or SMS).
- Moving IFMS alert **email** off the VPS. It keeps its own SMTP sender, its DB-stored settings and its attachments.
- A separately deployed notification service. (Decided: it runs inside the existing API.)
- Marketing or bulk campaign sending.
- The separate IFMS Relay Android app. It is paired by device key, not user login, and would need its own Firebase app. It keeps polling.
- IFMS alert **WhatsApp**. It is switched off today and sends free text through a different gateway; it stays as it is.

**Anti-goals (would make this a failure even if it works)**

- A user's request fails or slows down because a notification provider is down.
- A message is delivered twice because two API replicas picked up the same row.
- An OTP code, password or access token is stored in the notification log.
- A production deploy that changes behaviour of a live module without a switch to turn it back.
- An outside caller can send to anyone, on any channel, without limit.

## 3. Constraints

- .NET 10, PostgreSQL (Npgsql EF 10), default `public` schema, PascalCase quoted table names.
- Hosted on Azure Container Apps; the API runs **1 to 2 replicas**, so background work must be safe when run twice at once.
- No Service Bus, Storage Queue or Redis exists, and none is to be added. The database is the queue.
- `SPIC.Ifms.Automation` runs on a VPS with its own database (`spiconeifms`). It can only reach the service over HTTP.
- Tests live in `SPIC.RegressionHarness` (console app, `Check.That` / `Check.Equal`, fakes for providers). The existing WhatsApp, Guest House, Welfare and Farmer OTP tests must stay green throughout.
- API tests that need a real database use the local `spicone_dev` PostgreSQL only. Never the server named in appsettings.
- Every migration is dry-run locally before production. The owner runs production deploys.
- Production config must not need to change for the first deploy: existing config sections keep working.
- All new timestamps are UTC.

## 4. Approaches considered

**A. Library plus outbox inside the existing API (chosen).**
A new class library holds the send call, the channel plug-ins and the dispatcher. The dispatcher runs as a hosted background service in `SpicAPI`. The outbox is a table in the main database. Outside systems call an HTTP endpoint on the same API.
Trade-off: the dispatcher shares the API's process and resources. In return there is nothing new to deploy, modules call it in-process, and an outbox row can be written in the same database transaction as the business change.

**B. Separately deployed notification service (own container, own endpoint).**
Cleaner isolation and independent scaling. But it adds a second deployment, every module would call it over HTTP (or share the database anyway), and the "write the notification in the same transaction as the business change" guarantee is lost. The unused `SPIC.Worker` project and the absence of any queue infrastructure both make this more to run. Rejected for this version. The library boundary in A keeps this open later: the dispatcher could be hosted in `SPIC.Worker` without changing callers.

**C. Keep per-module senders, add only the missing push channels.**
Smallest change, but leaves four SMTP senders, two WhatsApp notifiers, no retry and no log. It does not meet the "single service" goal. Rejected.

The owner chose **A**.

## 5. Design

### 5.1 Shape

```
 modules in SpicAPI ──┐
 (Guest House, ...)   │  INotificationService.EnqueueAsync / SendNowAsync
                      ▼
 outside systems ─► POST /api/notifications/send ─► ┌──────────────────────┐
 (IFMS on VPS, ...)   (API key)                     │ NotificationMessages │  (outbox + log)
                                                    └──────────┬───────────┘
                                                               │ claimed in batches
                                                   NotificationDispatcher (BackgroundService)
                                                               │
        ┌────────┬────────┬──────────┬───────┬───────┬─────────┴┬──────────┐
      Email     SMS    WhatsApp     FCM     APNs   WebPush    Windows
     (MailKit) (MSG91/  (Meta Cloud (HTTP   (HTTP/2 (VAPID)   (WNS)
               APM)     API)        v1)     token)
```

### 5.2 Projects and ownership

| Project | What goes there |
|---|---|
| `SPIC.Notifications` (new, net10.0 class library) | `INotificationService`, request/result models, `INotificationChannel` plug-in interface, the seven channel implementations, the dispatcher, retry policy, DI extension `AddSpicNotifications` |
| `SPIC.Core` | Entities and enums (existing convention: entities live in `SPIC.Core\Entities`) |
| `Spic.Infrastructure` | EF configuration in `AppDbContext`, one migration |
| `SPIC.WhatsApp` | Stays as the Meta Cloud API client. The WhatsApp channel wraps `IWhatsAppService`. Template model gains nothing in this version. |
| `Spic.Infrastructure\Services\Sms` | Stays. `ISmsSender` gains a general text method; the SMS channel wraps it. |
| `SpicAPI` | Controllers (send, status, device registration, admin), API-key authentication handler, registration in `Program.cs`, WhatsApp webhook handler that writes receipts |
| `SPIC.MauiBlazorApp` (+ `.Shared`, `.Web`) | Device token acquisition per platform, registration call, service worker for web push, admin screen |

### 5.3 The send call

```csharp
public interface INotificationService
{
    // Saves rows, returns at once. Delivery happens in the background.
    Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, CancellationToken ct = default);

    // Saves a row, delivers inline, returns the provider result. For OTP only.
    Task<NotificationSendResult> SendNowAsync(NotificationRequest request, CancellationToken ct = default);
}
```

A `NotificationRequest` carries:

- **Who**: a `UserId` (the service resolves that user's devices for push channels), raw addresses (email address, phone number), or an **audience**: a role, optionally narrowed by HQ, or a named permission. An audience is resolved to users when the request is enqueued. One request may name several recipients.
- **Channels**: one or more of `Email, Sms, WhatsApp, Fcm, Apns, WebPush, Windows`, or the shorthand `Push`, which fans out to every active device the user has, whichever platform.
- **Content**: `Title`, `Body`, optional `HtmlBody` (email), optional `Route` (deep link the app opens on tap), optional `Data` (small string dictionary), optional attachments (email), optional WhatsApp template name + language + body parameters.
- **Source**: `SourceModule` (e.g. `"GuestHouse"`) and `SourceKey` (e.g. `"booking:812:confirmed"`). Together with channel and recipient these make the idempotency key: enqueueing the same thing twice creates one row. What a repeat enqueue does depends on the state of that row:
  - Queued, Sending, Sent, Delivered, Read, Unknown: nothing. The receipt reports the existing row.
  - Failed, NotSent, Skipped, Expired: the **same row** is put back to Queued with its attempt count reset. This keeps today's behaviour, where a business event that fires again retries a failed WhatsApp.
- **Options**: `Priority` (Normal / High), `ExpiresAt` (do not send after), `Sensitive` (body is not stored, see 5.9).

`EnqueueAsync` uses the caller's `AppDbContext` when one is passed, so the outbox rows commit or roll back with the business change. Otherwise it uses its own scope.

One row is created **per recipient per channel per device**. That is the unit of delivery, retry and status.

### 5.4 Tables (one migration)

**`NotificationMessages`**, the outbox and the log:

| Column | Notes |
|---|---|
| `Id` (uuid) | |
| `Channel` (int enum) | |
| `Recipient` (200) | email, E.164 phone, or device id |
| `TargetUserId` (nullable) | when addressed by user |
| `DeviceId` (nullable FK) | for push rows |
| `Title` (200), `Body` (text, nullable), `HtmlBody` (text, nullable) | `Body` null when `Sensitive` |
| `PayloadJson` (jsonb) | route, data, WhatsApp template + params |
| `SourceModule` (50), `SourceKey` (200) | |
| `ClientId` (nullable FK) | set when sent by an outside caller |
| `Status` (int enum) | Queued, Sending, Sent, Delivered, Read, Failed, NotSent, Skipped, Expired, Unknown |
| `RequeueCount` | times the row was put back by a repeat enqueue or an admin resend |
| `Priority`, `AttemptCount`, `NextAttemptAt`, `LockedUntil` | dispatcher fields |
| `ProviderMessageId` (200), `ErrorCode` (50), `ErrorMessage` (1000) | |
| `CreatedAt`, `SentAt`, `DeliveredAt`, `ReadAt`, `ExpiresAt` | UTC |

Indexes: unique `(SourceModule, SourceKey, Channel, Recipient)`; `(Status, NextAttemptAt)` for the dispatcher; `(ProviderMessageId)` for receipts; `(TargetUserId, CreatedAt)`; `(CreatedAt)` for the admin list.

**`NotificationAttachments`**: `Id`, `MessageId` (FK, cascade), `FileName`, `ContentType`, `Content` (bytea). Cap 10 MB per message. Content is deleted when the message reaches a final state.

**`NotificationDevices`**: `Id`, `UserId`, `Platform` (Android, iOS, MacCatalyst, Web, Windows), `Token` (text; FCM token, APNs token, web-push subscription JSON, or WNS channel URI), `TokenHash` (unique), `AppVersion`, `DeviceName`, `IsActive`, `CreatedAt`, `LastSeenAt`, `DeactivatedAt`, `DeactivatedReason`.

**`NotificationApiClients`**: `Id`, `Name`, `KeyHash`, `KeyPrefix` (first 8 characters, for display), `AllowedChannels` (flags), `AllowUserTargeting` (bool), `RateLimitPerMinute`, `IsActive`, `CreatedAt`, `LastUsedAt`, `RevokedAt`.

Retention: a daily cleanup deletes messages older than 180 days (configurable), and sensitive rows older than 7 days, following the pattern of `TrackingRetentionCleanupService`.

### 5.5 The dispatcher

A `BackgroundService` in `SpicAPI`.

- Wakes every 5 seconds, and at once when something is enqueued in the same process (an in-memory signal, like `TelemetryChannel`).
- Claims a batch in one statement using `FOR UPDATE SKIP LOCKED`: picks `Queued` rows with `NextAttemptAt <= now`, High priority first, sets `Status = Sending`, `LockedUntil = now + 2 minutes`. Two replicas never get the same row.
- **A row left in `Sending` past its lock** (the process died, or the provider call hung) is handled by channel, because we cannot know whether the provider already has it:
  - Email, FCM, APNs, web push, Windows: put back to Queued and sent again. A repeat is harmless.
  - WhatsApp and SMS: marked **Unknown** and never resent automatically. This keeps the existing notifiers' deliberate rule of not risking a second message to a guest, dealer or farmer. Unknown rows are highlighted on the admin screen for a person to resend. A later WhatsApp receipt that matches still moves the row to Delivered.
- Hands each row to its channel plug-in. The plug-in returns one of: **Sent** (with provider id), **RetryableFailure**, **PermanentFailure**, **InvalidRecipient**.
- **Retries are fixed at 5, set in appsettings** (`Notifications:MaxRetries`, default `5`; the waits between them are `Notifications:RetryDelaysMinutes`, default `1, 5, 30, 120, 360`). After the last retry fails the row becomes **NotSent**, shown on the admin screen as "Not sent", and is not tried again unless a person resends it or the same event fires again. (Owner's decision.)
- `PermanentFailure` goes straight to **Failed**. `InvalidRecipient` on a push row also deactivates that device.
- A row past `ExpiresAt` becomes **Expired** without sending.
- A channel that is switched off or not configured marks its rows **Skipped** with a reason. It never throws.
- Per-channel concurrency limit (default 4) so one slow provider does not starve the others.
- Nothing the dispatcher does can throw into a user's request.

### 5.6 Channel plug-ins

```csharp
public interface INotificationChannel
{
    NotificationChannelKind Kind { get; }
    bool IsConfigured { get; }
    Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct);
}
```

| Channel | Built from | Notes |
|---|---|---|
| Email | New single MailKit sender replacing the three in `SpicAPI`. Reads the existing `Alerts:Email` section. | Supports reply-to, cc, HTML, attachments. One connection per batch. |
| SMS | Existing `ISmsSender` providers (MSG91, APM gateway, Log). | `ISmsSender` gains `SendTextAsync(phone, text / template id + variables)`. OTP stays on `SendNowAsync` (5.9). MSG91 needs a DLT-approved template per message type. |
| WhatsApp | Existing `IWhatsAppService`. | Template sends only by default; free text only when explicitly asked (Meta allows it only inside a 24-hour reply window). The webhook's event handler is replaced by one that writes Delivered / Read / Failed onto the row by `ProviderMessageId`. |
| FCM | New. Firebase Cloud Messaging HTTP v1 with a service-account credential. | Android devices. |
| APNs | New. Direct HTTP/2 to Apple with a token-based (.p8) key. | iOS and Mac Catalyst. Sandbox vs production host by config. |
| Web push | New. Standard Web Push with VAPID keys. | Needs a service worker and a permission prompt in the Blazor Web app. |
| Windows | New. Windows Notification Service (WNS) to the MAUI Windows app. | Highest uncertainty: depends on how the Windows app is packaged and on an Azure app registration. The plan starts this channel with a short spike. Fallback if WNS is not workable for the chosen packaging: the running Windows app shows a local toast for new items. |

Exact library choices and API details for FCM, APNs, web push and WNS are settled in the plan against current documentation, not from memory.

### 5.7 Devices

- `POST /api/notifications/devices` (signed-in user): registers or refreshes a token for the current user. Re-registering the same token under another user moves it.
- `DELETE /api/notifications/devices/{id}` and on logout: deactivates.
- The MAUI app registers on login and whenever the platform issues a new token. The Blazor Web app registers after the user allows browser notifications.
- Tapping a notification opens the app at `Route`, using the existing `PendingDeepLink` path on Android and the equivalent on other platforms.

### 5.8 The outside door

- `POST /api/notifications/send`: same shape as `NotificationRequest`. Returns the created message ids.
- `GET /api/notifications/{id}`: status of one message the caller created.
- Authenticated with header `X-Notify-Key`, implemented as a proper authentication scheme (the API's first), not another ad hoc header check. Keys are stored hashed; the full key is shown once at creation.
- Each client has allowed channels, a per-minute rate limit, and a flag for whether it may address users by id (otherwise raw addresses only).
- A client may be given a **fixed audience** (a permission or role). It can then send "to my audience" without knowing any user ids. This is how IFMS automation reaches the right people.
- Outside callers cannot use `SendNowAsync`, cannot mark messages `Sensitive`-exempt, and WhatsApp is template-only for them.
- Every message records the `ClientId` that sent it.

### 5.9 OTP and sensitive content

OTP is time-critical, and the APM gateway generates the code itself and returns it in its response. So OTP cannot go through the background queue.

- OTP uses `SendNowAsync`: it delivers inline through the SMS provider and returns the provider result (including a provider-generated code) to the caller.
- It still writes a log row, with `Sensitive = true`: the body and any code are **never** stored. The recipient is stored **masked** (last four digits only), matching how `FarmerAuthController` logs phones today. Only masked recipient, time, provider and outcome are kept, and only for 7 days. Sensitive rows have no idempotency key and cannot be resent from the admin screen.
- The existing rule that production refuses to send with the Log provider is kept.

### 5.10 Admin

Screen in the shared Blazor UI, Admin role only:

- List with filters (channel, status, module, date, recipient search), newest first, paged.
- Detail: content (unless sensitive), attempts, provider id, error.
- **Resend**: puts a Failed, NotSent, Skipped, Expired or Unknown row back to Queued (same row, `RequeueCount` + 1). Not offered for sensitive rows.
- **Test send**: pick a channel and recipient, send a fixed test message.
- **Outside callers**: create, list, revoke API clients.

### 5.11 Configuration and switches

- New section `Notifications`: dispatcher settings, retention, and per-channel `Enabled`.
- Email, SMS and WhatsApp keep reading their **existing** sections (`Alerts:Email`, `Sms`, `WhatsApp`) so the first production deploy needs no config change.
- New sections for `Notifications:Fcm`, `:Apns`, `:WebPush`, `:Windows`. Secrets come from Key Vault through Bicep. All four default to **off**.
- Each migrated module gets a switch (e.g. `GuestHouseWhatsApp:UseNotificationService`) so it can be turned back to the old path without a deploy. Old code paths are removed only after a module has run on the service in production.
- The committed SMTP password and WhatsApp access token are moved to Key Vault and rotated. This is a production change the owner makes; the code only needs to read them from the same keys.

### 5.12 Moving existing modules over

Each is its own step, behind its switch, with its existing tests kept green.

| Module | Change |
|---|---|
| Guest House, Welfare WhatsApp | Keep the business logic (who, which template, when). Replace the copied claim / send / record code with `EnqueueAsync` using a `SourceKey` that matches today's uniqueness rule. `GuestHouseWhatsAppNotifications` is left in place as history and no longer written. To avoid a second message around switch-over, one small shared check answers "was this already sent?" by looking at **both** the old table and the new one; both the old path and the new path call it first. It is removed together with the old path. |
| Compliance | `ComplianceNotifier` keeps writing its bell rows. Email goes through the service instead of `Task.Run`. Adds push to the same recipients. |
| Publicity | Keeps writing its bell rows. Adds push to the same targets, using an audience for role / HQ targets. |
| Contact Us, Stock Reconciliation | Email through the service. Contact Us keeps returning an error to the caller if the message cannot even be queued. |
| Farmer OTP | `SendNowAsync` as in 5.9. |
| IFMS automation (VPS) | `PushAlertSink` calls `POST /api/notifications/send` as an outside client with a fixed audience: users of the main SPIC ONE app who hold the IFMS automation permission. Run summaries, notices and "CAPTCHA waiting" arrive as push, and tapping opens the IFMS page. The do-nothing `/api/IfmsAutomation/notify` endpoint is retired after that. Email and WhatsApp alerts stay as they are. |

### 5.13 Testing

- `SPIC.RegressionHarness` gains fakes for every channel and tests for: idempotency, fan-out to devices, retry schedule, Not sent after 5 retries (and that the count is read from config), expiry, skipped-when-disabled, sensitive rows store no body, invalid token deactivates device, API-key auth and limits, WhatsApp receipt updates.
- Claiming with `SKIP LOCKED` cannot be tested on the in-memory provider. Those tests run against local `spicone_dev`, with two dispatchers racing over the same rows.
- No test calls a real provider.
- Each push channel has one manual end-to-end check on a real device, done once the owner has supplied the accounts in section 7.

## 6. Order of work

1. **Core**: entities, migration, `SPIC.Notifications` skeleton, `INotificationService`, dispatcher, fake channel, tests. Everything else depends on this.
2. **Existing channels, in parallel**: Email, SMS, WhatsApp (with receipts). Each agent owns its channel folder and tests.
3. **Outside door and devices, in parallel with 2**: API-key scheme, send / status endpoints, device registration endpoint.
4. **Push channels, in parallel**: FCM, APNs, web push, Windows. Server side and app side for each.
5. **Admin screen.**
6. **Module moves, one at a time**: Guest House, Welfare, Compliance, Publicity, Contact Us + Stock Reconciliation, Farmer OTP, IFMS.

Work happens on a new branch cut from `Satham`, the real trunk (`main` is stale and is not used). `feature/compliance-module` is not yet merged into `Satham` and holds migration `V43_Compliance`. The owner decided to merge it into `Satham` first, so the notification migration follows V43.

## 7. Needed from the owner

These cannot be created by the builder. Steps 1 to 3 and 5 do not need them; each push channel's live check does.

- Firebase project, its service-account JSON, and `google-services.json` for the Android app.
- Apple push key (.p8), key id, team id, and the app's bundle id with the push capability enabled.
- Azure app registration for Windows push, and a decision on how the Windows app is packaged.
- MSG91 DLT-approved templates for any non-OTP SMS that modules will send.
- Rotation of the committed SMTP password and WhatsApp token into Key Vault.

## 8. Left to the builder

- Exact class and file layout inside `SPIC.Notifications`.
- Library choices for FCM, APNs, web push and WNS, checked against current documentation.
- Batch size, poll interval and concurrency defaults.
- Exact request / response JSON for the outside endpoints, following the API's existing conventions.
- Migration name, following the latest numbered convention.
- Layout of the admin screen, following the existing admin pages.

## 9. Calls made by the designer, and one open question

A reviewer read this document as a builder would. These are the decisions taken as a result. Each is the designer's call, not something the owner said; correct any that are wrong.

1. **A repeat enqueue retries a failed row** instead of being ignored (5.3). Keeps today's Guest House and Welfare behaviour.
2. **WhatsApp and SMS are never resent automatically after a crash**; they go to Unknown for a person to decide. Email and push are resent (5.5).
3. **A shared "already sent?" check** covers both the old and the new table while a module is being switched over (5.12).
4. **Audience targeting** (role, HQ, permission) is part of the request, and an outside client can have a fixed audience (5.3, 5.8).
5. **IFMS alerts become push to the main SPIC ONE app**, for users with the IFMS automation permission. The Relay app and IFMS WhatsApp are out of scope (2, 5.12).
6. **OTP log rows keep only a masked phone number, for 7 days** (5.9).
7. **Base branch is `Satham`**, not `main` (6).

**Answered by the owner (2026-12-12):** merge `feature/compliance-module` into `Satham` first, then start. The notification migration follows `V43_Compliance`, and the Compliance move in step 6 is not blocked.
