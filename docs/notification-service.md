# Notification service

One place that sends Email, SMS and WhatsApp for every module (push channels come in a later plan).
Design: `docs/superpowers/specs/2026-12-12-notification-service-design.md`. Code: `SPIC.Notifications/`, wired in
`SpicAPI/Program.cs`; outside door in `SpicAPI/Controllers/NotificationsController.cs`.

A request becomes one row per recipient per channel in `NotificationMessages` (the outbox and the log). The hosted
`NotificationDispatcher` claims due rows (`FOR UPDATE SKIP LOCKED`, safe with several API replicas), hands each to its
channel and records the result. `NotificationRetentionService` deletes old log rows once a day.

## Sending from a module

Inject `INotificationService` and call `EnqueueAsync`. It only saves rows and returns at once; it never calls a provider,
so a provider outage cannot slow or fail your request. It throws `ArgumentException` for an invalid request.

```csharp
await _notifications.EnqueueAsync(new NotificationRequest
{
    EmailAddresses = { booking.GuestEmail },
    PhoneNumbers = { booking.GuestPhone },                 // any shape: 9876543210, +91 98765 43210, 09876543210
    Channels = { NotificationChannelKind.Email, NotificationChannelKind.WhatsApp },
    Title = "Booking confirmed",
    Body = $"Your booking {booking.Id} is confirmed.",
    WhatsAppTemplate = new WhatsAppTemplateInput("room_booking_confirmation", "en", new() { booking.GuestName }),
    SourceModule = "GuestHouse",
    SourceKey = $"booking:{booking.Id}:confirmed",
}, _db);   // pass your AppDbContext to commit the rows with your own SaveChanges; omit it to save at once
```

- **Idempotency**: `SourceModule` + `SourceKey` + channel + recipient identify a row. Enqueueing the same thing again does
  nothing if the row is Queued, Sending, Sent, Delivered, Read or Unknown (`AlreadyPresent`), and puts a Failed, NotSent,
  Skipped or Expired row back to Queued with its attempts reset (`Requeued`).
- Recipients may also be `UserIds` or an `Audience` (role, optionally an HQ, or a permission), resolved when enqueued.
- Options: `Priority` (Normal / High, High is claimed first), `ExpiresAt` (not sent after this, UTC).
- **OTP and other secrets** go only through `SendNowAsync(request, secretText)`: one recipient, one channel, sent inline,
  returns the provider's answer (including a code the provider generated). The row is written with `Sensitive = true`:
  the title stored as the fixed text "Sensitive message" (the real title, the email subject, is sent but never
  stored), no body, data, template parameters or attachments, the phone masked to its last four digits, kept 7 days,
  never retried. `EnqueueAsync` refuses `Sensitive = true`.

## Channel rules

| Channel | Config read | A clear failure | No clear provider answer (timeout, network error, crash) |
|---|---|---|---|
| Email | `Alerts:Email` | retried (connection, timeout, SMTP 4xx, login refused); an SMTP 5xx refusal is Failed | retried: a repeat email is harmless |
| SMS | `Sms` (Log / Msg91 / ApmGateway) | rate limit retried; refused or rejected is Failed | **Unknown**, never resent automatically |
| WhatsApp | `WhatsApp` | 429 and Meta's retryable codes (130429, 131048, 131056, 131000, 133004, whatever the HTTP status) are retried; other 4xx Failed | **Unknown**, never resent automatically; an HTTP 5xx without a retryable code counts as no clear answer, as for SMS |

- WhatsApp sends templates only unless a module sets `AllowWhatsAppFreeText` (outside callers never can). Meta's delivery
  receipts (webhook) move a WhatsApp row to Delivered, Read or Failed by its provider message id (`WhatsAppReceiptHandler`);
  the webhook's composite handler then also runs the library's logging handler, which logs every status (Guest House and
  Welfare delivery failures included, with Meta's error code).
- An SMS needing a DLT template id passes it in `Data["smsTemplateId"]`. The Log SMS provider counts as not configured in
  Production.
- A row left Sending past its lock (the process died) is requeued for Email, and becomes Unknown for SMS, WhatsApp and
  any sensitive row.
- On shutdown an Email send in flight is cut off and retried later. An SMS, WhatsApp or sensitive send in flight is let
  finish so its real outcome is recorded. In practice it gets as long as the host's shutdown timeout allows (30 s by
  default in .NET; the send timeout, `LockSeconds` - 20, is the upper bound); if the process exits or is killed first,
  the stale-lock sweep above makes it Unknown once the lock expires.

## Statuses

| Status | Meaning |
|---|---|
| `Queued` | Waiting to be sent (first try or a retry at `NextAttemptAt`). |
| `Sending` | Claimed by a dispatcher right now. |
| `Sent` | The provider accepted it. |
| `Delivered`, `Read` | WhatsApp receipts. |
| `Failed` | Refused for good (bad address, rejected by the provider, or a `SendNowAsync` failure). Not retried. |
| `NotSent` ("Not sent") | The first try and all `MaxRetries` (5) retries failed. Not tried again unless the same event fires again. |
| `Skipped` | The channel is switched off (`ChannelEnabled`) or not configured. The reason is in `ErrorMessage`. |
| `Expired` | `ExpiresAt` passed before it could be sent. |
| `Unknown` | SMS or WhatsApp (or a sensitive row) ended without a clear answer: it may or may not have arrived. Never resent automatically, so nobody gets it twice; a person decides. A later WhatsApp receipt still moves it to Delivered. |

Retries: after failed try n the row waits `RetryDelaysMinutes[n-1]` (1, 5, 30, 120, 360 minutes), so the last retry is
about 8.6 hours after the first try.

## Outside callers (HTTP)

Other systems (for example IFMS automation) send with an API key in header `X-Notify-Key`. A staff JWT is not accepted
on these two endpoints, and the key is accepted nowhere else. Device registration (`/api/notifications/devices`) is the
reverse: signed-in app users with a JWT only (farmers included).
A user has at most 10 active devices: registering a new token when 10 are active deactivates the one seen longest ago
(reason `limit`); re-registering a known token never does.

`POST /api/notifications/send`

```json
{ "emailAddresses": ["someone@example.com"], "phoneNumbers": [], "userIds": [], "cc": [],
  "channels": ["Email"], "title": "Run finished", "body": "3 files imported", "htmlBody": null,
  "sourceKey": "run:2026-12-13:summary", "priority": 0, "expiresAt": null,
  "whatsAppTemplate": { "templateName": "x", "languageCode": "en", "bodyParameters": ["a"] },
  "attachments": [{ "fileName": "a.pdf", "contentType": "application/pdf", "contentBase64": "..." }],
  "toMyAudience": false }
```

Response `200`: `{ "messageIds": [...], "created": 1, "requeued": 0, "alreadyPresent": 0 }`.
`GET /api/notifications/{id}` returns `id, channel, status, attemptCount, createdAt, sentAt, deliveredAt, errorCode,
errorMessage` for a message **this client** created; any other id is `404`.

- Outside callers get a generic `errorMessage` chosen by status, never the provider's text: Failed "The message could
  not be delivered.", NotSent "The message was not sent after all retries.", Skipped "The channel is not available.",
  Expired "The message expired before it could be sent.", Unknown "Delivery could not be confirmed. Do not resend
  automatically.", otherwise null. `errorCode` is returned as stored; the raw text stays in the table for administrators.

- Errors: `401` missing or wrong key, revoked or inactive client; `403` a channel the client may not use, or user ids /
  an audience when the client may not target users; `400` invalid request; `429` over the client's per-minute limit
  (`Retry-After: 60`).
- Limits: 100 recipients, title 200, body 4000, HTML body 200,000 characters, `sourceKey` 200, `data` 50 entries,
  attachments 10 MB in total, request 16 MB (room for 10 MB of attachments in base64). `priority` is 0 (Normal) or 1 (High). `expiresAt` must be in the future
  (UTC). WhatsApp needs `whatsAppTemplate`. `sensitive` cannot be set.
- Attachments go to listed `emailAddresses` only: a request with attachments is `400` ("Attachments can be sent to a
  small number of listed addresses only.") if it also targets user ids or an audience (`toMyAudience` included), or if
  the number of listed addresses times the decoded attachment bytes exceeds 50 MB (each email row keeps its own copy).
- A client's messages are recorded with `SourceModule = "ext:id:<client id>"` and `ClientId`, so `sourceKey` is
  idempotent per client. `toMyAudience: true` sends to the client's fixed audience (role and / or permission).

### Creating a client key

There is no admin screen yet (it is a later plan). For now an administrator creates the row directly:

1. Generate the key with `SpicAPI.Notifications.NotifyKeys.Generate()`, which returns the key (`ntf_...`), its SHA-256
   hex `Hash` and its 8-character `Prefix`. Only the hash is stored; hand the key to the caller once, over a safe channel.
2. Insert into `NotificationApiClients`: `Name`, `KeyHash`, `KeyPrefix`, `AllowedChannels` (flags: Email 1, Sms 2,
   WhatsApp 4, Fcm 8, Apns 16, WebPush 32, Windows 64), `AllowUserTargeting`, optional `FixedAudienceRole` /
   `FixedAudiencePermission`, `RateLimitPerMinute` (default 60), `IsActive = true`, `CreatedAt` (UTC).
3. To revoke, set `IsActive = false` and `RevokedAt`.

## Configuration (`Notifications` section)

| Key | Default | Meaning |
|---|---|---|
| `DispatcherEnabled` | `true` (`false` in `appsettings.Development.json`) | Run the dispatcher loop and the retention clean-up in this process. |
| `MaxRetries` | `5` | Retries after the first try; then `NotSent`. |
| `RetryDelaysMinutes` | `[1, 5, 30, 120, 360]` | Wait before retry n (the last value repeats if there are more retries). |
| `PollSeconds`, `BatchSize` | `5`, `20` | Loop interval (an enqueue in the same process wakes it at once) and rows per pass. After a failed pass (database down, migration missing, bad config value) the loop waits `PollSeconds` x 2^failures, at most 5 minutes, logging the first failure as an error and the rest as one warning each, until a pass succeeds. |
| `LockSeconds` | `120` (at least 30) | How long a claim holds a row; a send is cut off 20 seconds before. |
| `PerChannelConcurrency` | `4` | Rows of one channel sent at once, per replica (each API replica runs its own dispatcher). |
| `RetentionDays`, `SensitiveRetentionDays` | `180`, `7` | Daily clean-up of final rows by age (`CreatedAt`). Queued and Sending rows are kept, except a sensitive row stuck Sending whose lock expired over 7 days ago. `0` turns a rule off. Nothing is deleted while `DispatcherEnabled` is false. |
| `MaxAttachmentBytes` | `10485760` | Attachment total per message. |
| `ChannelEnabled` | Email, Sms, WhatsApp `true`; push `false` | `false` marks that channel's rows `Skipped`. |

`DispatcherEnabled` is `false` in ANY host whose environment is Development (`appsettings.Development.json`), so such a
host never sends, marks Skipped or deletes another environment's queue. Messages are still accepted and stored there, but
are not delivered until `Notifications__DispatcherEnabled=true` is set: a hosted Development environment that should send
must set it. Production (environment Production) is unaffected. For a local run against the local database only, set it
and switch real sending off with `Notifications__ChannelEnabled__Email=false` (likewise `Sms`, `WhatsApp`).
