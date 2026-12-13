using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Fcm;
using SPIC.Notifications.Channels.Push;

namespace SPIC.RegressionHarness;

/// <summary>FCM HTTP v1 channel: message shape, error mapping, token refresh, the Google JWT. No network.</summary>
internal static class NotificationFcmChannelTests
{
	private const string Token = "fcm:SECRETtoken_123-abc";
	private const string Url = "https://fcm.googleapis.com/v1/projects/p1/messages:send";

	public static void Run()
	{
		Console.WriteLine("Notification FCM channel");

		Fcm_NotConfigured_WithoutCredential();
		Fcm_ProjectIdFromJson();
		Fcm_BuildsMessage();
		Fcm_200_IsSent();
		Fcm_404Unregistered_IsInvalidRecipient();
		Fcm_Bare404_IsPermanentNotInvalid();
		Fcm_400TokenField_IsInvalidRecipient();
		Fcm_SenderIdMismatch_IsPermanentNotInvalid();
		Fcm_401_RefreshesTokenOnceThenRetryable();
		Fcm_429_RetryAfterAtLeastOneMinute();
		Fcm_503_HonoursRetryAfter();
		Fcm_ErrorTextNeverHoldsTokenOrRawBody();
		GoogleJwt_SignsVerifiably();
		GoogleTokenSource_PostsFormAndCaches();
		GoogleTokenSource_Non200_ThrowsWithoutBody();
		Fcm_TokenSourceFailure_IsRetryableAuthToken();
		Fcm_200NonObjectBody_IsSentWithoutId();
		Fcm_NonObjectErrorBody_IsMappedByStatus();
		GoogleTokenSource_CredentialChange_FetchesNewToken();
		GoogleTokenSource_ExpiresInAsString();
	}

	// ---- fakes -------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Store : IPushDeviceStore
	{
		public Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct) =>
			Task.FromResult<PushDevice?>(new PushDevice(deviceId, "A", NotificationDevicePlatform.Android, Token, true));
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

	private sealed class Tokens : IFcmAccessTokenSource
	{
		public readonly List<bool> Calls = new();
		public Exception? Fail;
		public Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct)
		{
			Calls.Add(forceRefresh);
			if (Fail != null) return Task.FromException<string>(Fail);
			return Task.FromResult(forceRefresh ? "refreshed" : "fake-access-token");
		}
	}

	private static PushHttpResponse Resp(int status, string body, string? retryAfter = null)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (retryAfter != null) h["Retry-After"] = retryAfter;
		return new PushHttpResponse(status, h, body);
	}

	private static string MakeKeyPem()
	{
		using var rsa = RSA.Create(2048);
		return rsa.ExportPkcs8PrivateKeyPem();
	}

	private static readonly string Pem = MakeKeyPem();

	private static string CredentialJson(string? projectId = "p1") =>
		JsonSerializer.Serialize(new Dictionary<string, string?>
		{
			["type"] = "service_account", ["project_id"] = projectId, ["client_email"] = "svc@p1.iam.gserviceaccount.com", ["private_key"] = Pem,
			["token_uri"] = "https://evil.example/token",
		});

	private static FcmOptions Opts(string? projectId = "p1", string? json = null) =>
		new() { ProjectId = projectId, ServiceAccountJson = json ?? CredentialJson() };

	private sealed record Rig(FcmChannel Channel, Transport Http, Tokens Tokens);

	private static Rig Make(FcmOptions? options = null, int hours = 72)
	{
		var http = new Transport();
		var tokens = new Tokens();
		var channel = new FcmChannel(new Store(), new Monitor<FcmOptions>(options ?? Opts()), new Monitor<PushOptions>(new PushOptions { DefaultTimeToLiveHours = hours }), http, tokens);
		return new Rig(channel, http, tokens);
	}

	private static NotificationDelivery Delivery(string title = "T", string body = "B", NotificationPriority priority = NotificationPriority.Normal,
		DateTime? expires = null, NotificationPayload? payload = null)
	{
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Fcm, Recipient = "device:7", DeviceId = 7, TargetUserId = "A",
			Title = title, Body = body, SourceModule = "Test", Priority = priority, ExpiresAt = expires,
		};
		return new NotificationDelivery(m, m.Recipient, payload ?? new NotificationPayload(), new List<NotificationAttachment>(), null);
	}

	private static ChannelSendResult Send(Rig r, NotificationDelivery d) => r.Channel.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static string ErrorBody(string status, string? fcmCode = null, string? field = null)
	{
		var details = new List<object>();
		if (field != null)
			details.Add(new Dictionary<string, object> { ["@type"] = "type.googleapis.com/google.rpc.BadRequest", ["fieldViolations"] = new[] { new { field, description = "bad" } } });
		if (fcmCode != null)
			details.Add(new Dictionary<string, object> { ["@type"] = "type.googleapis.com/google.firebase.fcm.v1.FcmError", ["errorCode"] = fcmCode });
		return JsonSerializer.Serialize(new { error = new { code = 0, message = "Requested entity was not found. " + Token + " SECRETBODY", status, details } });
	}

	// ---- tests -------------------------------------------------------------------------------------

	private static void Fcm_NotConfigured_WithoutCredential()
	{
		var empty = Make(new FcmOptions());
		Check.That("empty options: not configured", !empty.Channel.IsConfigured);
		var r = Send(empty, Delivery());
		Check.Equal("empty options: NotConfigured", ChannelOutcome.NotConfigured, r.Outcome);
		Check.Equal("empty options: nothing sent", 0, empty.Http.Requests.Count);

		var bad = Make(new FcmOptions { ProjectId = "p1", ServiceAccountJson = "{ not json" });
		Check.That("invalid JSON: not configured, no throw", !bad.Channel.IsConfigured);
		Check.Equal("invalid JSON: NotConfigured", ChannelOutcome.NotConfigured, Send(bad, Delivery()).Outcome);

		var noKey = Make(new FcmOptions { ProjectId = "p1", ServiceAccountJson = "{\"client_email\":\"a@b\"}" });
		Check.That("missing private_key: not configured", !noKey.Channel.IsConfigured);

		var missingFile = Make(new FcmOptions { ProjectId = "p1", ServiceAccountFile = Path.Combine(Path.GetTempPath(), "no-such-sa-" + Guid.NewGuid() + ".json") });
		Check.That("missing file: not configured, no throw", !missingFile.Channel.IsConfigured);

		var garbage = Make(new FcmOptions { ProjectId = "p1", ServiceAccountJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["client_email"] = "a@b", ["private_key"] = "-----BEGIN PRIVATE KEY-----\nnot a key\n-----END PRIVATE KEY-----\n" }) });
		Check.That("garbage PEM: not configured", !garbage.Channel.IsConfigured);
		Check.Equal("garbage PEM: NotConfigured", ChannelOutcome.NotConfigured, Send(garbage, Delivery()).Outcome);

		var ok = Make();
		Check.That("valid credential: configured", ok.Channel.IsConfigured);
		Check.That("TryReadCredential gives the three fields", Opts().TryReadCredential(out var c) && c.ProjectId == "p1" && c.ClientEmail == "svc@p1.iam.gserviceaccount.com" && c.PrivateKeyPem.Contains("PRIVATE KEY"));
	}

	private static void Fcm_ProjectIdFromJson()
	{
		var rig = Make(Opts(projectId: null, json: CredentialJson("p1")));
		rig.Http.Responses.Enqueue(Resp(200, "{\"name\":\"projects/p1/messages/1\"}"));
		Send(rig, Delivery());
		Check.Equal("URI uses project_id from the JSON", Url, rig.Http.Requests.Single().Uri.ToString());
		Check.Equal("client push.fcm", PushHttpClients.Fcm, rig.Http.Requests.Single().Client);

		var optionWins = Make(Opts(projectId: "other", json: CredentialJson("p1")));
		Send(optionWins, Delivery());
		Check.Equal("ProjectId option wins", "https://fcm.googleapis.com/v1/projects/other/messages:send", optionWins.Http.Requests.Single().Uri.ToString());
	}

	private static void Fcm_BuildsMessage()
	{
		var payload = new NotificationPayload
		{
			Route = "/orders/5",
			Data = new Dictionary<string, string>
			{
				["keep"] = "yes", ["from"] = "x", ["gcm.x"] = "x", ["google.y"] = "x", ["message_type"] = "x", ["notification"] = "x", ["Google.Z"] = "x",
			},
		};
		var d = Delivery("Hello", "World", NotificationPriority.High, DateTime.UtcNow.AddMinutes(10), payload);
		var rig = Make();
		Send(rig, d);
		var req = rig.Http.Requests.Single();
		Check.Equal("POST", HttpMethod.Post, req.Method);
		Check.Equal("bearer header", "Bearer fake-access-token", req.Headers["Authorization"]);
		using var doc = JsonDocument.Parse(req.Body!);
		var msg = doc.RootElement.GetProperty("message");
		Check.Equal("token", Token, msg.GetProperty("token").GetString());
		Check.Equal("title", "Hello", msg.GetProperty("notification").GetProperty("title").GetString());
		Check.Equal("body", "World", msg.GetProperty("notification").GetProperty("body").GetString());
		var data = msg.GetProperty("data");
		Check.Equal("data.route", "/orders/5", data.GetProperty("route").GetString());
		Check.Equal("data.notificationId", d.Message.Id.ToString("D"), data.GetProperty("notificationId").GetString());
		Check.Equal("data.keep", "yes", data.GetProperty("keep").GetString());
		var names = data.EnumerateObject().Select(p => p.Name).ToHashSet();
		Check.That("reserved keys dropped", !names.Contains("from") && !names.Contains("gcm.x") && !names.Contains("google.y") && !names.Contains("message_type") && !names.Contains("notification") && !names.Contains("Google.Z"));
		var android = msg.GetProperty("android");
		Check.Equal("priority HIGH", "HIGH", android.GetProperty("priority").GetString());
		var ttl = android.GetProperty("ttl").GetString()!;
		var ttlSeconds = int.Parse(ttl.TrimEnd('s'));
		Check.That("ttl ends with s and is about 600", ttl.EndsWith('s') && ttlSeconds is >= 597 and <= 600, $"was {ttl}");
		Check.Equal("tag is the collapse id", PushContent.CollapseId(d.Message.Id), android.GetProperty("notification").GetProperty("tag").GetString());
		Check.That("no collapse_key", !android.TryGetProperty("collapse_key", out _));

		var normal = Make();
		Send(normal, Delivery());
		using var nd = JsonDocument.Parse(normal.Http.Requests.Single().Body!);
		Check.Equal("priority NORMAL", "NORMAL", nd.RootElement.GetProperty("message").GetProperty("android").GetProperty("priority").GetString());
		var defaultTtl = nd.RootElement.GetProperty("message").GetProperty("android").GetProperty("ttl").GetString();
		Check.Equal("default ttl is the configured hours", $"{72 * 3600}s", defaultTtl);

		var big = Make();
		Send(big, Delivery(new string('த', 200), string.Concat(Enumerable.Repeat("😀", 5000))));
		var bytes = big.Http.Requests.Single().Body!.Length;
		Check.That("whole body within 4096 bytes for a huge body", bytes <= 4096, $"was {bytes}");
		using var bd = JsonDocument.Parse(big.Http.Requests.Single().Body!);
		Check.That("huge body ends with ellipsis", bd.RootElement.GetProperty("message").GetProperty("notification").GetProperty("body").GetString()!.EndsWith('…'));

		var ascii = Make();
		Send(ascii, Delivery("T", new string('a', 10_000)));
		Check.That("10,000-char body within 4096 bytes", ascii.Http.Requests.Single().Body!.Length <= 4096);
	}

	private static void Fcm_200_IsSent()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(200, "{\"name\":\"projects/p1/messages/0:123\"}"));
		var r = Send(rig, Delivery());
		Check.Equal("Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("provider id is the name", "projects/p1/messages/0:123", r.ProviderMessageId);
	}

	private static void Fcm_404Unregistered_IsInvalidRecipient()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(404, ErrorBody("NOT_FOUND", "UNREGISTERED")));
		var r = Send(rig, Delivery());
		Check.Equal("InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("code UNREGISTERED", "UNREGISTERED", r.ErrorCode);
	}

	private static void Fcm_Bare404_IsPermanentNotInvalid()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(404, ErrorBody("NOT_FOUND")));
		var r = Send(rig, Delivery());
		Check.Equal("bare 404: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("bare 404: code NOT_FOUND", "NOT_FOUND", r.ErrorCode);
		var noBody = Make();
		noBody.Http.Responses.Enqueue(Resp(404, ""));
		Check.Equal("404 with no body: still not a dead token", ChannelOutcome.PermanentFailure, Send(noBody, Delivery()).Outcome);
	}

	private static void Fcm_400TokenField_IsInvalidRecipient()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(400, ErrorBody("INVALID_ARGUMENT", field: "message.token")));
		var r = Send(rig, Delivery());
		Check.Equal("token field: InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("token field: code", "INVALID_TOKEN", r.ErrorCode);

		var other = Make();
		other.Http.Responses.Enqueue(Resp(400, ErrorBody("INVALID_ARGUMENT", field: "message.data")));
		var o = Send(other, Delivery());
		Check.Equal("data field: PermanentFailure", ChannelOutcome.PermanentFailure, o.Outcome);
		Check.Equal("data field: code", "INVALID_ARGUMENT", o.ErrorCode);
	}

	private static void Fcm_SenderIdMismatch_IsPermanentNotInvalid()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(403, ErrorBody("PERMISSION_DENIED", "SENDER_ID_MISMATCH")));
		var r = Send(rig, Delivery());
		Check.Equal("PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("code SENDER_ID_MISMATCH", "SENDER_ID_MISMATCH", r.ErrorCode);
	}

	private static void Fcm_401_RefreshesTokenOnceThenRetryable()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(401, ErrorBody("UNAUTHENTICATED")));
		rig.Http.Responses.Enqueue(Resp(200, "{\"name\":\"projects/p1/messages/9\"}"));
		var r = Send(rig, Delivery());
		Check.Equal("401 then 200: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("token source called twice", 2, rig.Tokens.Calls.Count);
		Check.That("second call forced a refresh", rig.Tokens.Calls[0] == false && rig.Tokens.Calls[1] == true);
		Check.Equal("resend used the refreshed token", "Bearer refreshed", rig.Http.Requests[1].Headers["Authorization"]);

		var twice = Make();
		twice.Http.Responses.Enqueue(Resp(401, ErrorBody("UNAUTHENTICATED")));
		twice.Http.Responses.Enqueue(Resp(401, ErrorBody("UNAUTHENTICATED")));
		var t = Send(twice, Delivery());
		Check.Equal("401 twice: RetryableFailure", ChannelOutcome.RetryableFailure, t.Outcome);
		Check.Equal("401 twice: code AUTH", "AUTH", t.ErrorCode);
		Check.Equal("401 twice: exactly 2 requests", 2, twice.Http.Requests.Count);
	}

	private static void Fcm_429_RetryAfterAtLeastOneMinute()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(429, ErrorBody("RESOURCE_EXHAUSTED", "QUOTA_EXCEEDED")));
		var r = Send(rig, Delivery());
		Check.Equal("429: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("429 no header: 1 minute", TimeSpan.FromMinutes(1), r.RetryAfter);

		var five = Make();
		five.Http.Responses.Enqueue(Resp(429, ErrorBody("RESOURCE_EXHAUSTED", "QUOTA_EXCEEDED"), "300"));
		Check.Equal("429 Retry-After 300: 5 minutes", TimeSpan.FromMinutes(5), Send(five, Delivery()).RetryAfter);

		var small = Make();
		small.Http.Responses.Enqueue(Resp(429, "", "5"));
		Check.Equal("429 Retry-After 5: still 1 minute", TimeSpan.FromMinutes(1), Send(small, Delivery()).RetryAfter);
	}

	private static void Fcm_503_HonoursRetryAfter()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(503, ErrorBody("UNAVAILABLE"), "30"));
		var r = Send(rig, Delivery());
		Check.Equal("503: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("503: RetryAfter 30 s", TimeSpan.FromSeconds(30), r.RetryAfter);

		var five = Make();
		five.Http.Responses.Enqueue(Resp(500, ErrorBody("INTERNAL")));
		var f = Send(five, Delivery());
		Check.Equal("500: RetryableFailure", ChannelOutcome.RetryableFailure, f.Outcome);
		Check.That("500 without header: no RetryAfter", f.RetryAfter == null);
	}

	private static void Fcm_ErrorTextNeverHoldsTokenOrRawBody()
	{
		foreach (var status in new[] { 400, 403, 404, 429, 500 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, ErrorBody("WEIRD thing " + Token + " SECRETBODY", "SECRETBODY_" + Token)));
			var r = Send(rig, Delivery());
			var all = (r.ErrorMessage ?? "") + "|" + (r.ErrorCode ?? "") + "|" + (r.ProviderMessageId ?? "");
			Check.That($"HTTP {status}: no token or raw body stored", !all.Contains("SECRETBODY", StringComparison.OrdinalIgnoreCase) && !all.Contains("SECRETtoken", StringComparison.OrdinalIgnoreCase) && !all.Contains("Requested entity"), all);
		}
		var plain = Make();
		plain.Http.Responses.Enqueue(Resp(404, ErrorBody("NOT_FOUND", "UNREGISTERED")));
		var p = Send(plain, Delivery());
		Check.Equal("fixed text with the code only", "FCM refused the message (UNREGISTERED).", p.ErrorMessage);
	}

	private static void GoogleJwt_SignsVerifiably()
	{
		using var rsa = RSA.Create(2048);
		var pem = rsa.ExportPkcs8PrivateKeyPem();
		var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var jwt = GoogleJwt.Create("svc@p1.iam.gserviceaccount.com", pem, now);
		var parts = jwt.Split('.');
		Check.Equal("three parts", 3, parts.Length);
		using var header = JsonDocument.Parse(PushContent.FromBase64Url(parts[0]));
		Check.Equal("alg RS256", "RS256", header.RootElement.GetProperty("alg").GetString());
		Check.Equal("typ JWT", "JWT", header.RootElement.GetProperty("typ").GetString());
		using var claims = JsonDocument.Parse(PushContent.FromBase64Url(parts[1]));
		var c = claims.RootElement;
		var iat = new DateTimeOffset(now).ToUnixTimeSeconds();
		Check.Equal("iss", "svc@p1.iam.gserviceaccount.com", c.GetProperty("iss").GetString());
		Check.Equal("scope", "https://www.googleapis.com/auth/firebase.messaging", c.GetProperty("scope").GetString());
		Check.Equal("aud", "https://oauth2.googleapis.com/token", c.GetProperty("aud").GetString());
		Check.Equal("iat", iat, c.GetProperty("iat").GetInt64());
		Check.Equal("exp = iat + 3600", iat + 3600, c.GetProperty("exp").GetInt64());
		var ok = rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), PushContent.FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		Check.That("signature verifies with the public key", ok);
	}

	private static Dictionary<string, string> Form(PushHttpRequest r) =>
		Encoding.UTF8.GetString(r.Body!).Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));

	private static void GoogleTokenSource_PostsFormAndCaches()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"t\",\"expires_in\":3600}"));
		var source = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(Opts()), http);
		var first = source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		var second = source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("both calls return the token", first == "t" && second == "t");
		Check.Equal("second call reused the cache: one request", 1, http.Requests.Count);
		var req = http.Requests.Single();
		Check.Equal("token endpoint ignores token_uri", "https://oauth2.googleapis.com/token", req.Uri.ToString());
		Check.Equal("client push.oauth", PushHttpClients.OAuth, req.Client);
		Check.Equal("POST", HttpMethod.Post, req.Method);
		Check.Equal("form content type", "application/x-www-form-urlencoded", req.ContentType);
		var form = Form(req);
		Check.Equal("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer", form["grant_type"]);
		Check.That("assertion is a JWT", form["assertion"].Split('.').Length == 3);

		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"t2\",\"expires_in\":3600}"));
		var forced = source.GetTokenAsync(true, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("forceRefresh fetches a new token", forced == "t2" && http.Requests.Count == 2);
	}

	private static void GoogleTokenSource_Non200_ThrowsWithoutBody()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(400, "{\"error\":\"invalid_grant\",\"detail\":\"SECRETBODY\"}"));
		var source = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(Opts()), http);
		try
		{
			source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
			Check.That("non-200 throws", false);
		}
		catch (InvalidOperationException ex)
		{
			Check.Equal("fixed text, no body", "FCM access token request failed (HTTP 400).", ex.Message);
		}
	}

	private static void Fcm_TokenSourceFailure_IsRetryableAuthToken()
	{
		foreach (var failure in new Exception[]
		{
			new InvalidOperationException("FCM access token request failed (HTTP 400). SECRETBODY"),
			new HttpRequestException("No such host SECRETBODY"),
		})
		{
			var rig = Make();
			rig.Tokens.Fail = failure;
			var r = Send(rig, Delivery());
			var name = failure.GetType().Name;
			Check.Equal($"{name}: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
			Check.Equal($"{name}: code AUTH_TOKEN", "AUTH_TOKEN", r.ErrorCode);
			Check.Equal($"{name}: fixed text", "Could not get an FCM access token.", r.ErrorMessage);
			Check.Equal($"{name}: nothing sent", 0, rig.Http.Requests.Count);
		}
	}

	private static void Fcm_200NonObjectBody_IsSentWithoutId()
	{
		foreach (var body in new[] { "[1,2]", "\"projects/p1/messages/1\"", "42", "" })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(200, body));
			var r = Send(rig, Delivery());
			Check.Equal($"200 body {body}: Sent", ChannelOutcome.Sent, r.Outcome);
			Check.That($"200 body {body}: no provider id", r.ProviderMessageId == null);
		}
	}

	private static void Fcm_NonObjectErrorBody_IsMappedByStatus()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(404, "[\"" + Token + "\"]"));
		var r = Send(rig, Delivery());
		Check.Equal("404 with an array body: PermanentFailure, no throw", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("404 with an array body: code HTTP404", "HTTP404", r.ErrorCode);
	}

	private static void GoogleTokenSource_CredentialChange_FetchesNewToken()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"old\",\"expires_in\":3600}"));
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"new\",\"expires_in\":3600}"));
		var options = Opts();
		var source = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(options), http);
		Check.Equal("first token", "old", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());

		// The monitor hands out the same options object; a new key in it is what a reload looks like.
		options.ServiceAccountJson = JsonSerializer.Serialize(new Dictionary<string, string?>
		{
			["project_id"] = "p1", ["client_email"] = "svc@p1.iam.gserviceaccount.com", ["private_key"] = MakeKeyPem(),
		});
		Check.Equal("a new key gets a new token at once", "new", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("two token requests", 2, http.Requests.Count);
		Check.Equal("and the new token is cached", "new", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("still two token requests", 2, http.Requests.Count);
	}

	private static void GoogleTokenSource_ExpiresInAsString()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"a\",\"expires_in\":\"3600\"}"));
		var source = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(Opts()), http);
		source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("expires_in \"3600\": cached", "a", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("expires_in \"3600\": one request", 1, http.Requests.Count);

		// "200" read as a string means "do not cache" (under the 300 s margin); the 3600 default would have cached it.
		var shortLived = new Transport();
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"x\",\"expires_in\":\"200\"}"));
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"y\",\"expires_in\":\"200\"}"));
		var s2 = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(Opts()), shortLived);
		s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("expires_in \"200\" is read: not cached", "y", s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());

		var array = new Transport();
		array.Responses.Enqueue(Resp(200, "[\"access_token\"]"));
		var s3 = new GoogleServiceAccountTokenSource(new Monitor<FcmOptions>(Opts()), array);
		Check.Throws<InvalidOperationException>("a non-object token response throws the fixed error",
			() => s3.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
	}
}
