using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Apns;
using SPIC.Notifications.Channels.Push;

namespace SPIC.RegressionHarness;

/// <summary>APNs channel: request shape, error mapping, provider token refresh, the ES256 signer. No network.</summary>
internal static class NotificationApnsChannelTests
{
	private static readonly string Token = new string('a', 60) + "BEEF";

	public static void Run()
	{
		Console.WriteLine("Notification APNs channel");

		Apns_NotConfigured_WhenKeyMissingOrBad();
		Apns_BuildsRequest();
		Apns_MacCatalystUsesItsOwnTopic();
		Apns_200_IsSent();
		Apns_410_And_BadDeviceToken_AreInvalidRecipient();
		Apns_DeviceTokenNotForTopic_IsPermanentNotInvalid();
		Apns_ExpiredProviderToken_RefreshesOnce();
		Apns_429_IsRetryable();
		Apns_5xx_RetryAfter15Minutes();
		Apns_ErrorTextNeverHoldsTokenOrRawBody();
		ApnsSigner_TokenVerifiesAndIsReused();
		ApnsSigner_NewTokenWhenIdentityChanges();
		ApnsSigner_ConcurrentSendersShareOneNewToken();
	}

	// ---- fakes -------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Store(NotificationDevicePlatform platform) : IPushDeviceStore
	{
		public Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct) =>
			Task.FromResult<PushDevice?>(new PushDevice(deviceId, "A", platform, Token, true));
	}

	private sealed class Transport : IPushTransport
	{
		public readonly List<PushHttpRequest> Requests = new();
		public readonly Queue<PushHttpResponse> Responses = new();
		public Task<PushHttpResponse> SendAsync(PushHttpRequest request, CancellationToken ct)
		{
			Requests.Add(request);
			return Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : Resp(200, ""));
		}
	}

	private static PushHttpResponse Resp(int status, string body, string? retryAfter = null, string? apnsId = null)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (retryAfter != null) h["Retry-After"] = retryAfter;
		if (apnsId != null) h["apns-id"] = apnsId;
		return new PushHttpResponse(status, h, body);
	}

	private static string MakeKeyPem(ECCurve? curve = null)
	{
		using var key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
		return key.ExportPkcs8PrivateKeyPem();
	}

	private static readonly string Pem = MakeKeyPem();

	private static ApnsOptions Opts(string? pem = null, string? team = "TEAM123456", bool sandbox = false, string? macBundle = null) =>
		new() { KeyId = "KEY1234567", TeamId = team, BundleId = "in.spic.one", MacCatalystBundleId = macBundle, PrivateKey = pem ?? Pem, UseSandbox = sandbox };

	private sealed record Rig(ApnsChannel Channel, Transport Http);

	private static Rig Make(ApnsOptions? options = null, NotificationDevicePlatform platform = NotificationDevicePlatform.iOS, int hours = 72)
	{
		var http = new Transport();
		var channel = new ApnsChannel(new Store(platform), new Monitor<ApnsOptions>(options ?? Opts()),
			new Monitor<PushOptions>(new PushOptions { DefaultTimeToLiveHours = hours }), http, new ApnsTokenSigner());
		return new Rig(channel, http);
	}

	private static NotificationDelivery Delivery(string title = "T", string body = "B", NotificationPriority priority = NotificationPriority.Normal,
		DateTime? expires = null, NotificationPayload? payload = null)
	{
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Apns, Recipient = "device:7", DeviceId = 7, TargetUserId = "A",
			Title = title, Body = body, SourceModule = "Test", Priority = priority, ExpiresAt = expires,
		};
		return new NotificationDelivery(m, m.Recipient, payload ?? new NotificationPayload(), new List<NotificationAttachment>(), null);
	}

	private static ChannelSendResult Send(Rig r, NotificationDelivery d) => r.Channel.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static string Reason(string reason) => JsonSerializer.Serialize(new { reason, detail = Token + " SECRETBODY" });

	// ---- tests -------------------------------------------------------------------------------------

	private static void Apns_NotConfigured_WhenKeyMissingOrBad()
	{
		var empty = Make(new ApnsOptions());
		Check.That("empty options: not configured", !empty.Channel.IsConfigured);
		var r = Send(empty, Delivery());
		Check.Equal("empty options: NotConfigured", ChannelOutcome.NotConfigured, r.Outcome);
		Check.Equal("empty options: nothing sent", 0, empty.Http.Requests.Count);

		var noTeam = Make(Opts(team: null));
		Check.That("missing TeamId: not configured", !noTeam.Channel.IsConfigured);
		Check.Equal("missing TeamId: NotConfigured", ChannelOutcome.NotConfigured, Send(noTeam, Delivery()).Outcome);

		var garbage = Make(Opts(pem: "not a key"));
		Check.That("garbage PEM: not configured, no throw", !garbage.Channel.IsConfigured);
		Check.Equal("garbage PEM: NotConfigured", ChannelOutcome.NotConfigured, Send(garbage, Delivery()).Outcome);

		var badBlock = Make(Opts(pem: "-----BEGIN PRIVATE KEY-----\nnot a key\n-----END PRIVATE KEY-----\n"));
		Check.That("garbage PEM block: not configured, no throw", !badBlock.Channel.IsConfigured);

		var p384 = Make(Opts(pem: MakeKeyPem(ECCurve.NamedCurves.nistP384)));
		Check.That("P-384 key: not configured", !p384.Channel.IsConfigured);

		var rsa = Make(Opts(pem: RSA.Create(2048).ExportPkcs8PrivateKeyPem()));
		Check.That("RSA key: not configured", !rsa.Channel.IsConfigured);

		var ok = Make();
		Check.That("valid options: configured", ok.Channel.IsConfigured);
		var literalNewlines = Make(Opts(pem: Pem.Replace("\r\n", "\n").TrimEnd().Replace("\n", "\\n")));
		Check.That("PEM with literal backslash-n (env var style): configured", literalNewlines.Channel.IsConfigured);
	}

	private static void Apns_BuildsRequest()
	{
		var rig = Make(hours: 72);
		var payload = new NotificationPayload { Route = "/orders/1", Data = new Dictionary<string, string> { ["k"] = "v" } };
		var d = Delivery("Title", "Body", NotificationPriority.High, payload: payload);
		rig.Http.Responses.Enqueue(Resp(200, "", apnsId: "ABC"));
		var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		Send(rig, d);
		var req = rig.Http.Requests.Single();
		Check.Equal("URI", "https://api.push.apple.com/3/device/" + Token, req.Uri.ToString());
		Check.Equal("client push.apns", PushHttpClients.Apns, req.Client);
		Check.That("POST", req.Method == HttpMethod.Post);
		Check.That("Http2", req.Http2);
		Check.That("authorization is bearer jwt", req.Headers["authorization"].StartsWith("bearer ", StringComparison.Ordinal) && req.Headers["authorization"].Split('.').Length == 3);
		Check.Equal("push type", "alert", req.Headers["apns-push-type"]);
		Check.Equal("topic", "in.spic.one", req.Headers["apns-topic"]);
		Check.Equal("priority High -> 10", "10", req.Headers["apns-priority"]);
		var exp = long.Parse(req.Headers["apns-expiration"]);
		Check.That("expiration is now + 72h", exp >= before + 72 * 3600 - 5 && exp <= before + 72 * 3600 + 30);
		Check.Equal("collapse id", PushContent.CollapseId(d.Message.Id), req.Headers["apns-collapse-id"]);
		Check.Equal("apns-id is the message id (D)", d.Message.Id.ToString("D"), req.Headers["apns-id"]);
		Check.Equal("content type", "application/json", req.ContentType);

		using var doc = JsonDocument.Parse(req.Body!);
		var root = doc.RootElement;
		var aps = root.GetProperty("aps");
		Check.Equal("title", "Title", aps.GetProperty("alert").GetProperty("title").GetString());
		Check.Equal("body", "Body", aps.GetProperty("alert").GetProperty("body").GetString());
		Check.Equal("sound", "default", aps.GetProperty("sound").GetString());
		Check.Equal("route", "/orders/1", root.GetProperty("route").GetString());
		Check.Equal("notificationId", d.Message.Id.ToString("D"), root.GetProperty("notificationId").GetString());
		Check.Equal("data.k", "v", root.GetProperty("data").GetProperty("k").GetString());

		var normal = Make();
		Send(normal, Delivery(priority: NotificationPriority.Normal));
		Check.Equal("priority Normal -> 5", "5", normal.Http.Requests.Single().Headers["apns-priority"]);

		var sandbox = Make(Opts(sandbox: true));
		Send(sandbox, Delivery());
		Check.Equal("sandbox host", "https://api.sandbox.push.apple.com/3/device/" + Token, sandbox.Http.Requests.Single().Uri.ToString());

		var soon = Make();
		Send(soon, Delivery(expires: DateTime.UtcNow.AddMinutes(10)));
		var e2 = long.Parse(soon.Http.Requests.Single().Headers["apns-expiration"]);
		Check.That("message expiry wins over the default", e2 >= before + 590 && e2 <= before + 640);

		var big = Make();
		Send(big, Delivery("Title", new string('x', 10_000), payload: payload));
		var bigBody = big.Http.Requests.Single().Body!;
		Check.That("10,000-char body fits 4096 bytes", bigBody.Length <= 4096);
		using var bigDoc = JsonDocument.Parse(bigBody);
		Check.That("trimmed body still has text", bigDoc.RootElement.GetProperty("aps").GetProperty("alert").GetProperty("body").GetString()!.StartsWith("xxx", StringComparison.Ordinal));

		var emoji = Make();
		Send(emoji, Delivery(new string('\u0BA4', 50), string.Concat(Enumerable.Repeat("\U0001F600", 3000))));
		Check.That("emoji body fits 4096 bytes", emoji.Http.Requests.Single().Body!.Length <= 4096);
	}

	private static void Apns_MacCatalystUsesItsOwnTopic()
	{
		var mac = Make(Opts(macBundle: "in.spic.one.mac"), NotificationDevicePlatform.MacCatalyst);
		Send(mac, Delivery());
		Check.Equal("MacCatalyst topic", "in.spic.one.mac", mac.Http.Requests.Single().Headers["apns-topic"]);

		var fallback = Make(Opts(), NotificationDevicePlatform.MacCatalyst);
		Send(fallback, Delivery());
		Check.Equal("MacCatalyst falls back to BundleId", "in.spic.one", fallback.Http.Requests.Single().Headers["apns-topic"]);

		var ios = Make(Opts(macBundle: "in.spic.one.mac"));
		Send(ios, Delivery());
		Check.Equal("iOS keeps BundleId", "in.spic.one", ios.Http.Requests.Single().Headers["apns-topic"]);
	}

	private static void Apns_200_IsSent()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(200, "", apnsId: "11111111-2222-3333-4444-555555555555"));
		var r = Send(rig, Delivery());
		Check.Equal("200: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("ProviderMessageId is the apns-id header", "11111111-2222-3333-4444-555555555555", r.ProviderMessageId);
	}

	private static void Apns_410_And_BadDeviceToken_AreInvalidRecipient()
	{
		var gone = Make();
		gone.Http.Responses.Enqueue(Resp(410, Reason("Unregistered")));
		var r = Send(gone, Delivery());
		Check.Equal("410: InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("410: reason as code", "Unregistered", r.ErrorCode);

		var expired = Make();
		expired.Http.Responses.Enqueue(Resp(410, Reason("ExpiredToken")));
		Check.Equal("410 ExpiredToken: InvalidRecipient", ChannelOutcome.InvalidRecipient, Send(expired, Delivery()).Outcome);

		var noBody = Make();
		noBody.Http.Responses.Enqueue(Resp(410, ""));
		Check.Equal("410 without a body: InvalidRecipient", ChannelOutcome.InvalidRecipient, Send(noBody, Delivery()).Outcome);

		var bad = Make();
		bad.Http.Responses.Enqueue(Resp(400, Reason("BadDeviceToken")));
		var b = Send(bad, Delivery());
		Check.Equal("400 BadDeviceToken: InvalidRecipient", ChannelOutcome.InvalidRecipient, b.Outcome);
		Check.Equal("400 BadDeviceToken: reason as code", "BadDeviceToken", b.ErrorCode);

		var other400 = Make();
		other400.Http.Responses.Enqueue(Resp(400, Reason("BadTopic")));
		var o = Send(other400, Delivery());
		Check.Equal("400 BadTopic: PermanentFailure", ChannelOutcome.PermanentFailure, o.Outcome);
		Check.Equal("400 BadTopic: code", "BadTopic", o.ErrorCode);
	}

	private static void Apns_DeviceTokenNotForTopic_IsPermanentNotInvalid()
	{
		foreach (var (status, reason) in new[] { (400, "DeviceTokenNotForTopic"), (413, "PayloadTooLarge"), (403, "Forbidden"), (403, "SomethingNew"), (404, "") })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, reason.Length == 0 ? "" : Reason(reason)));
			var r = Send(rig, Delivery());
			Check.Equal($"{status} {reason}: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
			Check.Equal($"{status} {reason}: one request, no retry loop", 1, rig.Http.Requests.Count);
			if (reason.Length > 0) Check.Equal($"{status} {reason}: reason as code", reason, r.ErrorCode);
		}
	}

	private static void Apns_ExpiredProviderToken_RefreshesOnce()
	{
		var once = Make();
		once.Http.Responses.Enqueue(Resp(403, Reason("ExpiredProviderToken")));
		once.Http.Responses.Enqueue(Resp(200, "", apnsId: "ok"));
		var r = Send(once, Delivery());
		Check.Equal("403 then 200: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("403 then 200: two requests", 2, once.Http.Requests.Count);

		var twice = Make();
		twice.Http.Responses.Enqueue(Resp(403, Reason("ExpiredProviderToken")));
		twice.Http.Responses.Enqueue(Resp(403, Reason("ExpiredProviderToken")));
		var t = Send(twice, Delivery());
		Check.Equal("403 twice: RetryableFailure", ChannelOutcome.RetryableFailure, t.Outcome);
		Check.Equal("403 twice: code AUTH", "AUTH", t.ErrorCode);
		Check.Equal("403 twice: exactly two requests", 2, twice.Http.Requests.Count);

		var invalid = Make();
		invalid.Http.Responses.Enqueue(Resp(403, Reason("InvalidProviderToken")));
		invalid.Http.Responses.Enqueue(Resp(403, Reason("InvalidProviderToken")));
		var i = Send(invalid, Delivery());
		Check.That("InvalidProviderToken twice: a configuration mistake, never InvalidRecipient", i.Outcome == ChannelOutcome.RetryableFailure && i.Outcome != ChannelOutcome.InvalidRecipient);
	}

	private static void Apns_429_IsRetryable()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(429, Reason("TooManyRequests")));
		var r = Send(rig, Delivery());
		Check.Equal("429: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("429: RetryAfter 1 minute", TimeSpan.FromMinutes(1), r.RetryAfter);
		Check.Equal("429: code", "TooManyRequests", r.ErrorCode);
	}

	private static void Apns_5xx_RetryAfter15Minutes()
	{
		foreach (var status in new[] { 500, 503 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, Reason(status == 500 ? "InternalServerError" : "ServiceUnavailable")));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
			Check.Equal($"{status}: RetryAfter 15 minutes", TimeSpan.FromMinutes(15), r.RetryAfter);
		}
	}

	private static void Apns_ErrorTextNeverHoldsTokenOrRawBody()
	{
		foreach (var (status, reason) in new[] { (410, "Unregistered"), (400, "BadDeviceToken"), (403, "Forbidden"), (500, "InternalServerError") })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, Reason(reason)));
			var r = Send(rig, Delivery());
			var text = r.ErrorCode + "|" + r.ErrorMessage + "|" + r.ProviderMessageId;
			Check.That($"{status}: stored text has no token", !text.Contains(Token, StringComparison.OrdinalIgnoreCase));
			Check.That($"{status}: stored text has no raw body", !text.Contains("SECRETBODY", StringComparison.Ordinal));
		}

		var weird = Make();
		weird.Http.Responses.Enqueue(Resp(403, JsonSerializer.Serialize(new { reason = "Bad reason with " + Token + " and spaces" })));
		var w = Send(weird, Delivery());
		Check.That("an unsafe reason is not stored", !((w.ErrorCode ?? "") + (w.ErrorMessage ?? "")).Contains(Token, StringComparison.OrdinalIgnoreCase) && w.ErrorCode == "HTTP403");

		var notJson = Make();
		notJson.Http.Responses.Enqueue(Resp(502, "<html>" + Token + "</html>"));
		var n = Send(notJson, Delivery());
		Check.Equal("non-JSON 502: Retryable", ChannelOutcome.RetryableFailure, n.Outcome);
		Check.That("non-JSON 502: no body stored", !((n.ErrorCode ?? "") + (n.ErrorMessage ?? "")).Contains("html", StringComparison.OrdinalIgnoreCase));
	}

	private static ECDsa Public(string pem)
	{
		using var priv = ECDsa.Create();
		priv.ImportFromPem(pem);
		var pub = ECDsa.Create();
		pub.ImportSubjectPublicKeyInfo(priv.ExportSubjectPublicKeyInfo(), out _);
		return pub;
	}

	private static void ApnsSigner_TokenVerifiesAndIsReused()
	{
		var signer = new ApnsTokenSigner();
		var o = Opts();
		var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var token = signer.GetToken(o, t0, false);

		var parts = token.Split('.');
		Check.Equal("three JWT parts", 3, parts.Length);
		var header = JsonDocument.Parse(PushContent.FromBase64Url(parts[0])).RootElement;
		Check.Equal("alg ES256", "ES256", header.GetProperty("alg").GetString());
		Check.Equal("kid", "KEY1234567", header.GetProperty("kid").GetString());
		var claims = JsonDocument.Parse(PushContent.FromBase64Url(parts[1])).RootElement;
		Check.Equal("iss is the team id", "TEAM123456", claims.GetProperty("iss").GetString());
		Check.Equal("iat is issue time", new DateTimeOffset(t0).ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
		var sig = PushContent.FromBase64Url(parts[2]);
		Check.Equal("signature is 64 bytes (P1363)", 64, sig.Length);
		using var pub = Public(Pem);
		Check.That("signature verifies", pub.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

		Check.Equal("same token at +39 min", token, signer.GetToken(o, t0.AddMinutes(39), false));
		var next = signer.GetToken(o, t0.AddMinutes(41), false);
		Check.That("new token at +41 min", next != token);
		Check.Equal("the new token is reused", next, signer.GetToken(o, t0.AddMinutes(42), false));

		var forced = new ApnsTokenSigner();
		var f0 = forced.GetToken(o, t0, false);
		Check.Equal("forceNew at +5 min returns the same token", f0, forced.GetToken(o, t0.AddMinutes(5), true));
		var f21 = forced.GetToken(o, t0.AddMinutes(21), true);
		Check.That("forceNew at +21 min returns a new token", f21 != f0);
		Check.Equal("forceNew again right after is refused (clock restarts)", f21, forced.GetToken(o, t0.AddMinutes(22), true));
	}

	private static void ApnsSigner_NewTokenWhenIdentityChanges()
	{
		var signer = new ApnsTokenSigner();
		var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var a = signer.GetToken(Opts(), t0, false);
		var otherTeam = signer.GetToken(Opts(team: "OTHERTEAM1"), t0.AddMinutes(1), false);
		Check.That("a new TeamId gets a new token", otherTeam != a);
		var otherKey = signer.GetToken(Opts(pem: MakeKeyPem()), t0.AddMinutes(2), false);
		Check.That("a new key gets a new token", otherKey != otherTeam);
		var otherKid = new ApnsOptions { KeyId = "KEYOTHER99", TeamId = "OTHERTEAM1", BundleId = "in.spic.one", PrivateKey = Pem };
		Check.That("a new KeyId gets a new token", signer.GetToken(otherKid, t0.AddMinutes(3), false) != otherKey);
		Check.Throws<InvalidOperationException>("an unusable key throws from the signer", () => signer.GetToken(Opts(pem: "junk"), t0, false));
	}

	private static void ApnsSigner_ConcurrentSendersShareOneNewToken()
	{
		// ES256 signatures are randomised, so two mints never give the same token: one distinct value means one mint.
		var o = Opts();
		var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var signer = new ApnsTokenSigner();
		var first = Enumerable.Range(0, 32).AsParallel().WithDegreeOfParallelism(8).Select(_ => signer.GetToken(o, t0, false)).Distinct().ToList();
		Check.Equal("an empty cache: concurrent senders get one token", 1, first.Count);

		var refresh = Enumerable.Range(0, 32).AsParallel().WithDegreeOfParallelism(8).Select(_ => signer.GetToken(o, t0.AddMinutes(41), false)).Distinct().ToList();
		Check.Equal("at the refresh moment: one new token", 1, refresh.Count);
		Check.That("and it is new", refresh[0] != first[0]);

		var forced = Enumerable.Range(0, 32).AsParallel().WithDegreeOfParallelism(8).Select(_ => signer.GetToken(o, t0.AddMinutes(63), true)).Distinct().ToList();
		Check.Equal("concurrent forced refreshes: one new token", 1, forced.Count);
	}
}
