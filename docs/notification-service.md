# Notification service

One place that sends Email, SMS, WhatsApp and push (Android, iOS, web, Windows) for every module.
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

Use the administrator's screen (see "Administrator's screen" below): **Notifications > API clients > New API client**.
The key (`ntf_...`) is shown once; only its SHA-256 hash and 8-character prefix are stored. Hand it to the caller over a
safe channel. Rotate key issues a new one and the old key stops working at once.

## Push channels (Android, iOS, Mac Catalyst, web, Windows)

Four channels, one per provider: `Fcm` (Android), `Apns` (iOS and Mac Catalyst), `WebPush` (browsers), `Windows` (WNS).
All four are built and tested against a fake transport, but **no real device has received a push yet**: there are no
provider accounts. Each stays off (`ChannelEnabled` false) and reports "not configured" until the owner supplies the items
below. Code: `SPIC.Notifications/Channels/Push`, `Fcm`, `Apns`, `WebPush`, `Windows`. No NuGet package was added: the
provider sign-in (Google JWT, APNs ES256 JWT, VAPID, Entra client credentials) and the web push encryption are hand-written.

### How a push is sent

- Sending to a user writes one row per active device (`Recipient = "device:<id>"`). At send time the channel loads the
  device row and checks it. A device that is missing, inactive, now owned by another user, or of the wrong platform for
  the channel is `Failed` and is **not** deactivated (a token re-registered by another user must never receive the first
  user's message). A stored token that fails the format check is treated as a dead token.
- The message `Route` (for example `/guesthouse/bookings/12`) and the message id travel with the push, but the shape
  differs per provider (see "Payload per channel" below). The app opens that route when the notification is tapped. The
  title and body are trimmed to the provider limit without splitting a character (Tamil text and emoji are safe).
- A device token never appears whole in an error text or any `NotificationMessages` column, and the provider's own
  error text is never stored: only its reason code plus our fixed text. Logs: the push HTTP clients have the
  HttpClientFactory loggers removed (`RemoveAllLoggers`), because those log the request URL at Information and the URL
  carries the token (APNs path, web push endpoint, WNS channel URI). Application Insights: SDK 3.x records outgoing HTTP
  through the OpenTelemetry HttpClient instrumentation; `SpicAPI/Notifications/PushTelemetryFilter.cs` adds a filter
  (after Application Insights' own) that drops every request the push transport marks, so push calls and the token
  endpoint calls are not recorded as dependencies. This is tested against the options, not against a live Application
  Insights resource: **open item for the owner**, after the first real push in Azure check in Application Insights
  (Transaction search, dependencies) that no `push.apple.com`, `fcm.googleapis.com`, `notify.windows.com`,
  `oauth2.googleapis.com` or `login.microsoftonline.com` call appears.
- Time to live is 72 hours (`Notifications:Push:DefaultTimeToLiveHours`), or the message's `ExpiresAt` if sooner.
- Platform to channel: Android = Fcm, iOS and MacCatalyst = Apns, Web = WebPush, Windows = Windows.

### Outcomes and retries

| Provider answer | Row ends | Device |
|---|---|---|
| Accepted | `Sent` | kept |
| **Dead token**: FCM `UNREGISTERED`, or a 400 whose field violation names `message.token`; APNs 410, or 400 `BadDeviceToken`; web push 404 or 410; WNS 404 or 410; a stored token that no longer passes the format or host check | `Failed` | **deactivated** (there is no separate "InvalidRecipient" status; the row is Failed and the device stops receiving) |
| **Configuration mistake**: FCM `SENDER_ID_MISMATCH` or a bare 404; APNs `DeviceTokenNotForTopic`, `Forbidden`; web push VAPID 401 or 403; WNS 403 | `Failed` | kept (a wrong setting must not switch off every device) |
| **Sign-in problem** (also a configuration mistake, but answered as temporary): APNs `InvalidProviderToken` or `ExpiredProviderToken` (wrong key id, team id or key; the JWT is signed again once at once); FCM or WNS 401 twice (`AUTH`); the FCM or Entra token endpoint refusing or unreachable (`AUTH_TOKEN`) | retried by the normal schedule, then `NotSent` | kept |
| Other 400s: FCM `INVALID_ARGUMENT` **without** a `message.token` field violation (FCM often reports a malformed token this way) | `Failed` | kept: such a device stays active and fails each time until the app registers a fresh token |
| Temporary: timeouts, network errors, 5xx, throttling | retried by the normal schedule, then `NotSent` | kept |

- A provider `Retry-After` is honoured: the next try waits the longer of our retry schedule and the header, at most 24
  hours. Without a header: APNs 5xx waits 15 minutes, FCM 429 at least 1 minute, WNS 406 or 429 5 minutes.
- A repeat after a crash is accepted for all four (`ResendAfterCrash` true, unlike SMS and WhatsApp). Each push carries a
  collapse id, so a repeat replaces the earlier notification on the device instead of showing twice.
- **WARNING: `Notifications:Apns:UseSandbox` must match the app build.** Development builds use the sandbox, TestFlight
  and App Store builds use production. A mismatch makes Apple answer `BadDeviceToken`, which deactivates the iOS devices
  (by design: `BadDeviceToken` is also how Apple reports a dead token). They come back only because **every client
  registers its token on every app launch** (a client duty, see the client table below); pushes sent meanwhile are lost.
- Web push endpoints and WNS channel URIs are only accepted for known hosts, at registration and again at send (so the
  server never calls an arbitrary address). The built-in lists are `fcm.googleapis.com`, `updates.push.services.mozilla.com`,
  `push.services.mozilla.com`, `web.push.apple.com`, `*.notify.windows.com` (web push) and `*.notify.windows.com` (WNS).
  Hosts added in `Notifications:WebPush:AllowedEndpointHosts` or `Notifications:Windows:AllowedHostSuffixes` are **added** to these, never replace them.
  Removing an added host later does not remove a built-in one, but a device registered on a host that is no longer
  allowed fails the check at its next send and is **deactivated** (treated as a dead token), so remove hosts with care.

### Payload per channel

| Channel | What the device receives |
|---|---|
| Fcm | `message.notification` = `title`, `body`. `message.data` (all string values) = your `Data` entries plus `route` (when set) and `notificationId` (message id, `D` format) at the top level of `data`; `route` and `notificationId` win over a `Data` key of the same name, and the keys FCM reserves (`from`, `message_type`, `notification`, anything starting `gcm` or `google`) are dropped. `android.notification.tag` = collapse id. |
| Apns | `aps.alert` = `title`, `body`; `aps.sound` = `default`. Top level: `notificationId`, `route` (when set) and `data` (your `Data` entries as an object, when any). |
| WebPush | Encrypted JSON: `title`, `body`, `route` (null when not set), `data` (object or null), `id` (message id) and `tag` (collapse id). |
| Windows | A `ToastGeneric` toast with two `text` lines (title, body). The `launch` attribute is `route=<route, URL-escaped>&id=<message id>` (`route=` only when set). `Data` is **not** sent. |


### Per channel

| | Fcm | Apns | WebPush | Windows |
|---|---|---|---|---|
| Plain keys (appsettings, not secret) | `Notifications:Fcm:ProjectId` | `Notifications:Apns:KeyId`, `TeamId`, `BundleId`, `MacCatalystBundleId` (only if different), `UseSandbox` | `Notifications:WebPush:Subject`, `PublicKey` | `Notifications:Windows:TenantId`, `ClientId` |
| Secret env var | `Notifications__Fcm__ServiceAccountJson` | `Notifications__Apns__PrivateKey` | `Notifications__WebPush__PrivateKey` | `Notifications__Windows__ClientSecret` |
| Key Vault secret name (suggested) | `fcm-service-account-json` | `apns-private-key` | `webpush-private-key` | `windows-client-secret` |
| Switch on | `Notifications__ChannelEnabled__Fcm=true` | `...__Apns=true` | `...__WebPush=true` | `...__Windows=true` |
| Collapse id | `android.notification.tag` | `apns-collapse-id` | `Topic` header | `X-WNS-Tag` |
| Provider notes | HTTP v1 API, scope `firebase.messaging`; token cached until near expiry | token auth (ES256 JWT, one reused for 40 minutes); HTTP/2 to `api.push.apple.com` (`api.sandbox.push.apple.com` when `UseSandbox`) | aes128gcm (RFC 8291) and VAPID (RFC 8292); high urgency for High priority | Entra client credentials, scope `https://wns.windows.com/.default`; toast payload |

A channel with a missing or unparsable setting has `IsConfigured == false`, its rows end `Skipped` ("not configured"),
and nothing throws at startup. The service account JSON may also be given as a file path in `Notifications:Fcm:ServiceAccountFile`
(handy locally; use the env var in Azure). The APNs PEM may be one line with literal `\n`.

**How a secret reaches the container.** The pattern in `infra/azure/main.bicep` (for example `msg91-auth-key`): a Key Vault
secret, a Container Apps `secrets` entry that points at it (`keyVaultUrl: '<vault>secrets/<name>'`, with the managed
identity), and an env var that uses it (`secretRef`). For push, the owner (or whoever edits the bicep) adds, per
channel: a secret in the vault with the name above, one `secrets` entry named the same, and one env var with the name in
the table. The bicep is **not** changed by this work and has no push entries yet; the plain keys can go in as ordinary
env vars (`Notifications__Apns__KeyId` and so on) or in `appsettings.json`. Never put a secret value in a committed file.

### What the owner must supply

| Channel | Item | Where it goes |
|---|---|---|
| Fcm | Firebase project id | `Notifications:Fcm:ProjectId` (optional: the JSON carries it) |
| | Service account key JSON (role **Firebase Cloud Messaging API Admin**) | Key Vault secret, env `Notifications__Fcm__ServiceAccountJson` |
| | `google-services.json` for the Android app | into the Android project (client side) |
| Apns | `.p8` key (needs the Push Notifications capability on the App ID) | Key Vault secret, env `Notifications__Apns__PrivateKey` |
| | Key id, team id | `KeyId`, `TeamId` |
| | iOS bundle id (and the Mac Catalyst one if different) | `BundleId`, `MacCatalystBundleId` |
| WebPush | VAPID key pair: `npx web-push generate-vapid-keys` (prints a base64url public and private key) | public in `PublicKey`, private in Key Vault, env `Notifications__WebPush__PrivateKey` |
| | Contact for the push services, `mailto:you@example.com` or an `https:` URL | `Subject` |
| Windows | Entra (Azure AD) **multi-tenant** app registration: tenant id, client (application) id, a client secret | `TenantId`, `ClientId`; secret in Key Vault, env `Notifications__Windows__ClientSecret` |
| | The Windows packaging decision (see below) | decided before the Windows app is built |

Windows uses the Windows App SDK push model: an Entra app registration, **not** the legacy Package SID and secret of the
older WNS. The Windows app needs the object id of that registration. The Windows App SDK `PushNotificationManager`
supports both packaged (MSIX) and unpackaged apps; which one SPIC ONE ships is a decision for the owner, to be made
before the Windows app's push code is written (the setup steps differ).

When the items are in place for a channel, set `Notifications__ChannelEnabled__<Kind>=true` (Fcm, Apns, WebPush or
Windows) and restart. Then test with one real device before enabling for everyone.

### What each client app must do (not part of this branch)

| Client | Steps |
|---|---|
| All | **Register the token on every app launch** (and whenever the platform reports a new one), not only at sign-in. The server deactivates a device on a dead-token answer and relies on the next launch to bring it back: an APNs `UseSandbox` mismatch, a token FCM has rotated, a WNS channel URI that expired. |
| Android | Add the Firebase SDK and `google-services.json`. Get the FCM token and `POST /api/notifications/devices` with platform `Android`. Read the `route` data key into the existing `PendingDeepLink`. |
| iOS, Mac Catalyst | Add the Push Notifications entitlement. Register for remote notifications on **every launch**, send the APNs token as **hex** with platform `iOS` or `MacCatalyst`. Read the top-level `route` when a notification opens the app. |
| Web | The browser decrypts the push; the service worker's `push` handler reads `event.data.json()` and calls `showNotification(title, { body, tag, data: { route, id } })`. **Pass `tag`**: it is the collapse id, so a resend after a crash replaces the notification instead of showing it twice. On `notificationclick` open `route`. Read the key from `GET /api/notifications/webpush/public-key` (anonymous; 404 while the channel is off or has no valid key pair), subscribe with it, and register `subscription.toJSON()` (the JSON text) with platform `Web` on every load of the app. |
| Windows | Use the Windows App SDK `PushNotificationManager` with the Entra object id. Register the channel URI with platform `Windows` on **every launch**: it expires after 30 days. Handle the `launch` argument (`route=` is URL-escaped; `id=` is the message id). |

Registration validates the token (shape, and the host allow-list for web push and Windows) and answers `400` "Token is not
a valid push token for this platform." otherwise. A user has at most 10 active devices (see above).

## Administrator's screen

`/NotificationAdmin` in the web and app front ends (admin menu: **Notifications**), backed by `api/NotificationAdmin`.

- **Access**: staff JWT only, page permission `NotificationAdmin` (Admin and SuperAdmin have it by role; grant it to other
  designations through RoleAccess as for any page). Farmers, other roles and `X-Notify-Key` callers are refused (`403`
  / `401`). Every action is written to `NotificationAdminActions` (who, when, action, target, old -> new), kept
  indefinitely. Migration `V46_NotificationAdmin` adds that table only.
- **Messages tab**: counts per status (click one to filter), filters by recipient (as stored: masked rows match only
  their masked form), status, channel, module and created date range (the API also accepts `clientId`); 25 rows a page by default
  (50 or 100 can be chosen). The detail panel
  shows every field, the attempt count, the error code and the provider's raw error text (administrators only).
- **Actions** (each re-checks the row under a row lock, so two replicas or the dispatcher cannot race it):

| Status | Actions offered |
|---|---|
| Failed, NotSent, Expired, Skipped | Resend: back to Queued, attempts reset, a past `ExpiresAt` cleared (noted in the audit text) |
| Unknown | Mark as sent (status Sent, code `MARKED_SENT`, `SentAt` left empty) or Resend anyway (needs `confirmDuplicate: true`: the recipient may get it twice) |
| Queued | Cancel: status Skipped, code `CANCELLED` |
| Sending | none: "This message is being sent right now. Try again in a minute." (`409`) |
| Sent, Delivered, Read | none |
| any sensitive row (OTP) | none: no body is stored, so it cannot be resent (`400`) |

  Unknown means the provider never confirmed (the process stopped mid-send on SMS, WhatsApp or a sensitive row). Check
  with the provider before Resend anyway. Each resend adds one to `RequeueCount`; a claim from before the resend can no
  longer write to the row.
- **API clients tab**: list (prefix, channels, audience, per-minute limit, last used, message count), create, edit
  channels / audience / limit, enable / disable, rotate key, delete. Deleting removes the client and its key; its
  messages stay in the list (their `ClientId` is cleared) and no outside caller can read them any more.
- **Devices tab**: push devices per user (platform, app version, last seen, active, deactivation reason). Tokens are never
  shown. Deactivate sets reason `admin`; the device is active again if the app registers the same token later.
- **Channels tab**: whether the dispatcher runs in this API, and per channel `Ready`, `Switched off` (`ChannelEnabled`
  false), `Not configured` (enabled but missing settings) or `Not installed`. No secret values are returned.
- Times are shown in the host's time zone: the device's in the app, the web server's in the web front end (on a UTC
  server, times and date filters are 5 h 30 min behind IST).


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
| `Push:DefaultTimeToLiveHours` | `72` | How long a provider holds an undelivered push (see Push channels). |
| `ChannelEnabled` | Email, Sms, WhatsApp `true`; push (Fcm, Apns, WebPush, Windows) `false` | `false` marks that channel's rows `Skipped`. |

`DispatcherEnabled` is `false` in ANY host whose environment is Development (`appsettings.Development.json`), so such a
host never sends, marks Skipped or deletes another environment's queue. Messages are still accepted and stored there, but
are not delivered until `Notifications__DispatcherEnabled=true` is set: a hosted Development environment that should send
must set it. Production (environment Production) is unaffected. For a local run against the local database only, set it
and switch real sending off with `Notifications__ChannelEnabled__Email=false` (likewise `Sms`, `WhatsApp`).
