using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Apns;
using SPIC.Notifications.Channels.Fcm;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Channels.WebPush;

namespace SPIC.RegressionHarness;

/// <summary>Web push channel: RFC 8291 encryption (RFC test vector), VAPID, request shape, error mapping. No network.</summary>
internal static class NotificationWebPushChannelTests
{
	private const string Endpoint = "https://fcm.googleapis.com/fcm/send/abc";

	public static void Run()
	{
		Console.WriteLine("Notification web push channel");

		WebPushEncryptor_MatchesRfc8291AppendixA();
		WebPushEncryptor_RoundTrips();
		Vapid_HeaderShapeAndClaims();
		Vapid_CachesPerAudience();
		WebPush_NotConfigured_WhenKeysMismatch();
		WebPush_BuildsRequest();
		WebPush_201_IsSent();
		WebPush_404_410_AreInvalidRecipient();
		WebPush_403_IsPermanentNotInvalid();
		WebPush_429_And_5xx_HonourRetryAfter();
		WebPush_ForeignEndpointAtSend_IsInvalidRecipient();
		WebPush_ErrorNeverHoldsEndpoint();
		WebPush_SecretsOfCoversTokenEndpointAndKeys();
		Credentials_ToStringDoesNotPrintSecrets();
	}

	// ---- fakes -------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Store(string token) : IPushDeviceStore
	{
		public Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct) =>
			Task.FromResult<PushDevice?>(new PushDevice(deviceId, "A", NotificationDevicePlatform.Web, token, true));
	}

	private sealed class Transport : IPushTransport
	{
		public readonly List<PushHttpRequest> Requests = new();
		public readonly Queue<PushHttpResponse> Responses = new();
		public Task<PushHttpResponse> SendAsync(PushHttpRequest request, CancellationToken ct)
		{
			Requests.Add(request);
			return Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : Resp(201));
		}
	}

	private static PushHttpResponse Resp(int status, string body = "", string? retryAfter = null, string? location = null)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (retryAfter != null) h["Retry-After"] = retryAfter;
		if (location != null) h["Location"] = location;
		return new PushHttpResponse(status, h, body);
	}

	private sealed class Probe(IPushDeviceStore d, IOptionsMonitor<WebPushOptions> o, IOptionsMonitor<PushOptions> p, IPushTransport t, VapidSigner s)
		: WebPushChannel(d, o, p, t, s)
	{
		public IEnumerable<string> Secrets(PushDevice device) => SecretsOf(device);
	}

	// ---- keys --------------------------------------------------------------------------------------

	private sealed record Pair(string Public, string Private);

	private static Pair NewPair()
	{
		using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var p = k.ExportParameters(true);
		return new Pair(PushContent.Base64Url(Concat(new byte[] { 4 }, p.Q.X!, p.Q.Y!)), PushContent.Base64Url(p.D!));
	}

	private static readonly Pair Vapid = NewPair();

	private static byte[] Concat(params byte[][] parts) => parts.SelectMany(x => x).ToArray();

	private static WebPushOptions Opts(Pair? pair = null, string? subject = "mailto:ops@example.org", string? publicKeyOverride = null) =>
		new() { Subject = subject, PublicKey = publicKeyOverride ?? (pair ?? Vapid).Public, PrivateKey = (pair ?? Vapid).Private };

	private sealed record Ua(ECDiffieHellman Key, byte[] Public, byte[] Auth);

	private static Ua NewUa()
	{
		var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
		var p = key.ExportParameters(false);
		return new Ua(key, Concat(new byte[] { 4 }, p.Q.X!, p.Q.Y!), RandomNumberGenerator.GetBytes(16));
	}

	private static string TokenFor(Ua ua, string endpoint = Endpoint) =>
		JsonSerializer.Serialize(new { endpoint, keys = new { p256dh = PushContent.Base64Url(ua.Public), auth = PushContent.Base64Url(ua.Auth) } });

	private sealed record Rig(WebPushChannel Channel, Transport Http, Ua Ua, string Token);

	private static Rig Make(WebPushOptions? options = null, string? endpoint = null, int hours = 72)
	{
		var ua = NewUa();
		var token = TokenFor(ua, endpoint ?? Endpoint);
		var http = new Transport();
		var channel = new WebPushChannel(new Store(token), new Monitor<WebPushOptions>(options ?? Opts()),
			new Monitor<PushOptions>(new PushOptions { DefaultTimeToLiveHours = hours }), http, new VapidSigner());
		return new Rig(channel, http, ua, token);
	}

	private static NotificationDelivery Delivery(string title = "T", string body = "B", NotificationPriority priority = NotificationPriority.Normal,
		DateTime? expires = null, NotificationPayload? payload = null)
	{
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.WebPush, Recipient = "device:7", DeviceId = 7, TargetUserId = "A",
			Title = title, Body = body, SourceModule = "Test", Priority = priority, ExpiresAt = expires,
		};
		return new NotificationDelivery(m, m.Recipient, payload ?? new NotificationPayload(), new List<NotificationAttachment>(), null);
	}

	private static ChannelSendResult Send(Rig r, NotificationDelivery d) => r.Channel.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static byte[] B(string s) => PushContent.FromBase64Url(s);

	/// <summary>Test-side RFC 8291 decryption with the user agent's private key (independent of the encryptor under test).</summary>
	private static byte[] Decrypt(byte[] message, Ua ua)
	{
		var salt = message[..16];
		var idlen = message[20];
		var asPublic = message[21..(21 + idlen)];
		var cipher = message[(21 + idlen)..^16];
		var tag = message[^16..];
		using var asKey = ECDiffieHellman.Create(new ECParameters
		{
			Curve = ECCurve.NamedCurves.nistP256,
			Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] },
		});
		var secret = ua.Key.DeriveRawSecretAgreement(asKey.PublicKey);
		var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, secret, ua.Auth);
		var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), ua.Public, asPublic);
		var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
		var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
		var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
		var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
		var plain = new byte[cipher.Length];
		using var aes = new AesGcm(cek, 16);
		aes.Decrypt(nonce, cipher, tag, plain);
		var end = plain.Length - 1;
		while (end >= 0 && plain[end] == 0) end--;
		if (end < 0 || plain[end] != 2) throw new CryptographicException("bad padding delimiter");
		return plain[..end];
	}

	// ---- tests -------------------------------------------------------------------------------------

	private static void WebPushEncryptor_MatchesRfc8291AppendixA()
	{
		var plaintext = B("V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24");
		var asPrivate = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
		var asPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
		var uaPublic = B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
		var salt = B("DGv6ra1nlYgDCS1FRnbzlw");
		var auth = B("BTBZMqHH6r4Tts7J_aSIgg");

		using var sender = ECDiffieHellman.Create(new ECParameters
		{
			Curve = ECCurve.NamedCurves.nistP256,
			D = asPrivate,
			Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] },
		});
		var output = WebPushEncryptor.Encrypt(plaintext, uaPublic, auth, sender, salt);

		var header = B("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
		var rest = B("8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ");
		Check.Equal("header is 86 bytes", 86, header.Length);
		Check.That("first 86 bytes equal the RFC header", output.Take(86).SequenceEqual(header));
		Check.That("remaining bytes equal the RFC ciphertext", output.Skip(86).SequenceEqual(rest));
		Check.Equal("total length matches header + ciphertext", header.Length + rest.Length, output.Length);
	}

	private static void WebPushEncryptor_RoundTrips()
	{
		var ua = NewUa();
		var text = Encoding.UTF8.GetBytes("Hello, வணக்கம் 🌍");
		var a = WebPushEncryptor.Encrypt(text, ua.Public, ua.Auth);
		var b = WebPushEncryptor.Encrypt(text, ua.Public, ua.Auth);
		Check.That("decrypts to the plaintext", Decrypt(a, ua).SequenceEqual(text));
		Check.That("second message decrypts too", Decrypt(b, ua).SequenceEqual(text));
		Check.That("two encryptions of the same text differ", !a.SequenceEqual(b));
		Check.Equal("record size field is 4096", 4096, (a[16] << 24) | (a[17] << 16) | (a[18] << 8) | a[19]);
		Check.Equal("key id length is 65", 65, (int)a[20]);
		Check.Throws<ArgumentException>("plaintext over 3993 bytes is refused", () => WebPushEncryptor.Encrypt(new byte[3994], ua.Public, ua.Auth));
		Check.That("plaintext of exactly 3993 bytes is accepted", Decrypt(WebPushEncryptor.Encrypt(new byte[3993], ua.Public, ua.Auth), ua).Length == 3993);
		Check.Throws<ArgumentException>("a short user agent key is refused", () => WebPushEncryptor.Encrypt(text, new byte[10], ua.Auth));
		Check.Throws<ArgumentException>("a short auth secret is refused", () => WebPushEncryptor.Encrypt(text, ua.Public, new byte[3]));
	}

	private static ECDsa PublicOnly(string publicKey)
	{
		var p = B(publicKey);
		return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = p[1..33], Y = p[33..65] } });
	}

	private static void Vapid_HeaderShapeAndClaims()
	{
		var signer = new VapidSigner();
		var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var o = Opts();
		var auth = signer.GetAuthorization(new Uri(Endpoint), o, now);
		Check.That("starts with vapid t=", auth.StartsWith("vapid t=", StringComparison.Ordinal));
		var parts = auth.Substring("vapid t=".Length).Split(", k=");
		Check.Equal("k= equals the public key", Vapid.Public, parts[1]);
		var jwt = parts[0].Split('.');
		Check.Equal("three JWT parts", 3, jwt.Length);
		Check.Equal("header", "{\"typ\":\"JWT\",\"alg\":\"ES256\"}", Encoding.UTF8.GetString(B(jwt[0])));
		var claims = JsonDocument.Parse(B(jwt[1])).RootElement;
		Check.Equal("aud is the push service origin", "https://fcm.googleapis.com", claims.GetProperty("aud").GetString());
		var hours = (claims.GetProperty("exp").GetInt64() - new DateTimeOffset(now).ToUnixTimeSeconds()) / 3600.0;
		Check.That("exp is about 12 hours ahead", hours > 11.9 && hours < 12.1);
		Check.Equal("sub", "mailto:ops@example.org", claims.GetProperty("sub").GetString());
		var sig = B(jwt[2]);
		Check.Equal("signature is 64 bytes (P1363)", 64, sig.Length);
		using var pub = PublicOnly(Vapid.Public);
		Check.That("signature verifies with the public key",
			pub.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

		var withPort = signer.GetAuthorization(new Uri("https://push.example.com:8443/x"), o, now);
		var aud = JsonDocument.Parse(B(withPort.Substring("vapid t=".Length).Split('.')[1])).RootElement.GetProperty("aud").GetString();
		Check.Equal("a non-default port stays in aud", "https://push.example.com:8443", aud);
		Check.Throws<InvalidOperationException>("an unusable key throws from the signer", () => signer.GetAuthorization(new Uri(Endpoint), new WebPushOptions(), now));
	}

	private static void Vapid_CachesPerAudience()
	{
		var signer = new VapidSigner();
		var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		var o = Opts();
		var a = signer.GetAuthorization(new Uri(Endpoint), o, t0);
		Check.Equal("same audience, +10 h: reused", a, signer.GetAuthorization(new Uri("https://fcm.googleapis.com/other/path"), o, t0.AddHours(10)));
		Check.That("same audience, +11.5 h: renewed", a != signer.GetAuthorization(new Uri(Endpoint), o, t0.AddHours(11.5)));
		var mozilla = signer.GetAuthorization(new Uri("https://updates.push.services.mozilla.com/wpush/v2/x"), o, t0);
		Check.That("another audience gets its own token", mozilla != a);
		var other = signer.GetAuthorization(new Uri(Endpoint), Opts(NewPair()), t0.AddHours(12.5));
		Check.That("a different key never reuses the cached token", !other.Contains(Vapid.Public));
	}

	private static void WebPush_NotConfigured_WhenKeysMismatch()
	{
		var other = NewPair();
		var mismatch = Make(Opts(publicKeyOverride: other.Public));
		Check.That("public key of another pair: not configured", !mismatch.Channel.IsConfigured);
		Check.Equal("mismatch: NotConfigured", ChannelOutcome.NotConfigured, Send(mismatch, Delivery()).Outcome);
		Check.Equal("mismatch: nothing sent", 0, mismatch.Http.Requests.Count);

		Check.That("blank Subject: not configured", !Make(Opts(subject: " ")).Channel.IsConfigured);
		Check.That("Subject must be mailto: or https:", !Make(Opts(subject: "ops@example.org")).Channel.IsConfigured);
		Check.That("https: Subject is fine", Make(Opts(subject: "https://spic.example.org/contact")).Channel.IsConfigured);

		Check.That("empty options: not configured", !Make(new WebPushOptions()).Channel.IsConfigured);
		Check.That("garbage keys: not configured, no throw", !Make(new WebPushOptions { Subject = "mailto:a@b.c", PublicKey = "x!", PrivateKey = "%%%" }).Channel.IsConfigured);
		Check.That("short private key: not configured", !Make(new WebPushOptions { Subject = "mailto:a@b.c", PublicKey = Vapid.Public, PrivateKey = "AAAA" }).Channel.IsConfigured);
		Check.That("valid pair: configured", Make().Channel.IsConfigured);
	}

	private static void WebPush_BuildsRequest()
	{
		var rig = Make(hours: 72);
		var payload = new NotificationPayload { Route = "/orders/1", Data = new Dictionary<string, string> { ["k"] = "v" } };
		var d = Delivery("Title", "Body", NotificationPriority.High, payload: payload);
		Send(rig, d);
		var req = rig.Http.Requests.Single();
		Check.Equal("URI is the subscription endpoint", Endpoint, req.Uri.ToString());
		Check.Equal("client push.webpush", PushHttpClients.WebPush, req.Client);
		Check.That("POST", req.Method == HttpMethod.Post);
		Check.That("not forced to HTTP/2", !req.Http2);
		var ttl = int.Parse(req.Headers["TTL"]);
		Check.That("TTL is 72 h", ttl >= 72 * 3600 - 5 && ttl <= 72 * 3600);
		Check.Equal("Urgency high", "high", req.Headers["Urgency"]);
		Check.Equal("Topic is the collapse id", PushContent.CollapseId(d.Message.Id), req.Headers["Topic"]);
		Check.Equal("Content-Encoding", "aes128gcm", req.Headers["Content-Encoding"]);
		Check.That("Authorization is vapid", req.Headers["Authorization"].StartsWith("vapid t=", StringComparison.Ordinal));
		Check.Equal("content type", "application/octet-stream", req.ContentType);

		using var doc = JsonDocument.Parse(Decrypt(req.Body!, rig.Ua));
		var root = doc.RootElement;
		Check.Equal("title", "Title", root.GetProperty("title").GetString());
		Check.Equal("body", "Body", root.GetProperty("body").GetString());
		Check.Equal("route", "/orders/1", root.GetProperty("route").GetString());
		Check.Equal("data.k", "v", root.GetProperty("data").GetProperty("k").GetString());
		Check.Equal("id", d.Message.Id.ToString("D"), root.GetProperty("id").GetString());
		Check.Equal("tag", PushContent.CollapseId(d.Message.Id), root.GetProperty("tag").GetString());

		var normal = Make();
		Send(normal, Delivery(priority: NotificationPriority.Normal));
		Check.Equal("Urgency normal", "normal", normal.Http.Requests.Single().Headers["Urgency"]);

		var soon = Make();
		Send(soon, Delivery(expires: DateTime.UtcNow.AddMinutes(10)));
		var ttlSoon = int.Parse(soon.Http.Requests.Single().Headers["TTL"]);
		Check.That("TTL follows the message expiry", ttlSoon > 500 && ttlSoon <= 600);

		var big = Make();
		Send(big, Delivery(body: new string('x', 10000)));
		var plain = Decrypt(big.Http.Requests.Single().Body!, big.Ua);
		Check.That("plaintext is at most 3993 bytes for a 10,000 character body", plain.Length <= 3993);
		Check.That("the long body is still valid JSON", JsonDocument.Parse(plain).RootElement.GetProperty("body").GetString()!.StartsWith("xxx", StringComparison.Ordinal));

		var emoji = Make();
		Send(emoji, Delivery(title: new string('t', 300), body: string.Concat(Enumerable.Repeat("வணக்கம்🌍", 800))));
		Check.That("emoji and Tamil body fits", Decrypt(emoji.Http.Requests.Single().Body!, emoji.Ua).Length <= 3993);
	}

	private static void WebPush_201_IsSent()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(201, location: "https://fcm.googleapis.com/fcm/send/abc/LOCATION"));
		var r = Send(rig, Delivery());
		Check.Equal("201: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.That("the Location header is not stored", r.ProviderMessageId == null);
	}

	private static void WebPush_404_410_AreInvalidRecipient()
	{
		foreach (var status in new[] { 404, 410 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, "gone"));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		}
	}

	private static void WebPush_403_IsPermanentNotInvalid()
	{
		foreach (var status in new[] { 401, 403 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, "bad vapid"));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
			Check.Equal($"{status}: code VAPID", "VAPID", r.ErrorCode);
		}
		foreach (var status in new[] { 400, 413 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		}
	}

	private static void WebPush_429_And_5xx_HonourRetryAfter()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(429, retryAfter: "120"));
		var r = Send(rig, Delivery());
		Check.Equal("429: Retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("429: Retry-After 120 -> 2 minutes", TimeSpan.FromMinutes(2), r.RetryAfter);

		var noHeader = Make();
		noHeader.Http.Responses.Enqueue(Resp(429));
		var r2 = Send(noHeader, Delivery());
		Check.That("429 without header still waits a minute", r2.RetryAfter == TimeSpan.FromMinutes(1));

		var s = Make();
		s.Http.Responses.Enqueue(Resp(503, retryAfter: "30"));
		var r3 = Send(s, Delivery());
		Check.Equal("503: Retryable", ChannelOutcome.RetryableFailure, r3.Outcome);
		Check.That("503: honours Retry-After", r3.RetryAfter == TimeSpan.FromSeconds(30));
		var s2 = Make();
		s2.Http.Responses.Enqueue(Resp(500));
		Check.Equal("500: Retryable", ChannelOutcome.RetryableFailure, Send(s2, Delivery()).Outcome);
	}

	private static void WebPush_ForeignEndpointAtSend_IsInvalidRecipient()
	{
		var rig = Make(endpoint: "https://evil.example.com/push/abc");
		var r = Send(rig, Delivery());
		Check.Equal("foreign host: InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("foreign host: BadToken", "BadToken", r.ErrorCode);
		Check.Equal("foreign host: nothing sent", 0, rig.Http.Requests.Count);

		var configured = Make(new WebPushOptions { Subject = "mailto:a@b.c", PublicKey = Vapid.Public, PrivateKey = Vapid.Private, AllowedEndpointHosts = { "push.example.org" } },
			endpoint: "https://push.example.org/x");
		Check.Equal("configured host is sent to", ChannelOutcome.Sent, Send(configured, Delivery()).Outcome);
		var defaultsKept = Make(new WebPushOptions { Subject = "mailto:a@b.c", PublicKey = Vapid.Public, PrivateKey = Vapid.Private, AllowedEndpointHosts = { "Push.Example.org", "push.example.org" } });
		Check.Equal("a configured list keeps the defaults working", ChannelOutcome.Sent, Send(defaultsKept, Delivery()).Outcome);
		var eff = new WebPushOptions { AllowedEndpointHosts = { "Push.Example.org", "push.example.org", " " } }.EffectiveAllowedEndpointHosts;
		Check.That("configured list adds the new host (lower-case, distinct)", eff.Contains("push.example.org") && eff.Count(h => h == "push.example.org") == 1);
		Check.That("configured list keeps every default", PushTokenRules.DefaultWebPushHosts.All(eff.Contains));
		Check.That("empty list is the defaults", new WebPushOptions().EffectiveAllowedEndpointHosts.SequenceEqual(PushTokenRules.DefaultWebPushHosts));
		Check.That("http endpoint is refused", Send(Make(endpoint: "http://fcm.googleapis.com/x"), Delivery()).Outcome == ChannelOutcome.InvalidRecipient);
	}

	private static void WebPush_ErrorNeverHoldsEndpoint()
	{
		foreach (var status in new[] { 400, 403, 404, 429, 500 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status, "failed for " + Endpoint + " " + rig.Token));
			var r = Send(rig, Delivery());
			var text = r.ErrorCode + "|" + r.ErrorMessage + "|" + r.ProviderMessageId;
			Check.That($"{status}: no endpoint or token in stored text", !text.Contains("fcm.googleapis.com") && !text.Contains("abc") && !text.Contains(rig.Token));
		}
	}

	private static void WebPush_SecretsOfCoversTokenEndpointAndKeys()
	{
		var ua = NewUa();
		var token = TokenFor(ua);
		var probe = new Probe(new Store(token), new Monitor<WebPushOptions>(Opts()), new Monitor<PushOptions>(new PushOptions()), new Transport(), new VapidSigner());
		var secrets = probe.Secrets(new PushDevice(1, "A", NotificationDevicePlatform.Web, token, true)).ToList();
		Check.That("token", secrets.Contains(token));
		Check.That("endpoint", secrets.Contains(Endpoint));
		Check.That("p256dh", secrets.Contains(PushContent.Base64Url(ua.Public)));
		Check.That("auth", secrets.Contains(PushContent.Base64Url(ua.Auth)));
		var junk = probe.Secrets(new PushDevice(1, "A", NotificationDevicePlatform.Web, "not json", true)).ToList();
		Check.That("an unparsable token still yields the token", junk.Contains("not json"));
	}

	private static void Credentials_ToStringDoesNotPrintSecrets()
	{
		var pem = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();
		var apns = new ApnsOptions { KeyId = "KEY1234567", TeamId = "TEAM123456", BundleId = "in.spic.one", PrivateKey = pem };
		Check.That("apns credential reads", apns.TryReadCredential(out var ac));
		var apnsText = ac.ToString();
		Check.That("ApnsCredential.ToString has no PEM", !apnsText.Contains("BEGIN") && !apnsText.Contains(pem.Split('\n')[1].Trim()));
		Check.That("ApnsCredential.ToString keeps the key id", apnsText.Contains("KEY1234567"));

		using var rsa = RSA.Create(2048);
		var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
		var json = JsonSerializer.Serialize(new { project_id = "p-1", client_email = "x@p-1.iam.gserviceaccount.com", private_key = rsaPem });
		Check.That("fcm credential reads", new FcmOptions { ServiceAccountJson = json }.TryReadCredential(out var fc));
		var fcmText = fc.ToString();
		Check.That("FcmCredential.ToString has no PEM", !fcmText.Contains("BEGIN") && !fcmText.Contains(rsaPem.Split('\n')[1].Trim()));
		Check.That("FcmCredential.ToString keeps the project", fcmText.Contains("p-1"));

		Check.That("web push credential reads", Opts().TryReadCredential(out var wc));
		var wpText = wc.ToString();
		Check.That("WebPushCredential.ToString has no private key", !wpText.Contains(Vapid.Private));
		Check.That("WebPushCredential.ToString keeps the subject", wpText.Contains("mailto:ops@example.org"));
	}
}
