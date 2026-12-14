# Notification service

One place that sends Email, SMS, WhatsApp and push (Android, iOS, web, Windows) for every module.
Design: `docs/superpowers/specs/2026-12-12-notification-service-design.md`. Code: `SPIC.Notifications/`, wired in
`SpicAPI/Program.cs`; outside door in `SpicAPI/Controllers/NotificationsController.cs`.

A request becomes one row per recipient per channel in `NotificationMessages` (the outbox and the log). The hosted
`NotificationDispatcher` claims due rows (`FOR UPDATE SKIP LOCKED`, safe with several API replicas), hands each to its
channel and records the result. It keeps one lane per channel kind (Email, SMS, WhatsApp and each push channel), so a slow
channel, for example a WhatsApp send that waits for its timeout, no longer holds up the others: emails go out within one
poll. `NotificationRetentionService` deletes old log rows once a day.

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
  Skipped or Expired row back to Queued with its attempts reset (`Requeued`). On a requeue an email row takes the new
  request's attachments (the old ones are removed, so there are never two sets). Two repeats at the same moment requeue
  a row once: on PostgreSQL the second waits for the first and then counts the row `AlreadyPresent`. This holds when the
  service saves the rows itself (no `db` passed), and when you pass your own context **with a transaction open**; with
  your own context and no transaction, two simultaneous repeats can still both requeue the row.
- Recipients may also be `UserIds` or an `Audience` (role, optionally an HQ, or a permission), resolved when enqueued.
- Options: `Priority` (Normal / High, High is claimed first), `ExpiresAt` (not sent after this, UTC).
- **Which address or number a user id gives** (`ContactRule` on the request). By default the library reads the Identity
  email first and falls back to the employee record's email, and reads the employee's official phone first and falls back
  to the Identity phone. `ContactRule` can narrow that: `NotificationEmailSource.IdentityOnly` (no employee-record email)
  and `NotificationPhoneSource.OfficialOnly` (no Identity phone). Compliance uses `IdentityOnly`.
- **How a phone number is read** (`PhoneFormat` on the request). `Indian` (the default) accepts exactly 10 local digits,
  removes a leading 0 or the country code 91, and writes `91XXXXXXXXXX`; anything else is dropped. `International` is the
  WhatsApp library's own rule, used by Guest House and Welfare: 8 to 15 digits, a `00` prefix removed, the default country
  code (`WhatsApp:DefaultCountryCode`) added to a 10-digit number. A single leading 0 is **not** removed (`09876543210`
  stays as it is), exactly as the WhatsApp library does today.
- **One email for several addresses** (`EmailAsOneMessage`). Email channel only, listed `EmailAddresses` only (not with
  `UserIds` or an audience). The default is one email per address. With this option set there is one row and one
  message: the first address is the row's `Recipient`, the others go on the To header (they are kept in the row's
  payload as `AlsoTo`). The admin list therefore shows only the first address. Contact Us and Stock Reconciliation use it,
  because they send one message to all addresses today.
- **OTP and other secrets** go only through `SendNowAsync(request, secretText)`: one recipient, one channel, sent inline,
  returns the provider's answer (including a code the provider generated). The row is written with `Sensitive = true`:
  the title stored as the fixed text "Sensitive message" (the real title, the email subject, is sent but never
  stored), no body, data, template parameters or attachments, the phone masked to its last four digits, kept 7 days,
  never retried. `EnqueueAsync` refuses `Sensitive = true`.

## Channel rules

| Channel | Config read | A clear failure | No clear provider answer (timeout, network error, crash) |
|---|---|---|---|
| Email | `Alerts:Email` | retried (connection, timeout, SMTP 4xx, login refused); an SMTP 5xx refusal is Failed | retried: a repeat email is harmless |
| SMS | `Sms` (Log / Msg91 / ApmGateway) | rate limit retried; failure before the provider was contacted (see below) retried; refused or rejected is Failed | **Unknown**, never resent automatically |
| WhatsApp | `WhatsApp` | 429 and Meta's retryable codes (130429, 131056, 131000, 133004, 131016, 2, 4, 80007, whatever the HTTP status) are retried; failure before Meta was contacted (see below) retried; other 4xx Failed | **Unknown**, never resent automatically; an HTTP 5xx without a retryable code counts as no clear answer, as for SMS |

- **Failure before the provider was contacted.** If nothing can have left the server, a retry cannot send twice, so SMS
  and WhatsApp retry it by the normal schedule (SMS code `SmsNotAttempted`, WhatsApp code `NotAttempted`). That is only:
  the address could not be looked up (DNS failure), the secure connection could not be set up (TLS failure), or the
  connection was refused. A connection error is counted only when its cause is a refusal; any other connection error
  stays unclear. For WhatsApp it also covers the case where the sender could not be created inside the process. A timeout,
  a connection that broke after it opened, or anything else unclear still ends **Unknown**.
- **Meta's retryable codes** (checked against Meta's error-code page on 2026-12-14): 130429 throughput limit, 131056 too
  many messages to the same pair, 131000 generic error, 133004 server temporarily unavailable, 131016 service
  unavailable, 2 API service temporarily down, 4 too many API calls, 80007 rate limit on the business account. Code
  131048 (spam rate limit) was removed from the list: Meta gives no retry advice for it (it is a quality restriction), so
  it is now Failed and a person has to resend it. Code 131049 stays Failed: Meta says wait at least 24 hours, and our
  retry schedule is faster.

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
| Failed, NotSent, Expired, Skipped | Resend: back to Queued, attempts reset, a past `ExpiresAt` cleared (noted in the audit text). Refused (`400`) when the row's attachment is no longer stored (see "Attachments" below) |
| Unknown | Mark as sent (status Sent, code `MARKED_SENT`, `SentAt` left empty) or Resend anyway (needs `confirmDuplicate: true`: the recipient may get it twice). Resend is refused in the same way when the attachment is gone |
| Queued | Cancel: status Skipped, code `CANCELLED` |
| Sending | none: "This message is being sent right now. Try again in a minute." (`409`) |
| Sent, Delivered, Read | none |
| any sensitive row (OTP) | none: no body is stored, so it cannot be resent (`400`) |

  **Attachments.** The bytes of an attachment are emptied as soon as its message reaches any final status (Sent,
  Delivered, Read, Failed, NotSent, Skipped, Expired or Unknown, also when an administrator marks it sent or cancels it).
  A message waiting for a retry keeps its bytes. When a module repeats a request with the same `SourceKey` and that
  requeues a Failed, NotSent, Skipped or Expired row, the new request's bytes are stored again. Resend on a row whose
  attachment was emptied is refused with: "The attachment is no longer stored. Send it again from the module." Nothing is
  changed and no audit row is written. In practice: a failed Stock Reconciliation email cannot be resent from this screen;
  send the report again from the module (it has no `SourceKey`, so that queues a new message).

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


## Moving modules onto the service

Every sender that existed before this service (Contact Us, Stock Reconciliation, Compliance, Welfare, Guest House,
Farmer OTP and the IFMS push hook) can now send through it. Each module keeps its own business logic (who gets a
message, which template, when). Only the last step, the actual send, branches: the module's own old sender when its switch
is off, `INotificationService` when it is on. **Every switch is off by default, so nothing changes until you turn one on.**
The old code is still there. The IFMS run summary email, its WhatsApp alert and the OTP relay are not moved; the report
`send-mail` stubs send nothing and are not touched.

### The switches

One true / false value per module under `Notifications:Modules:<Name>`. They are listed, all `false`, in
`SpicAPI/appsettings.json`. To switch one on in Azure, set the environment variable (for example
`Notifications__Modules__GuestHouse=true`) and restart. The value is read on every send, so switching back is the same
steps with `false` (or removing the variable). A missing key, an unknown name or any value that is not `true` is off.
`Ifms` is read from the IFMS automation's own configuration, because it is a separate process.

| Switch | Where | Old path (switch off) | New path (switch on) | Still goes by the old path even when on |
|---|---|---|---|---|
| `ContactUs` | `SpicAPI` | `ContactUsMailService` (MailKit) sends one email to the list in `Alerts:Email:To`, Reply-To the enquirer | one email row, all configured addresses on one message, same Reply-To, subject and body | the message cannot be copied exactly (see below) |
| `StockReconciliation` | `SpicAPI` | `ContactUsMailService` sends the report (`send-email`) or the daily mail with the `.xlsx` to the typed To / Cc | one email row with the same workbook, To and Cc | the message cannot be copied exactly (see below) |
| `Compliance` | `SpicAPI` | `ComplianceMailService` sends one email per address on a background task | one email row per address, found by user id | the message cannot be copied exactly, or the enqueue failed (see below) |
| `Welfare` | `SpicAPI` | `WelfareWhatsAppNotifier` sends the template through the WhatsApp library and records it in `GuestHouseWhatsAppNotifications` | one WhatsApp row per recipient, same template, language and parameters | a number typed with a doubled `00`; a request the library rejects |
| `GuestHouse` | `SpicAPI` | `GuestHouseWhatsAppNotifier` sends the template through the WhatsApp library and records it in `GuestHouseWhatsAppNotifications` | one WhatsApp row for the first guest, same template, language and parameters | a number typed with a doubled `00`; a request the library rejects |
| `FarmerOtp` | `SpicAPI` | `ISmsSender.SendOtpAsync` | `SendNowAsync` (inline, a sensitive row) over the same sender | nothing: there is no fallback |
| `Ifms` | `SPIC.Ifms.Automation` (its own `appsettings.json` / environment) | the push sink posts to `api/IfmsAutomation/notify`, which does nothing | the push sink posts to `api/notifications/send` with an API key | nothing |

What stays the same on every module: who is chosen to get a message, the subject or template (name, language,
parameters) and the body, and everything the module checks before the send. Where the service cannot reproduce a message
exactly, that one message goes by the old path and one warning is logged (never an address or a number). When the
enqueue itself fails, each module does something different:
- **Compliance**: any enqueue failure sends that event by the old path (one warning).
- **Guest House and Welfare**: only a request the library rejects as invalid (`ArgumentException`) goes by the old path;
  any other failure sends nothing (one warning), because the row may have been stored.
- **Contact Us and Stock Reconciliation**: no fallback; the caller gets the error (500 for Contact Us, 502 or `Sent=false`
  for Stock Reconciliation).
- **Farmer OTP**: no fallback; the farmer gets a 502.

If the `Notifications` settings cannot be read at all (a malformed value, for example `Notifications__PollSeconds=abc`),
every SpicAPI module switch counts as off, so every module uses its old path (the IFMS switch lives in the automation service's own settings and is not affected); one warning naming the exception type is logged.

Before you switch **any** module on: the notification tables and the dispatcher must be live in that environment
(`Notifications:DispatcherEnabled`, not a Development host), and the channel must be switched on and set up as
described in "Channel rules" (`Notifications:ChannelEnabled:<Kind>` not `false`, provider settings present). A message
queued for a channel that is off ends Skipped; one queued with no dispatcher waits as Queued.

### What to do before each switch, and what changes

**Contact Us** (`ContactUs`). Needs the Email channel and `Alerts:Email` with a Host, a From address and the `To` list. The
notification service reads the same `Alerts:Email` section as the old sender, but through a second options class whose
From name defaults differ ("SPIC IFMS Automation" against "SPIC"): if the two would send a different From address or From
name, the module stays on the old path with a warning. **Set `Alerts:Email:FromName` explicitly, to the same name the
library's Email settings use**; if it is left out, the two defaults differ and the switch stays on the old path for every
message, with only a warning. Changes:
- The page still answers "sent" at once, but that now means **queued**. The email leaves within one poll. If SMTP then
  fails, it is retried up to 5 times and ends `NotSent`; the visitor never sees that, the admin screen does.
  Only a failure to save the message (database down) gives the caller the same 500 as before. There is **no fallback**
  to the old sender for that.
- Old path used for this one message: a missing Host (the old service then throws its own error, the same 500), a
  configured address with a display name or that cannot be parsed, a subject that is blank, has outer spaces or is
  longer than 200 characters, an empty body, a From mismatch as above.
- The To header shows each address in lower case and once. The mailbox is the same.
- The admin list shows only the first address in the Recipient column (the rest are in the payload).

**Stock Reconciliation** (`StockReconciliation`). Same prerequisites as Contact Us. Covers both the report email
(`send-email`) and the daily mail. Changes:
- "Emailed successfully" now means **queued**, as for Contact Us. A failure to queue still gives the same 502 or
  `Sent=false` message as before.
- Old path used for this one message: a To address with a display name or that cannot be parsed, an empty To list, a
  subject that is blank, has outer spaces or is over 200 characters, an attachment over `Notifications:MaxAttachmentBytes`
  (default 10 MB), an empty or nameless attachment, a content type that is not plain `type/subtype`, an empty body, a
  From mismatch. No To / Cc address is dropped or changed (Cc keeps its case and repeats).
- No `SourceKey`: every call sends, as today.
- Because the workbook is emptied once the email reaches a final status, an administrator **cannot resend it** from the
  admin screen; send the report again from the module.

**Compliance** (`Compliance`). Switch on `Compliance:EmailEnabled=true` as well, or nothing is sent either way (with it off
the switch changes nothing: the old path would send nothing too). Needs the Email channel and `Alerts:Email` with a Host and From
address, the same From as in Contact Us. Changes:
- One email per distinct address, found from the user ids by the rule "Identity email only" (`ContactRule`). A user with no
  Identity email gets no mail, even if the employee record has one, exactly as today.
- Old mail was one background attempt and never retried. Now it is queued, retried up to 5 times and visible on the
  admin screen. A temporary SMTP outage delivers late instead of never.
- If the message cannot be copied exactly (sender mismatch, subject blank, over 200 characters or with outer spaces,
  empty body, an address over 200 characters or with a display name), or the enqueue fails for any reason, that event
  goes by the **old sender** with one warning (exception type only). In that rare case a repeat email is possible. The
  in-app notices are always written and no push is added.

**Welfare** (`Welfare`) **and Guest House** (`GuestHouse`). Need the WhatsApp channel and settings
(`WhatsApp:AccessToken`, `PhoneNumberId`, `ApiVersion`, `DefaultCountryCode`) and the module's own settings exactly as
today: `WelfareWhatsApp:Enabled` or `GuestHouseWhatsApp:Enabled`, and each template's name and the exact registered
language code. The switch changes only the final send. Phone numbers are read with `PhoneFormat = International`, so a
foreign number reaches Meta with the same digits as before. Changes:
- Delivery is no longer inside the request: the message leaves at the dispatcher's next poll.
- Retries: today nothing is retried. With the switch on, a clear Meta answer with a retryable code, or a failure before
  Meta was contacted, is retried up to `Notifications:MaxRetries` and then ends `NotSent`.
- **An unclear answer** (timeout, network error, HTTP 5xx without a retryable code) ends `Unknown` and is **never
  resent**. A repeat of the same event does not send it again either; an administrator decides on the admin screen. Today
  a repeat event after an unclear answer would re-send. A `Failed` or `NotSent` row is requeued by a repeat event, as the old path re-claimed
  a Failed row.
- Where the messages are recorded: the admin screen (module `Welfare` or `GuestHouse`, title "Welfare: <type>" or "Guest
  House: <type>", key `app:{id}:{type}:c{cycle}` per recipient for Welfare, `booking:{id}:{type}` for Guest House), **not**
  `GuestHouseWhatsAppNotifications`. The rows have no `TargetUserId`, so Welfare's `RecipientUserId` is not kept. A person
  with no usable number leaves no row at all (the old path wrote a Failed row; Meta was never called either way).
- Old path used for that one message: a number that still starts with `00` after the first clean-up (a doubled prefix, so a second
  clean-up by the library would change it), or a request the library rejects with `ArgumentException`. Welfare decides this
  per recipient.
- Any other failure while saving the row: nothing is sent by the old path as well, because the row may have been
  stored and a second WhatsApp must never be possible. One error is logged with the exception type.
- Guest House sends to the first guest by Id (never the booker); Welfare keeps its own recipient rules (below).

**Farmer OTP** (`FarmerOtp`). Needs `Notifications:ChannelEnabled:Sms` true (it is in `appsettings.json`) and the `Sms`
provider set up as today. If the SMS channel is off every code gets a 502. Everything before the send is unchanged: the
bad-number 400, the Production gate (503 without a real SMS provider), the 30-second cooldown, the per-number, per-IP
and global caps, the staff and dealer 409, and the challenge row. The same 10 digits reach the SMS sender as today. Changes:
- **Any failure answers 502 and never falls back to the old sender**, whatever the cause (provider refusal, unclear
  answer, a throw inside the service, a database error saving the notification row). The farmer asks again after the cooldown.
- Each OTP now writes one sensitive row: title "Sensitive message", no body or code in any column, phone masked to its
  last four digits, kept 7 days. Status Sent, Failed, Skipped or Unknown. It is never retried and never resent. An unclear
  answer still gives the farmer a 502 and the row is Unknown.
- A code made by the provider (the APM gateway) is still passed back, re-hashed into the challenge row and checked as before.
- The send is cut off after the send timeout (`LockSeconds` minus 20, 100 s by default) and recorded Unknown. Two
  small database writes are added per OTP.

**IFMS** (`Ifms`). Only the push hook moves. Today it posts to an endpoint that does nothing, so **switching it on
creates push messages that did not exist before**: that is its purpose. First:
1. Make sure the push channels (Fcm, Apns, WebPush, Windows) are set up and switched on in the API, as in "Push channels".
2. In the administrator's screen, create an API client for IFMS (Notifications > API clients > New API client). Allowed
   channels: Fcm, Apns, WebPush, Windows. Give it a **fixed audience**: a role and / or the permission `IfmsAutoImport`
   (the page right behind the IFMS Auto Import menu entry). Without a fixed audience the door answers 400 and nothing
   is sent. Copy the key (shown once).
3. On the automation server put the key in `Alerts__Push__NotificationKey` (in `/opt/spic-ifms/secrets.env`, never in
   `appsettings.json`), **set** `Alerts__Push__Enabled=true` and `Alerts__Push__ApiBaseUrl` to the SpicAPI address (the
   shipped defaults are `false` and empty), set `Notifications__Modules__Ifms=true` and restart the automation service.
   If the module switch is on but push is not enabled (or the base address is empty), nothing is sent **and nothing is
   logged**: the push sink returns silently.

With it on, the push goes to `POST /api/notifications/send` with `X-Notify-Key`, `toMyAudience: true`, the four push
channels and route `/IfmsAutoImport` (the page a tap opens). The title and text are the same as the old payload. The
people who receive it are the active users the client's audience resolves to (the role AND a designation that grants the
permission; Admin and SuperAdmin only if their designation grants it), on every active device. Source keys keep a repeat
from sending twice: `ifms:run:{RunId}` for a run summary, `ifms:captcha:{challengeId}:{round}` for a CAPTCHA wait, and for
a notice the title plus the UTC minute (two different notices with the same title inside one minute become one push). An
empty key sends nothing and logs one warning that names only the setting. A failed post is logged (status number) and
never stops the run. An urgent CAPTCHA prompt goes at normal priority. The IFMS email and WhatsApp alerts are untouched.

### Switching on, and switching back, without losing or doubling a message

The module switch only decides where **new** sends go. Rows already queued in the service are still sent by the
dispatcher after you switch back; nothing is deleted.

For Guest House and Welfare, a message caught in the middle of a switch is guarded in both directions, so the guest or
staff member does not get it twice:
- **Switch on after it was off.** Before queueing, the new path looks in `GuestHouseWhatsAppNotifications`. A row there that
  is not `Failed` (Sent, or still Sending) means the old path already owns that message, and nothing new is sent. A
  `Failed` old row does not block it. If that old table cannot be read, nothing is sent for that message (logged), because
  it might be a repeat.
- **Switch back to off after it was on.** Rows that are still `Queued` are still sent by the service after the switch is off, as long as the dispatcher and the
  WhatsApp channel are running, so normally leave them alone. Only if they will not be sent (dispatcher stopped or channel off), cancel them first (admin screen, Messages
  tab, filter by module, Cancel): a cancelled message is not sent again by the old path unless the module's event fires again, and a row left `Queued` blocks the old path for that event. Before sending, the old path looks for a WhatsApp row for the same module and key
  (and the same recipient for Welfare) in the notification table. A row that is Queued, Sending, Sent, Delivered, Read or
  Unknown means the service owns that message, and the old path does not send. A Failed, NotSent, Skipped or Expired row
  does not own it, so the old path may send. If the notification table cannot be read (tables missing, database briefly
  down), the old path sends as it always did: this check never stops a send.
- **Rolling restart.** While replicas restart, one may run with the switch off and another with it on. If the **same**
  event for the **same** booking or application reaches both at the same instant, each can see the other's record
  still empty, and the message can go twice. Switch at a quiet hour, or with one replica.

Contact Us, Stock Reconciliation, Compliance and Farmer OTP have no once-only rule today, so they have no such guard: each call
sends, on whichever path is active.

### The order to turn them on

One at a time. After each, send a real message, then open `/NotificationAdmin` (Messages tab, filter by module) and check
the row appears, reaches `Sent` and that the Channels tab shows the channel `Ready`. Wait a day if you can. Only then
switch the next one.

1. **Contact Us.** Plain email, one recipient list, the smallest and most visible. A visitor's test enquiry proves the
   Email channel and `Alerts:Email` work through the service.
2. **Stock Reconciliation.** The same email path, now with an attachment: proves attachments and the From-name match.
3. **Compliance.** Email again but many messages per event and a user-id lookup; also needs `Compliance:EmailEnabled`.
4. **Welfare.** The first WhatsApp module, several recipients per event, no money or booking attached. Proves the
   WhatsApp channel, `Unknown` handling and the switch-over guard.
5. **Guest House.** WhatsApp to guests (including foreign numbers), tied to bookings and payments, so it goes after
   Welfare has shown the WhatsApp path is sound.
6. **Farmer OTP.** SMS to the public, and the code is what lets a farmer sign in: a failure locks people out (502, no
   fallback). It goes late, once the SMS channel has proved itself.
7. **IFMS.** Last, because it needs the push channels live and an API client first, and it adds pushes that never existed.

### Which address or number each module uses

| Module | Where the address or number comes from | Library rule used |
|---|---|---|
| Contact Us | `Alerts:Email:To` (a list of configured addresses); Reply-To the enquirer | listed addresses, `EmailAsOneMessage` |
| Stock Reconciliation | the typed To and Cc, split on `;` `,` and line breaks | listed addresses, `EmailAsOneMessage` |
| Compliance | `AspNetUsers.Email` only (no employee-record email), trimmed, one message per distinct address ignoring case | user ids, `ContactRule` Identity only |
| Welfare | dealer: `DealerRegistration.WhatsAppNumber`; staff (RM by region, SMM by state, holders of SDWA and SDWAAdmin): `EmployeeInformation.OfficialPhoneNumber` only (no Identity phone), de-duplicated by the cleaned number | listed numbers, `PhoneFormat.International` |
| Guest House | `GuestHouseBookingGuest.PhoneNumber` of the first guest by Id | listed number, `PhoneFormat.International` |
| Farmer OTP | the farmer's own request, cleaned to 10 digits starting 6 to 9 (`FarmerPhone.Normalise`) | listed number, sent to the SMS sender as the bare 10 digits |
| IFMS | the API client's fixed audience | audience (`toMyAudience`) |

The modules do not agree with each other, and none was changed to agree: the library's default (Identity email, then the
employee's email; the official phone, then the Identity phone) is **not** used by any module today. Welfare takes the
newest active login of the same role for RM and SMM, where the library default would take the newest active login of any
role, so Welfare keeps choosing its own recipients and hands the library the numbers.

## Configuration (`Notifications` section)

| Key | Default | Meaning |
|---|---|---|
| `DispatcherEnabled` | `true` (`false` in `appsettings.Development.json`) | Run the dispatcher loop and the retention clean-up in this process. |
| `MaxRetries` | `5` | Retries after the first try; then `NotSent`. |
| `RetryDelaysMinutes` | `[1, 5, 30, 120, 360]` | Wait before retry n (the last value repeats if there are more retries). |
| `PollSeconds`, `BatchSize` | `5`, `20` | Loop interval (an enqueue in the same process wakes it at once) and the most rows one lane takes in one claim (each channel kind has its own lane; a lane also never has more than `PerChannelConcurrency` sends in progress, so with the defaults 4 is what binds). After a failed pass (database down, migration missing, bad config value) the loop waits `PollSeconds` x 2^failures, at most 5 minutes, logging the first failure as an error and the rest as one warning each, until a pass succeeds. |
| `LockSeconds` | `120` (at least 30) | How long a claim holds a row; a send is cut off 20 seconds before. |
| `PerChannelConcurrency` | `4` | Rows of one channel kind (one lane) sent at once, per replica (each API replica runs its own dispatcher, and every channel kind has its own lane, so the total can be up to 4 per kind). |
| `RetentionDays`, `SensitiveRetentionDays` | `180`, `7` | Daily clean-up of final rows by age (`CreatedAt`). Queued and Sending rows are kept, except a sensitive row stuck Sending whose lock expired over 7 days ago. `0` turns a rule off. Nothing is deleted while `DispatcherEnabled` is false. |
| `MaxAttachmentBytes` | `10485760` | Attachment total per message. |
| `Modules:<Name>` | `false` for every module | One switch per module: `true` sends that module's messages through this service instead of its own old sender. Read on every send. See "Moving modules onto the service". |
| `Push:DefaultTimeToLiveHours` | `72` | How long a provider holds an undelivered push (see Push channels). |
| `ChannelEnabled` | Email, Sms, WhatsApp `true`; push (Fcm, Apns, WebPush, Windows) `false` | `false` marks that channel's rows `Skipped`. |

`DispatcherEnabled` is `false` in ANY host whose environment is Development (`appsettings.Development.json`), so such a
host never sends, marks Skipped or deletes another environment's queue. Messages are still accepted and stored there, but
are not delivered until `Notifications__DispatcherEnabled=true` is set: a hosted Development environment that should send
must set it. Production (environment Production) is unaffected. For a local run against the local database only, set it
and switch real sending off with `Notifications__ChannelEnabled__Email=false` (likewise `Sms`, `WhatsApp`).
