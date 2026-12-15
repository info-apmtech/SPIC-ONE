# Notification Service Push Channels Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add the four push channel plug-ins (FCM, APNs, web push, Windows/WNS) to `SPIC.Notifications`, inert until the owner supplies accounts.

**Architecture:** Fan-out already exists: `NotificationService.ExpandAsync` writes one row per active device (`Recipient = "device:<id>"`, `DeviceId` set), and the processor already deactivates `DeviceId` on `InvalidRecipient`. This plan adds a shared `PushChannelBase` that loads the device row at send time, checks it, and hands the real token to a provider-specific subclass; every HTTP call goes through one small `IPushTransport` so tests use a fake. Auth (Google OAuth JWT, APNs ES256 JWT, VAPID, Entra client credentials) and RFC 8291 encryption are hand-written on .NET cryptography: no new NuGet package.

**Tech Stack:** .NET 10, `System.Security.Cryptography` (RSA, ECDsa, ECDiffieHellman, HKDF, AesGcm), `IHttpClientFactory`, `System.Text.Json`.

**Spec:** `docs/superpowers/specs/2026-12-12-notification-service-design.md` (5.5, 5.6, 5.7, 5.11, 7). Guide: `docs/notification-service.md`. Plan 1 (foundation): `docs/superpowers/plans/2026-12-12-notification-service-foundation.md`.

**Provider documentation checked (2026-12-13):**
- FCM HTTP v1: firebase.google.com/docs/cloud-messaging/error-codes, /docs/reference/fcm/rest/v1/projects.messages (+ /send), /docs/cloud-messaging/send/v2-api (Context7 `/websites/firebase_google`). UNREGISTERED = 404 → remove token; INVALID_ARGUMENT = 400 (BadRequest field violation names the field); QUOTA_EXCEEDED = 429, back off at least 1 minute; UNAVAILABLE 503 / INTERNAL 500: honour Retry-After, back off; SENDER_ID_MISMATCH = 403; scope `https://www.googleapis.com/auth/firebase.messaging`; `android.collapse_key` allows only 4 keys at a time (so we use `android.notification.tag` instead); `android.ttl` "<n>s", max 2,419,200; payload limit 4096 bytes; reserved data keys `from`, `gcm*`, `google*`.
- APNs: developer.apple.com/documentation/usernotifications/handling-notification-responses-from-apns, /sending-notification-requests-to-apns, /establishing-a-token-based-connection-to-apns (Context7 `/websites/developer_apple_usernotifications`). 410 Unregistered/ExpiredToken and 400 BadDeviceToken = dead token; 403 ExpiredProviderToken / InvalidProviderToken = new JWT; 429 TooManyRequests = retry with delay; 5xx = retry after 15 minutes; do not retry BadDeviceToken, DeviceTokenNotForTopic, Forbidden, ExpiredToken, Unregistered, PayloadTooLarge; JWT refreshed no more than every 20 and no less than every 60 minutes; `apns-collapse-id` ≤ 64 bytes; payload ≤ 4096 bytes.
- Web push: RFC 8291 (aes128gcm, Appendix A test vector, rs 4096, delimiter 0x02, 86-octet header), RFC 8292 (VAPID: `vapid t=<jwt>, k=<key>`, ES256, `aud` = origin of the push resource, `exp` ≤ 24 h, `sub` optional contact URI), RFC 8030 (TTL, Urgency, Topic headers; 404/410 = subscription gone).
- WNS: learn.microsoft.com previous-versions/windows/apps/hh465435 (headers and response codes) and windows-app-sdk push-quickstart (Entra token: `POST https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token`, `grant_type=client_credentials`, scope `https://wns.windows.com/.default`). 401 = new token; 404/410 = channel gone; 406 = throttled; 413 = over 5000 bytes; X-WNS-Tag ≤ 16 chars; X-WNS-Status `received | dropped | channelthrottled`. The current headers page (push-request-response-headers) returned 404, so X-WNS-Priority and Retry-After are **not** used or relied on.

## Global Constraints

- Branch: `claude/notification-push-channels-eacde7` (worktree of `feature/notification-service` tip `0f37e27f`). Commit by explicit path only, never `git add -A` / `git commit -a`. Do not push, merge or deploy. Commit messages end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- No schema change and no migration (the existing `NotificationDevices` columns suffice). V44 is notifications; V45 is taken by another branch.
- No new NuGet package.
- Channels are singletons implementing `INotificationChannel`, found by the reflection scan in `AddSpicNotifications`. Every push channel: `ResendAfterCrash => true`.
- Outcomes are `ChannelSendResult` (Sent, RetryableFailure, PermanentFailure, InvalidRecipient, NotConfigured). Retries stay `Notifications:MaxRetries` = 5 then NotSent. `InvalidRecipient` means "this token is dead" and nothing else, because the processor deactivates the device on it.
- Option sections: `Notifications:Push`, `Notifications:Fcm`, `Notifications:Apns`, `Notifications:WebPush`, `Notifications:Windows`. Secret values (`Fcm:ServiceAccountJson`, `Apns:PrivateKey`, `WebPush:PrivateKey`, `Windows:ClientSecret`) never appear in any committed file; they come from environment variables (`Notifications__Fcm__ServiceAccountJson` etc.), which Container Apps fills from Key Vault.
- A channel with missing or unparsable credentials has `IsConfigured == false` and returns `NotConfigured` from `SendAsync`; it never throws at construction or startup.
- A device token never appears whole in a log line, an error code or message, `ProviderMessageId`, or any `NotificationMessages` column. Provider error bodies are never stored raw: only the provider's reason code plus our own fixed text.
- Every HTTP client used for push has `AllowAutoRedirect = false`.
- Tests: `internal static class XTests { public static void Run() }` in `SPIC.RegressionHarness`, `Check.That` / `Check.Equal` / `Check.Throws`, one line in `SPIC.RegressionHarness/Program.cs` after `NotificationWhatsAppChannelTests.Run();`. No test calls a real provider. Run: `dotnet run --project SPIC.RegressionHarness`. Baseline: 4572 passed, exactly 9 known failures.
- Never start the API with the committed appsettings (live servers). Never use `.claude/launch.json`.

## Review Focus

1. **A device changes owner between enqueue and send** (user A's queued push, token re-registered by user B): must not reach B. Pinned in Task 1 (`Push_DeviceMovedToAnotherUser_IsNotSent`).
2. **A configuration mistake looks like a dead token** (wrong Firebase project, wrong APNs topic, VAPID key mismatch, WNS app mismatch): must not deactivate every device. Pinned in Tasks 2–5 (`Fcm_SenderIdMismatch_IsPermanentNotInvalid`, `Apns_DeviceTokenNotForTopic_IsPermanentNotInvalid`, `WebPush_403_IsPermanentNotInvalid`, `Wns_403_IsPermanentNotInvalid`).
3. **A registered web-push endpoint or WNS URI that points at an arbitrary host** (server-side request forgery): refused at registration and again at send. Pinned in Task 1 (`TokenRules_*`) and Task 6 (`Register_RejectsForeignWebPushEndpoint`).
4. **A long or non-ASCII title/body** (Tamil text, emoji): trimmed to fit the provider limit without splitting a character. Pinned in Task 1 (`PushContent_Fit_KeepsSurrogatePairsAndByteBudget`).
5. **A provider error that quotes the token**: stored text has the token removed. Pinned in Task 1 (`Push_ScrubsTokenFromResult`).

---

## File Structure

```
SPIC.Notifications/Abstractions/INotificationChannel.cs      ChannelSendResult gains RetryAfter (Task 1)
SPIC.Notifications/NotificationOptions.cs                    IsChannelEnabled(kind) (Task 1)
SPIC.Notifications/Dispatch/NotificationProcessor.cs         honours RetryAfter; uses IsChannelEnabled (Task 1)
SPIC.Notifications/NotificationServiceExtensions.cs          AddPushChannelServices(config) (Task 1)
SPIC.Notifications/Channels/Push/
  PushHttp.cs              PushHttpRequest, PushHttpResponse, IPushTransport, HttpPushTransport (Task 1)
  PushDevices.cs           PushDevice, IPushDeviceStore, EfPushDeviceStore (Task 1)
  PushChannelBase.cs       device checks, scrubbing (Task 1)
  PushContent.cs           Fit, CollapseId, ShortTag, TtlSeconds, ParseRetryAfter, Base64Url (Task 1)
  PushTokenRules.cs        per-platform token validation, host allow-lists (Task 1)
  PushOptions.cs           Notifications:Push (Task 1)
  PushRegistration.cs      AddPushChannelServices (Task 1; Tasks 2-5 add one line each)
SPIC.Notifications/Channels/Fcm/   FcmOptions, FcmChannel, IFcmAccessTokenSource, GoogleServiceAccountTokenSource, GoogleJwt (Task 2)
SPIC.Notifications/Channels/Apns/  ApnsOptions, ApnsChannel, ApnsTokenSigner (Task 3)
SPIC.Notifications/Channels/WebPush/ WebPushOptions, WebPushChannel, WebPushEncryptor, VapidSigner (Task 4)
SPIC.Notifications/Channels/Windows/ WindowsPushOptions, WnsChannel, IWnsAccessTokenSource, EntraWnsTokenSource (Task 5)
SpicAPI/Controllers/NotificationsController.cs              token validation on register; GET webpush/public-key (Task 6)
SpicAPI/appsettings.json                                    non-secret push keys (Task 6)
docs/notification-service.md                                push section (Task 7)
SPIC.RegressionHarness/NotificationPushBaseTests.cs, NotificationFcmChannelTests.cs, NotificationApnsChannelTests.cs,
  NotificationWebPushChannelTests.cs, NotificationWnsChannelTests.cs, NotificationPushWiringTests.cs
```

---

### Task 1: Shared push foundation

**Files:**
- Modify: `SPIC.Notifications/Abstractions/INotificationChannel.cs`, `SPIC.Notifications/NotificationOptions.cs`, `SPIC.Notifications/Dispatch/NotificationProcessor.cs`, `SPIC.Notifications/NotificationServiceExtensions.cs`
- Create: the seven files under `SPIC.Notifications/Channels/Push/`
- Test: `SPIC.RegressionHarness/NotificationPushBaseTests.cs`, register in `Program.cs`

**Interfaces:**
- Produces:
  - `ChannelSendResult(..., string? ProviderGeneratedCode = null, TimeSpan? RetryAfter = null)` (new last positional parameter).
  - `NotificationOptions.IsChannelEnabled(NotificationChannelKind kind) : bool` (missing key: true for Email/Sms/WhatsApp, false otherwise; moved from the processor's private `IsEnabled`).
  - `sealed record PushHttpRequest(string Client, HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, byte[]? Body, string? ContentType, bool Http2 = false)`; `sealed record PushHttpResponse(int Status, IReadOnlyDictionary<string, string> Headers, string Body)` (headers case-insensitive; body truncated to 64 KB); `interface IPushTransport { Task<PushHttpResponse> SendAsync(PushHttpRequest request, CancellationToken ct); }`. Client names: `PushHttpClients.Fcm = "push.fcm"`, `Apns = "push.apns"`, `WebPush = "push.webpush"`, `Wns = "push.wns"`, `OAuth = "push.oauth"`.
  - `sealed record PushDevice(int Id, string UserId, NotificationDevicePlatform Platform, string Token, bool IsActive)`; `interface IPushDeviceStore { Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct); }`.
  - `abstract class PushChannelBase(IPushDeviceStore devices) : INotificationChannel` with `abstract NotificationChannelKind Kind`, `abstract bool IsConfigured`, `bool ResendAfterCrash => true`, `protected abstract IReadOnlyCollection<NotificationDevicePlatform> Platforms`, `protected abstract string? ValidateToken(PushDevice device)` (null = valid), `protected abstract Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)`.
  - `static class PushContent`: `(string Title, string Body) Fit(string title, string? body, int maxBytes)` (UTF-8 bytes of title+body ≤ maxBytes; title capped at 200 chars first; body trimmed with "…"; never splits a surrogate pair); `string CollapseId(Guid id)` = `id.ToString("N")`; `string ShortTag(Guid id)` = first 16 chars of `CollapseId`; `int TtlSeconds(DateTime? expiresAt, int defaultHours, DateTime nowUtc, int maxSeconds)` (expiresAt given: seconds left, at least 0; else defaultHours*3600; clamped to maxSeconds); `TimeSpan? ParseRetryAfter(PushHttpResponse r, DateTime nowUtc)` (delta-seconds or HTTP date, null when absent/invalid); `string Base64Url(byte[])`, `byte[] FromBase64Url(string)`; `IReadOnlyDictionary<string,string> DataWithRoute(NotificationDelivery d)` = payload Data plus `route` (when set) plus `notificationId` = message id "D".
  - `static class PushTokenRules`: `string? Validate(NotificationDevicePlatform platform, string token, IReadOnlyCollection<string> webPushHosts, IReadOnlyCollection<string> wnsHostSuffixes)`; `bool HostAllowed(Uri uri, IReadOnlyCollection<string> entries)` (entry starting with "." = suffix match, else exact; https, default port, no user-info only); `static readonly string[] DefaultWebPushHosts = { "fcm.googleapis.com", "updates.push.services.mozilla.com", "push.services.mozilla.com", "web.push.apple.com", ".notify.windows.com" }`; `DefaultWnsHostSuffixes = { ".notify.windows.com" }`; `WebPushSubscription? ParseSubscription(string token)` returning `record WebPushSubscription(Uri Endpoint, byte[] P256dh, byte[] Auth)`.
  - `PushOptions` (section `Notifications:Push`): `int DefaultTimeToLiveHours = 72`.
  - `internal static IServiceCollection AddPushChannelServices(this IServiceCollection services, IConfiguration config)`: binds `PushOptions`, registers `IPushTransport` → `HttpPushTransport`, `IPushDeviceStore` → `EfPushDeviceStore` (singleton over `IServiceScopeFactory`), and the five named `HttpClient`s (all `AllowAutoRedirect = false`, timeout 30 s; `push.apns` uses a `SocketsHttpHandler` and requests are sent `HttpVersion.Version20` with `HttpVersionPolicy.RequestVersionExact` when `Http2`). Called once from `AddSpicNotifications`.

- [ ] **Step 1: Write the failing tests** in `NotificationPushBaseTests` with a `TestPushChannel : PushChannelBase` (Kind Fcm, Platforms {Android}, records the device it was given, returns a scripted result) and a dictionary-backed `IPushDeviceStore`:
  - `Push_NotConfigured_ReturnsNotConfiguredWithoutLoadingDevice` — `IsConfigured=false` → `NotConfigured`, store never called.
  - `Push_NoDeviceId_IsPermanent` — `DeviceId=null` → PermanentFailure, code `"NoDevice"`.
  - `Push_DeviceMissingOrInactive_IsPermanentNotInvalid` — code `"DeviceInactive"`, outcome PermanentFailure (never InvalidRecipient).
  - `Push_DeviceMovedToAnotherUser_IsNotSent` — device.UserId "B", message.TargetUserId "A" → PermanentFailure `"DeviceMoved"`, subclass not called.
  - `Push_WrongPlatform_IsPermanent` — iOS device on the FCM test channel → `"WrongPlatform"`.
  - `Push_BadToken_IsInvalidRecipient` — `ValidateToken` returns an error → InvalidRecipient `"BadToken"`, subclass not called.
  - `Push_PassesRealTokenToSubclass` — subclass receives the device row's token; `delivery.Recipient` stays `"device:7"`.
  - `Push_ScrubsTokenFromResult` — subclass returns ErrorMessage and ProviderMessageId containing the token → neither contains the token; contains `"[token]"`.
  - `PushContent_Fit_KeepsSurrogatePairsAndByteBudget` — Tamil + emoji body of 5000 chars, budget 300: UTF-8 bytes ≤ 300, ends with "…", no lone surrogate (`char.IsHighSurrogate(last char before …)` is false).
  - `PushContent_TtlSeconds` — null expiry → 72*3600; expiry 10 min ahead → 600 (±2); past → 0; huge → maxSeconds.
  - `PushContent_ParseRetryAfter` — `"120"` → 120 s; HTTP date 3 min ahead → ~180 s; `"abc"` → null.
  - `TokenRules_*`: Android token `"abc:DEF_123-x"` valid, `"bad token"` invalid; iOS 64 hex valid, 63 hex invalid; Web subscription JSON with endpoint `https://fcm.googleapis.com/fcm/send/x`, 65-byte p256dh starting 0x04, 16-byte auth → valid; same with endpoint `https://evil.example/x`, `http://fcm.googleapis.com/x`, `https://user@fcm.googleapis.com/x`, `https://fcm.googleapis.com:8443/x`, 15-byte auth → each invalid; Windows `https://wns2-by3p.notify.windows.com/?token=AwY` valid, `https://notify.windows.com.evil.example/` and `https://evilnotify.windows.com/` invalid.
  - `Processor_HonoursRetryAfter` (uses the processor test fixture pattern from `NotificationDispatchTests`): a channel returning RetryableFailure with `RetryAfter = 2 h` on attempt 1 → row Queued with `NextAttemptAt` ≥ now + 119 min (policy alone would give 1 min); `RetryAfter = 30 s` → policy's 1 min wins; `RetryAfter = 3 days` → capped at 24 h.
  - `Options_IsChannelEnabled` — defaults Email/Sms/WhatsApp true, Fcm false; `{"fcm": true}` (any case) → true.

- [ ] **Step 2: Run** `dotnet run --project SPIC.RegressionHarness` — expected: build fails (types missing).

- [ ] **Step 3: Implement.** `PushChannelBase.SendAsync` order: not configured → NotConfigured; then DeviceId; then store lookup; then owner (only when `TargetUserId` is not null); then platform; then `ValidateToken`; then `SendToDeviceAsync`; then scrub `ErrorCode`, `ErrorMessage` and `ProviderMessageId`: every string from `protected virtual IEnumerable<string> SecretsOf(PushDevice d)` (default `{ d.Token }`; web push adds the endpoint URL and the keys) is replaced with `"[token]"`, ordinal ignore-case. A `SendToDeviceAsync` that throws is left to the processor (it records the exception type only and retries, since push may resend). `NotificationProcessor.Retry`: `next = max(policyNext, now + min(result.RetryAfter, 24 h))` when `RetryAfter` is set and a retry is allowed; `ClaimOutcome.RetryAfter = next - now`. Pass the result into `Retry` (signature change is private).

- [ ] **Step 4: Run the harness** — expected: the new checks pass; failures are exactly the 9 baseline ones.

- [ ] **Step 5: Commit** the files above: `feat(notifications): shared push channel base, transport and token rules`.

---

### Task 2: FCM channel (HTTP v1)

**Files:**
- Create: `SPIC.Notifications/Channels/Fcm/FcmOptions.cs`, `FcmChannel.cs`, `IFcmAccessTokenSource.cs`, `GoogleServiceAccountTokenSource.cs`, `GoogleJwt.cs`
- Modify: `SPIC.Notifications/Channels/Push/PushRegistration.cs` (one registration line)
- Test: `SPIC.RegressionHarness/NotificationFcmChannelTests.cs`

**Interfaces:**
- Consumes: Task 1 (`PushChannelBase`, `IPushTransport`, `PushContent`, `PushTokenRules`, `PushOptions`).
- Produces: `FcmOptions` (section `Notifications:Fcm`): `string? ProjectId`, `string? ServiceAccountJson` (secret), `string? ServiceAccountFile`; `FcmOptions.TryReadCredential(out FcmCredential c)` → `record FcmCredential(string ProjectId, string ClientEmail, string PrivateKeyPem)` (ProjectId from the option, else `project_id` in the JSON; false on any parse failure or missing field). `interface IFcmAccessTokenSource { Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct); }`. `static class GoogleJwt { string Create(string clientEmail, string privateKeyPem, DateTime nowUtc); }` (RS256; claims `iss`, `scope` = `https://www.googleapis.com/auth/firebase.messaging`, `aud` = `https://oauth2.googleapis.com/token`, `iat`, `exp` = iat + 3600). The token endpoint is always `https://oauth2.googleapis.com/token` (the JSON's `token_uri` is ignored so credentials are never posted elsewhere); cached until `expires_in - 300` s; a `SemaphoreSlim` stops concurrent refreshes.

- [ ] **Step 1: Write the failing tests** (fake `IPushTransport` recording requests and returning scripted responses; fake token source counting calls; device store with an Android device):
  - `Fcm_NotConfigured_WithoutCredential` — empty options → `IsConfigured` false, `SendAsync` NotConfigured; invalid JSON → false (no throw).
  - `Fcm_ProjectIdFromJson` — JSON with `project_id` "p1" and no option → request URI `https://fcm.googleapis.com/v1/projects/p1/messages:send`.
  - `Fcm_BuildsMessage` — body JSON: `message.token` = device token; `notification.title/body`; `data.route` = payload route; `data.notificationId` = message id; reserved keys (`from`, `gcm.x`, `google.y`, `message_type`, `notification`) dropped from data; `android.priority` "HIGH" for High priority else "NORMAL"; `android.ttl` "600s" for a 10-minute expiry; `android.notification.tag` = `CollapseId`; no `collapse_key`; whole body ≤ 4096 bytes for a 10,000-char body; header `Authorization: Bearer <fake token>`.
  - `Fcm_200_IsSent` — response `{"name":"projects/p1/messages/0:123"}` → Sent, ProviderMessageId that name.
  - `Fcm_404Unregistered_IsInvalidRecipient` — 404 with FcmError `UNREGISTERED` → InvalidRecipient code `"UNREGISTERED"`.
  - `Fcm_400TokenField_IsInvalidRecipient` — 400 INVALID_ARGUMENT with BadRequest fieldViolation `message.token` → InvalidRecipient `"INVALID_TOKEN"`; 400 with fieldViolation `message.data` → PermanentFailure `"INVALID_ARGUMENT"`.
  - `Fcm_SenderIdMismatch_IsPermanentNotInvalid` — 403 SENDER_ID_MISMATCH → PermanentFailure.
  - `Fcm_401_RefreshesTokenOnceThenRetryable` — first 401 then 200 → Sent, token source called with `forceRefresh: true` once; 401 twice → RetryableFailure `"AUTH"`, exactly 2 requests.
  - `Fcm_429_RetryAfterAtLeastOneMinute` — 429 no header → RetryAfter 1 min; `Retry-After: 300` → 5 min.
  - `Fcm_503_HonoursRetryAfter` — 503 `Retry-After: 30` → RetryableFailure, RetryAfter 30 s; 500 → RetryableFailure.
  - `Fcm_ErrorTextNeverHoldsTokenOrRawBody` — error body containing the token and the word "SECRETBODY" → stored ErrorMessage contains neither.
  - `GoogleJwt_SignsVerifiably` — generate RSA 2048, export PKCS#8 PEM, create JWT; header `alg` RS256; claims as listed; signature verifies with the public key (`RSASignaturePadding.Pkcs1`, SHA-256).

- [ ] **Step 2: Run the harness** — expected: build fails.
- [ ] **Step 3: Implement** `FcmChannel : PushChannelBase` (Kind Fcm, Platforms {Android}, `ValidateToken` via `PushTokenRules`). Error mapping: read `error.status` and `details[].errorCode`; UNREGISTERED or HTTP 404 → InvalidRecipient; INVALID_ARGUMENT naming `message.token` → InvalidRecipient; other 4xx (except 401, 429) → PermanentFailure with the FCM code; 401 → one forced refresh and resend, then Retryable `"AUTH"`; 429 → Retryable, RetryAfter = max(header, 1 min); 5xx → Retryable, RetryAfter = header. ErrorMessage = `"FCM refused the message (<code>)."`-style fixed text with the code only. `GoogleServiceAccountTokenSource` posts form `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer&assertion=<jwt>` through `IPushTransport` client `push.oauth`; a non-200 throws `InvalidOperationException("FCM access token request failed (HTTP n).")` (the base class turns a throw into a retry).
- [ ] **Step 4: Run the harness** — new checks pass; only the 9 baseline failures.
- [ ] **Step 5: Commit**: `feat(notifications): FCM HTTP v1 push channel`.

---

### Task 3: APNs channel (HTTP/2, token auth)

**Files:**
- Create: `SPIC.Notifications/Channels/Apns/ApnsOptions.cs`, `ApnsChannel.cs`, `ApnsTokenSigner.cs`
- Modify: `PushRegistration.cs`
- Test: `SPIC.RegressionHarness/NotificationApnsChannelTests.cs`

**Interfaces:**
- Consumes: Task 1.
- Produces: `ApnsOptions` (section `Notifications:Apns`): `KeyId`, `TeamId`, `BundleId`, `MacCatalystBundleId` (optional; defaults to `BundleId`), `PrivateKey` (secret, the `.p8` file's PEM text), `bool UseSandbox = false`. Configured when all of KeyId, TeamId, BundleId, PrivateKey are set and the key imports as P-256. `sealed class ApnsTokenSigner` with `string GetToken(ApnsOptions o, DateTime nowUtc, bool forceNew)` (ES256 JWT, header `{"alg":"ES256","kid":KeyId}`, claims `{"iss":TeamId,"iat":unix}`, signature IEEE P1363 64 bytes; reused for 40 minutes; `forceNew` honoured only when the cached token is at least 20 minutes old, to respect Apple's limit; new token whenever KeyId/TeamId/key change).

- [ ] **Step 1: Write the failing tests:**
  - `Apns_NotConfigured_WhenKeyMissingOrBad` — missing TeamId → NotConfigured; PrivateKey "not a key" → `IsConfigured` false, no throw.
  - `Apns_BuildsRequest` — URI `https://api.push.apple.com/3/device/<token>` (sandbox host `api.sandbox.push.apple.com` when `UseSandbox`); `Http2` true; headers `authorization: bearer <jwt>`, `apns-push-type: alert`, `apns-topic` = BundleId (MacCatalyst device → MacCatalystBundleId), `apns-priority` 10 for High / 5 for Normal, `apns-expiration` = unix seconds of now + TTL, `apns-collapse-id` = `CollapseId`, `apns-id` = message id lowercase "D"; body `aps.alert.title/body`, `aps.sound` "default", top-level `route`, `notificationId`, `data`; body ≤ 4096 bytes for a 10,000-char body.
  - `Apns_200_IsSent` — ProviderMessageId = response `apns-id` header.
  - `Apns_410_And_BadDeviceToken_AreInvalidRecipient` — 410 `{"reason":"Unregistered"}` and 400 `{"reason":"BadDeviceToken"}` → InvalidRecipient with that reason as code.
  - `Apns_DeviceTokenNotForTopic_IsPermanentNotInvalid` — PermanentFailure; also `PayloadTooLarge` (413) and `Forbidden` (403) → PermanentFailure.
  - `Apns_ExpiredProviderToken_RefreshesOnce` — 403 ExpiredProviderToken then 200 → Sent with 2 requests; twice → Retryable `"AUTH"`.
  - `Apns_429_IsRetryable` — TooManyRequests → Retryable, RetryAfter 1 min.
  - `Apns_5xx_RetryAfter15Minutes` — 500 and 503 → Retryable, RetryAfter 15 min.
  - `ApnsSigner_TokenVerifiesAndIsReused` — signature verifies with the public key (`ECDsa.VerifyData`, SHA-256, P1363); same token at +39 min; new at +41 min; `forceNew` at +5 min returns the same token, at +21 min a new one.
- [ ] **Step 2: Run** — build fails.
- [ ] **Step 3: Implement** `ApnsChannel : PushChannelBase` (Kind Apns, Platforms {iOS, MacCatalyst}). Reason codes are read from the JSON body `reason`; other 400 reasons → PermanentFailure; unknown 403 → PermanentFailure.
- [ ] **Step 4: Run the harness** — new checks pass; only the 9 baseline failures.
- [ ] **Step 5: Commit**: `feat(notifications): APNs HTTP/2 push channel`.

---

### Task 4: Web push channel (VAPID + aes128gcm)

**Files:**
- Create: `SPIC.Notifications/Channels/WebPush/WebPushOptions.cs`, `WebPushChannel.cs`, `WebPushEncryptor.cs`, `VapidSigner.cs`
- Modify: `PushRegistration.cs`
- Test: `SPIC.RegressionHarness/NotificationWebPushChannelTests.cs`

**Interfaces:**
- Consumes: Task 1 (`PushTokenRules.ParseSubscription`, `HostAllowed`, `DefaultWebPushHosts`).
- Produces: `WebPushOptions` (section `Notifications:WebPush`): `Subject` (must start `mailto:` or `https:`), `PublicKey` (base64url, 65-byte uncompressed P-256 point), `PrivateKey` (secret, base64url 32-byte scalar), `List<string> AllowedEndpointHosts` (empty by default; `EffectiveAllowedEndpointHosts` = configured or `DefaultWebPushHosts`). Configured when the private key imports and its public point equals `PublicKey`. `static class WebPushEncryptor { byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret, ECDiffieHellman? senderKey = null, byte[]? salt = null); }` (RFC 8291 §3.3–3.4 and RFC 8188: header = salt(16) ‖ rs uint32 BE 4096 ‖ idlen 65 ‖ sender public point; content = plaintext ‖ 0x02; AES-128-GCM; a fresh P-256 key and 16-byte salt per message unless given). `sealed class VapidSigner { string GetAuthorization(Uri endpoint, WebPushOptions o, DateTime nowUtc); }` → `"vapid t=<jwt>, k=<PublicKey>"`, JWT ES256 `{"typ":"JWT","alg":"ES256"}`, claims `aud` = `scheme://host` (port only if not default), `exp` = now + 12 h, `sub` = Subject; cached per audience, reused while more than 1 h of validity remains.

- [ ] **Step 1: Write the failing tests:**
  - `WebPushEncryptor_MatchesRfc8291AppendixA` — inputs from RFC 8291 Appendix A (plaintext `V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24`, as_private `yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw` with as_public `BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8`, ua_public `BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4`, salt `DGv6ra1nlYgDCS1FRnbzlw`, auth `BTBZMqHH6r4Tts7J_aSIgg`): output's first 86 bytes equal header `DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8`; remaining bytes equal `8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ`; total length 145.
  - `WebPushEncryptor_RoundTrips` — decrypt with the ua private key (test-side HKDF/AesGcm) gives the plaintext; two encryptions of the same text differ.
  - `Vapid_HeaderShapeAndClaims` — `aud` `https://fcm.googleapis.com` for endpoint `https://fcm.googleapis.com/fcm/send/abc`; `exp` - now between 11.9 and 12.1 h; `sub` = Subject; signature verifies with `PublicKey`; `k=` equals PublicKey.
  - `WebPush_NotConfigured_WhenKeysMismatch` — public key of another pair → NotConfigured; blank Subject → NotConfigured.
  - `WebPush_BuildsRequest` — POST to the subscription endpoint; headers `TTL`, `Urgency` (`high` / `normal`), `Topic` = `CollapseId`, `Content-Encoding: aes128gcm`, `Authorization` starting `vapid t=`; content type `application/octet-stream`; decrypted body is JSON with `title`, `body`, `route`, `data`, `id`, `tag`; plaintext ≤ 3993 bytes for a 10,000-char body.
  - `WebPush_201_IsSent` — Sent; ProviderMessageId null (the Location header is not stored).
  - `WebPush_404_410_AreInvalidRecipient`.
  - `WebPush_403_IsPermanentNotInvalid` — 401 and 403 → PermanentFailure `"VAPID"`; 400, 413 → PermanentFailure.
  - `WebPush_429_And_5xx_HonourRetryAfter` — 429 `Retry-After: 120` → Retryable 2 min; 503 → Retryable.
  - `WebPush_ForeignEndpointAtSend_IsInvalidRecipient` — a stored subscription whose host is not allowed (registered before a config change) → InvalidRecipient `"BadToken"`, no request sent.
  - `WebPush_ErrorNeverHoldsEndpoint` — endpoint URL never appears in ErrorMessage (`SecretsOf` returns token and endpoint).
- [ ] **Step 2: Run** — build fails.
- [ ] **Step 3: Implement** `WebPushChannel : PushChannelBase` (Kind WebPush, Platforms {Web}).
- [ ] **Step 4: Run the harness** — new checks pass; only the 9 baseline failures.
- [ ] **Step 5: Commit**: `feat(notifications): web push channel with VAPID and aes128gcm`.

---

### Task 5: Windows channel (WNS)

**Files:**
- Create: `SPIC.Notifications/Channels/Windows/WindowsPushOptions.cs`, `WnsChannel.cs`, `IWnsAccessTokenSource.cs`, `EntraWnsTokenSource.cs`
- Modify: `PushRegistration.cs`
- Test: `SPIC.RegressionHarness/NotificationWnsChannelTests.cs`

**Interfaces:**
- Consumes: Task 1.
- Produces: `WindowsPushOptions` (section `Notifications:Windows`): `TenantId`, `ClientId`, `ClientSecret` (secret), `List<string> AllowedHostSuffixes` (empty default; effective = `DefaultWnsHostSuffixes`). `interface IWnsAccessTokenSource { Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct); }`; `EntraWnsTokenSource` posts `grant_type=client_credentials&client_id&client_secret&scope=https://wns.windows.com/.default` to `https://login.microsoftonline.com/{TenantId}/oauth2/v2.0/token` (TenantId must be a GUID or a DNS-safe name, else not configured), caches until `expires_in - 300`.

- [ ] **Step 1: Write the failing tests:**
  - `Wns_NotConfigured_WithoutSecretOrTenant`.
  - `Wns_BuildsToast` — POST to the channel URI; headers `Authorization: Bearer <token>`, `X-WNS-Type: wns/toast`, `X-WNS-TTL` = TTL seconds, `X-WNS-Tag` = `ShortTag`; content type `text/xml`; body parses as XML `toast` with `launch` containing `route=<url-encoded route>` and `id=<message id>`, `visual/binding[@template='ToastGeneric']/text` = title, body; `<`, `&` and quotes in title/body are escaped (XML parses); body ≤ 5000 bytes for a 10,000-char body.
  - `Wns_200_IsSent` — ProviderMessageId = `X-WNS-Msg-ID`; `X-WNS-Status: dropped` or `channelthrottled` → Retryable `"dropped"` / `"channelthrottled"`.
  - `Wns_404_410_AreInvalidRecipient`.
  - `Wns_403_IsPermanentNotInvalid` — 403 → PermanentFailure; 400, 405, 413 → PermanentFailure.
  - `Wns_401_RefreshesOnce` — 401 then 200 → Sent; twice → Retryable `"AUTH"`.
  - `Wns_406_IsRetryableWithFiveMinutes` — RetryAfter 5 min (or the header when present).
  - `Wns_5xx_IsRetryable`.
  - `Wns_ForeignChannelUri_IsInvalidRecipient` — no request sent.
- [ ] **Step 2: Run** — build fails.
- [ ] **Step 3: Implement** `WnsChannel : PushChannelBase` (Kind Windows, Platforms {Windows}).
- [ ] **Step 4: Run the harness** — new checks pass; only the 9 baseline failures.
- [ ] **Step 5: Commit**: `feat(notifications): Windows WNS push channel`.

---

### Task 6: API: token validation, VAPID public key, configuration, wiring

**Files:**
- Modify: `SpicAPI/Controllers/NotificationsController.cs`, `SpicAPI/appsettings.json`
- Test: `SPIC.RegressionHarness/NotificationPushWiringTests.cs` (and extend `NotificationDeviceTests.cs` if its fixture is the natural home for the register tests)

**Interfaces:**
- Consumes: `PushTokenRules.Validate`, `WebPushOptions`, `WindowsPushOptions`, `NotificationOptions.IsChannelEnabled`, `WebPushChannel.IsConfigured`.
- Produces: `GET api/notifications/webpush/public-key` (`[AllowAnonymous]`): `200 { "publicKey": "<base64url>" }` when the WebPush channel is enabled and configured, else `404`. `RegisterDevice` returns `400 "Token is not a valid push token for this platform."` when `PushTokenRules.Validate` fails (never echoing the token).

- [ ] **Step 1: Write the failing tests:**
  - `Register_RejectsForeignWebPushEndpoint` — Web token with endpoint `https://evil.example/x` → 400; nothing stored. A valid subscription → 200.
  - `Register_RejectsMalformedTokensPerPlatform` — iOS non-hex, Windows non-WNS URI → 400.
  - `PublicKey_404_WhenOffOrUnconfigured`, `PublicKey_ReturnsKey_WhenEnabledAndConfigured`.
  - `Wiring_DiResolvesSevenChannels` — `AddSpicNotifications` on in-memory config resolves seven `INotificationChannel`s with distinct kinds; the four push channels have `ResendAfterCrash` true and `IsConfigured` false with empty config; `IPushTransport` and `IPushDeviceStore` resolve.
  - `Wiring_NoPushSecretsInAppsettings` — in every `SpicAPI/appsettings*.json`, `Notifications:Fcm:ServiceAccountJson`, `Apns:PrivateKey`, `WebPush:PrivateKey`, `Windows:ClientSecret` are absent; push `ChannelEnabled` still false.
  - `Wiring_PushHttpClientsDoNotFollowRedirects` — each named client's primary handler (via `IHttpMessageHandlerFactory`/options inspection) has `AllowAutoRedirect == false`.
- [ ] **Step 2: Run** — expected failures.
- [ ] **Step 3: Implement.** appsettings `Notifications` gains non-secret keys only: `"Push": { "DefaultTimeToLiveHours": 72 }`, `"Fcm": { "ProjectId": "" }`, `"Apns": { "KeyId": "", "TeamId": "", "BundleId": "", "UseSandbox": false }`, `"WebPush": { "Subject": "", "PublicKey": "" }`, `"Windows": { "TenantId": "", "ClientId": "" }`, with a comment naming the secret environment variables.
- [ ] **Step 4: Run the harness** — new checks pass; only the 9 baseline failures.
- [ ] **Step 5: Commit**: `feat(notifications): push token validation, VAPID key endpoint and config`.

---

### Task 7: Guide, full verification

**Files:**
- Modify: `docs/notification-service.md`

- [ ] **Step 1: Update the guide**: replace "push channels come in a later plan"; add a Push section: fan-out and device checks; per-channel table (config keys, secret env var / Key Vault secret name, outcome mapping, dead-token rule, retry guidance, collapse id); exactly what the owner must supply per channel and where each item goes; what each client app must do (Android: Firebase SDK + `google-services.json`, register FCM token as platform Android, `route` data key into the existing `PendingDeepLink`; iOS/Mac Catalyst: push entitlement, register hex APNs token, read `route`; Web: service worker showing `title`/`body`, `notificationclick` opening `route`, subscribe with the key from `GET api/notifications/webpush/public-key`, register `subscription.toJSON()` as platform Web; Windows: Windows App SDK `PushNotificationManager` with the Entra object id, register the channel URI on each launch (it expires after 30 days), handle `launch` args `route=`); the `ChannelEnabled` switch-on step.
- [ ] **Step 2: Full harness with PostgreSQL**: start the local server with `pg_ctl` (as the current user) if it is stopped, run with `SPIC_TEST_PG` set; expected: only the 9 baseline failures, no `SKIP` lines. Confirm `NotificationMessages`, `NotificationDevices`, `NotificationAttachments`, `NotificationApiClients` are empty in `spicone_dev`; stop the server again if it was started here.
- [ ] **Step 3: Commit**: `docs(notifications): push channels guide`.
