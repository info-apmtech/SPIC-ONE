using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Channels.Windows;

namespace SPIC.RegressionHarness;

/// <summary>Windows (WNS) channel: toast shape, response mapping, token refresh, the Entra token source. No network.</summary>
internal static class NotificationWnsChannelTests
{
	private const string Channel = "https://db5.notify.windows.com/?token=SECRETchannelTOKEN123";
	private const string Tenant = "11111111-2222-3333-4444-555555555555";

	public static void Run()
	{
		Console.WriteLine("Notification WNS channel");

		Wns_NotConfigured_WithoutSecretOrTenant();
		Wns_AllowList_AddsToDefaults();
		Wns_CredentialToString_RedactsSecret();
		Wns_BuildsToast();
		Wns_200_IsSent();
		Wns_404_410_AreInvalidRecipient();
		Wns_403_IsPermanentNotInvalid();
		Wns_401_RefreshesOnce();
		Wns_406_IsRetryableWithFiveMinutes();
		Wns_429_IsRetryableWithFiveMinutes();
		Wns_5xx_IsRetryable();
		Wns_ForeignChannelUri_IsInvalidRecipient();
		Wns_ErrorTextNeverHoldsChannelUri();
		EntraTokenSource_PostsFormAndCaches();
		EntraTokenSource_Non200_ThrowsWithoutBody();
		Wns_TokenSourceFailure_IsRetryableAuthToken();
		EntraTokenSource_CredentialChange_FetchesNewToken();
		EntraTokenSource_ExpiresInAsString();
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
			Task.FromResult<PushDevice?>(new PushDevice(deviceId, "A", NotificationDevicePlatform.Windows, token, true));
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

	private sealed class Tokens : IWnsAccessTokenSource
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

	private static PushHttpResponse Resp(int status, string body = "", string? retryAfter = null, string? wnsStatus = null, string? msgId = null)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (retryAfter != null) h["Retry-After"] = retryAfter;
		if (wnsStatus != null) h["X-WNS-Status"] = wnsStatus;
		if (msgId != null) h["X-WNS-Msg-ID"] = msgId;
		return new PushHttpResponse(status, h, body);
	}

	private static WindowsPushOptions Opts() => new() { TenantId = Tenant, ClientId = "client-1", ClientSecret = "S3CRET-value" };

	private sealed record Rig(WnsChannel Channel, Transport Http, Tokens Tokens);

	private static Rig Make(WindowsPushOptions? options = null, string channelUri = Channel, int hours = 72)
	{
		var http = new Transport();
		var tokens = new Tokens();
		var channel = new WnsChannel(new Store(channelUri), new Monitor<WindowsPushOptions>(options ?? Opts()),
			new Monitor<PushOptions>(new PushOptions { DefaultTimeToLiveHours = hours }), http, tokens);
		return new Rig(channel, http, tokens);
	}

	private static NotificationDelivery Delivery(string title = "T", string body = "B", DateTime? expires = null, NotificationPayload? payload = null)
	{
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Windows, Recipient = "device:7", DeviceId = 7, TargetUserId = "A",
			Title = title, Body = body, SourceModule = "Test", ExpiresAt = expires,
		};
		return new NotificationDelivery(m, m.Recipient, payload ?? new NotificationPayload(), new List<NotificationAttachment>(), null);
	}

	private static ChannelSendResult Send(Rig r, NotificationDelivery d) => r.Channel.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	// ---- tests -------------------------------------------------------------------------------------

	private static void Wns_NotConfigured_WithoutSecretOrTenant()
	{
		var empty = Make(new WindowsPushOptions());
		Check.That("empty options: not configured", !empty.Channel.IsConfigured);
		Check.Equal("empty options: NotConfigured", ChannelOutcome.NotConfigured, Send(empty, Delivery()).Outcome);
		Check.Equal("empty options: nothing sent", 0, empty.Http.Requests.Count);

		Check.That("full options: configured", Make().Channel.IsConfigured);
		Check.That("DNS-safe tenant name is configured", Make(new WindowsPushOptions { TenantId = "contoso.onmicrosoft.com", ClientId = "c", ClientSecret = "s" }).Channel.IsConfigured);
		Check.That("no secret: not configured", !Make(new WindowsPushOptions { TenantId = Tenant, ClientId = "c" }).Channel.IsConfigured);
		Check.That("blank secret: not configured", !Make(new WindowsPushOptions { TenantId = Tenant, ClientId = "c", ClientSecret = "  " }).Channel.IsConfigured);
		Check.That("no client id: not configured", !Make(new WindowsPushOptions { TenantId = Tenant, ClientSecret = "s" }).Channel.IsConfigured);
		Check.That("no tenant: not configured", !Make(new WindowsPushOptions { ClientId = "c", ClientSecret = "s" }).Channel.IsConfigured);
		foreach (var bad in new[] { "evil.example/x", "a/b", "a?b", "a#b", "a b", "a@b", "a:443", "..", "a..b", "-a", "a-", "ten\u00e4nt", "a\\b" })
			Check.That($"tenant '{bad}' is not configured, no throw", !Make(new WindowsPushOptions { TenantId = bad, ClientId = "c", ClientSecret = "s" }).Channel.IsConfigured);
	}

	private static void Wns_AllowList_AddsToDefaults()
	{
		var o = new WindowsPushOptions { TenantId = Tenant, ClientId = "c", ClientSecret = "s" };
		Check.That("empty list: defaults only", o.EffectiveAllowedHostSuffixes.SequenceEqual(PushTokenRules.DefaultWnsHostSuffixes));
		o.AllowedHostSuffixes.Add(".Example.COM");
		o.AllowedHostSuffixes.Add(".example.com");
		o.AllowedHostSuffixes.Add("  ");
		var eff = o.EffectiveAllowedHostSuffixes;
		Check.That("configured list keeps the defaults", eff.Contains(".notify.windows.com"));
		Check.That("configured entries are lower-case", eff.Contains(".example.com") && !eff.Contains(".Example.COM"));
		Check.Equal("duplicates and blanks are dropped", 2, eff.Count);
		var rig = Make(o, "https://x.example.com/ch");
		rig.Http.Responses.Enqueue(Resp(200));
		Check.Equal("a configured host is sent to", ChannelOutcome.Sent, Send(rig, Delivery()).Outcome);
		var def = Make(o);
		Check.Equal("the default host still works", ChannelOutcome.Sent, Send(def, Delivery()).Outcome);
	}

	private static void Wns_CredentialToString_RedactsSecret()
	{
		Check.That("credential reads", Opts().TryReadCredential(out var c));
		Opts().TryReadCredential(out c);
		var text = c.ToString();
		Check.That("ToString has no secret", !text.Contains("S3CRET-value"));
		Check.That("ToString keeps the client id", text.Contains("client-1"));
	}

	private static void Wns_BuildsToast()
	{
		var rig = Make();
		var d = Delivery("Hello <b> & \"you\"", "Body <x> & 'y' \"z\"", payload: new NotificationPayload { Route = "/orders/5?a=1&b=<2>" });
		var r = Send(rig, d);
		Check.Equal("sent", ChannelOutcome.Sent, r.Outcome);
		var req = rig.Http.Requests.Single();
		Check.Equal("posts to the channel uri", Channel, req.Uri.ToString());
		Check.Equal("POST", HttpMethod.Post, req.Method);
		Check.Equal("client push.wns", PushHttpClients.Wns, req.Client);
		Check.Equal("Authorization", "Bearer fake-access-token", req.Headers["Authorization"]);
		Check.Equal("X-WNS-Type", "wns/toast", req.Headers["X-WNS-Type"]);
		Check.Equal("X-WNS-TTL is 72 h", (72 * 3600).ToString(), req.Headers["X-WNS-TTL"]);
		Check.Equal("X-WNS-Tag", PushContent.ShortTag(d.Message.Id), req.Headers["X-WNS-Tag"]);
		Check.That("tag is at most 16 chars", req.Headers["X-WNS-Tag"].Length <= 16);
		Check.That("no X-WNS-Priority", !req.Headers.ContainsKey("X-WNS-Priority"));
		Check.Equal("content type text/xml", "text/xml", req.ContentType);

		var doc = XDocument.Parse(Encoding.UTF8.GetString(req.Body!));
		Check.Equal("root is toast", "toast", doc.Root!.Name.LocalName);
		var launch = doc.Root.Attribute("launch")!.Value;
		Check.That("launch has the encoded route", launch.Contains("route=" + Uri.EscapeDataString("/orders/5?a=1&b=<2>")));
		Check.That("launch has the message id", launch.Contains("id=" + d.Message.Id.ToString("D")));
		var binding = doc.Root.Element("visual")!.Element("binding")!;
		Check.Equal("template", "ToastGeneric", binding.Attribute("template")!.Value);
		var texts = binding.Elements("text").Select(t => t.Value).ToList();
		Check.Equal("title round-trips with markup characters", "Hello <b> & \"you\"", texts[0]);
		Check.Equal("body round-trips with markup characters", "Body <x> & 'y' \"z\"", texts[1]);

		var longBody = Make();
		Send(longBody, Delivery("T", new string('&', 10_000)));
		var big = longBody.Http.Requests.Single().Body!;
		Check.That($"10,000 ampersands fit in 5000 bytes (got {big.Length})", big.Length <= 5000);
		Check.That("long body still parses", XDocument.Parse(Encoding.UTF8.GetString(big)).Root != null);

		var control = Make();
		Send(control, Delivery("a\u0001b\ud800c", "d\u0002e"));
		Check.That("control and lone-surrogate characters do not break the XML",
			control.Http.Requests.Count == 1 && XDocument.Parse(Encoding.UTF8.GetString(control.Http.Requests[0].Body!)).Root != null);

		var noRoute = Make();
		Send(noRoute, Delivery());
		var nrLaunch = XDocument.Parse(Encoding.UTF8.GetString(noRoute.Http.Requests.Single().Body!)).Root!.Attribute("launch")!.Value;
		Check.That("no route: launch is the id only", !nrLaunch.Contains("route=") && nrLaunch.StartsWith("id="));

		var expiring = Make();
		Send(expiring, Delivery(expires: DateTime.UtcNow.AddSeconds(600)));
		var ttl = int.Parse(expiring.Http.Requests.Single().Headers["X-WNS-TTL"]);
		Check.That("TTL follows the message expiry", ttl is > 500 and <= 600);
	}

	private static void Wns_200_IsSent()
	{
		var ok = Make();
		ok.Http.Responses.Enqueue(Resp(200, wnsStatus: "received", msgId: "MSG-123"));
		var r = Send(ok, Delivery());
		Check.Equal("200 received: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("ProviderMessageId is X-WNS-Msg-ID", "MSG-123", r.ProviderMessageId);

		foreach (var s in new[] { "dropped", "channelthrottled" })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(200, wnsStatus: s));
			var x = Send(rig, Delivery());
			Check.Equal($"{s}: Retryable", ChannelOutcome.RetryableFailure, x.Outcome);
			Check.Equal($"{s}: code", s, x.ErrorCode);
		}
	}

	private static void Wns_404_410_AreInvalidRecipient()
	{
		foreach (var status in new[] { 404, 410 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		}
	}

	private static void Wns_403_IsPermanentNotInvalid()
	{
		foreach (var status in new[] { 403, 400, 405, 413 })
		{
			var rig = Make();
			rig.Http.Responses.Enqueue(Resp(status));
			var r = Send(rig, Delivery());
			Check.Equal($"{status}: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		}
	}

	private static void Wns_401_RefreshesOnce()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(401));
		rig.Http.Responses.Enqueue(Resp(200, msgId: "M"));
		var r = Send(rig, Delivery());
		Check.Equal("401 then 200: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("two requests", 2, rig.Http.Requests.Count);
		Check.That("first not forced, second forced", rig.Tokens.Calls.SequenceEqual(new[] { false, true }));
		Check.Equal("second request used the refreshed token", "Bearer refreshed", rig.Http.Requests[1].Headers["Authorization"]);

		var twice = Make();
		twice.Http.Responses.Enqueue(Resp(401));
		twice.Http.Responses.Enqueue(Resp(401));
		var t = Send(twice, Delivery());
		Check.Equal("401 twice: Retryable", ChannelOutcome.RetryableFailure, t.Outcome);
		Check.Equal("401 twice: AUTH", "AUTH", t.ErrorCode);
		Check.Equal("401 twice: exactly two requests", 2, twice.Http.Requests.Count);
	}

	private static void Wns_406_IsRetryableWithFiveMinutes()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(406));
		var r = Send(rig, Delivery());
		Check.Equal("406: Retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.That("406: five minutes", r.RetryAfter == TimeSpan.FromMinutes(5));

		var hdr = Make();
		hdr.Http.Responses.Enqueue(Resp(406, retryAfter: "120"));
		Check.That("406 with Retry-After: the header", Send(hdr, Delivery()).RetryAfter == TimeSpan.FromSeconds(120));
	}

	private static void Wns_429_IsRetryableWithFiveMinutes()
	{
		var rig = Make();
		rig.Http.Responses.Enqueue(Resp(429));
		var r = Send(rig, Delivery());
		Check.Equal("429: Retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("429: code is HTTP429 (the channel's code format)", "HTTP429", r.ErrorCode);
		Check.That("429: five minutes", r.RetryAfter == TimeSpan.FromMinutes(5));

		var hdr = Make();
		hdr.Http.Responses.Enqueue(Resp(429, retryAfter: "90"));
		Check.That("429 with Retry-After: the header", Send(hdr, Delivery()).RetryAfter == TimeSpan.FromSeconds(90));
	}

	private static void Wns_5xx_IsRetryable()
	{
		var a = Make();
		a.Http.Responses.Enqueue(Resp(503, retryAfter: "30"));
		var r = Send(a, Delivery());
		Check.Equal("503: Retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.That("503: honours Retry-After", r.RetryAfter == TimeSpan.FromSeconds(30));
		var b = Make();
		b.Http.Responses.Enqueue(Resp(500));
		Check.Equal("500: Retryable", ChannelOutcome.RetryableFailure, Send(b, Delivery()).Outcome);
	}

	private static void Wns_ForeignChannelUri_IsInvalidRecipient()
	{
		foreach (var uri in new[] { "https://evil.example.com/x", "http://db5.notify.windows.com/x", "https://notify.windows.com.evil.example/", "https://u@db5.notify.windows.com/x", "not a uri" })
		{
			var rig = Make(channelUri: uri);
			var r = Send(rig, Delivery());
			Check.Equal($"'{uri}': InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
			Check.Equal($"'{uri}': nothing sent", 0, rig.Http.Requests.Count);
		}
	}

	private static void Wns_ErrorTextNeverHoldsChannelUri()
	{
		foreach (var status in new[] { 400, 401, 403, 404, 406, 410, 413, 500 })
		{
			var rig = Make();
			for (var i = 0; i < 2; i++) rig.Http.Responses.Enqueue(Resp(status, "oops " + Channel + " SECRETBODY"));
			var r = Send(rig, Delivery());
			var text = r.ErrorCode + "|" + r.ErrorMessage + "|" + r.ProviderMessageId;
			Check.That($"{status}: no channel uri or raw body in the result", !text.Contains("SECRETchannelTOKEN123") && !text.Contains("SECRETBODY"));
		}
	}

	private static Dictionary<string, string> Form(PushHttpRequest req) =>
		Encoding.UTF8.GetString(req.Body!).Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

	private static void EntraTokenSource_PostsFormAndCaches()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"t\",\"expires_in\":3600}"));
		var source = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), http);
		var first = source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		var second = source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("both calls return the token", first == "t" && second == "t");
		Check.Equal("second call reused the cache: one request", 1, http.Requests.Count);
		var req = http.Requests.Single();
		Check.Equal("token endpoint", $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token", req.Uri.ToString());
		Check.Equal("client push.oauth", PushHttpClients.OAuth, req.Client);
		Check.Equal("POST", HttpMethod.Post, req.Method);
		Check.Equal("form content type", "application/x-www-form-urlencoded", req.ContentType);
		var form = Form(req);
		Check.Equal("grant_type", "client_credentials", form["grant_type"]);
		Check.Equal("client_id", "client-1", form["client_id"]);
		Check.Equal("client_secret", "S3CRET-value", form["client_secret"]);
		Check.Equal("scope", "https://wns.windows.com/.default", form["scope"]);

		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"t2\",\"expires_in\":3600}"));
		var forced = source.GetTokenAsync(true, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("forceRefresh fetches a new token", forced == "t2" && http.Requests.Count == 2);

		var shortLived = new Transport();
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"a\",\"expires_in\":200}"));
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"b\",\"expires_in\":200}"));
		var s2 = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), shortLived);
		s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		var again = s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("a token valid for less than 300 s is not cached", again == "b" && shortLived.Requests.Count == 2);
	}

	private static void EntraTokenSource_Non200_ThrowsWithoutBody()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(401, "{\"error\":\"invalid_client\",\"detail\":\"SECRETBODY S3CRET-value\"}"));
		var source = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), http);
		try
		{
			source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
			Check.That("non-200 throws", false);
		}
		catch (InvalidOperationException ex)
		{
			Check.Equal("fixed text, no body", "WNS access token request failed (HTTP 401).", ex.Message);
		}

		var unconfigured = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(new WindowsPushOptions()), new Transport());
		Check.Throws<InvalidOperationException>("unconfigured source throws",
			() => unconfigured.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
	}

	private static void Wns_TokenSourceFailure_IsRetryableAuthToken()
	{
		foreach (var failure in new Exception[]
		{
			new InvalidOperationException("WNS access token request failed (HTTP 401). S3CRET-value"),
			new HttpRequestException("No such host S3CRET-value"),
		})
		{
			var rig = Make();
			rig.Tokens.Fail = failure;
			var r = Send(rig, Delivery());
			var name = failure.GetType().Name;
			Check.Equal($"{name}: RetryableFailure", ChannelOutcome.RetryableFailure, r.Outcome);
			Check.Equal($"{name}: code AUTH_TOKEN", "AUTH_TOKEN", r.ErrorCode);
			Check.Equal($"{name}: fixed text", "Could not get a WNS access token.", r.ErrorMessage);
			Check.Equal($"{name}: nothing sent", 0, rig.Http.Requests.Count);
		}
	}

	private static void EntraTokenSource_CredentialChange_FetchesNewToken()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"old\",\"expires_in\":3600}"));
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"new\",\"expires_in\":3600}"));
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"newer\",\"expires_in\":3600}"));
		var options = Opts();
		var source = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(options), http);
		Check.Equal("first token", "old", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());

		// The monitor hands out the same options object; a rotated secret in it is what a reload looks like.
		options.ClientSecret = "ROTATED-secret";
		Check.Equal("a rotated secret gets a new token at once", "new", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("the new request carries the new secret", "ROTATED-secret", Form(http.Requests[1])["client_secret"]);
		Check.Equal("and the new token is cached", "new", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("two token requests", 2, http.Requests.Count);

		options.ClientId = "client-2";
		Check.Equal("a new client id gets a new token", "newer", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("three token requests", 3, http.Requests.Count);
	}

	private static void EntraTokenSource_ExpiresInAsString()
	{
		var http = new Transport();
		http.Responses.Enqueue(Resp(200, "{\"access_token\":\"a\",\"expires_in\":\"3600\"}"));
		var source = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), http);
		source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("expires_in \"3600\": cached", "a", source.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
		Check.Equal("expires_in \"3600\": one request", 1, http.Requests.Count);

		var shortLived = new Transport();
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"x\",\"expires_in\":\"200\"}"));
		shortLived.Responses.Enqueue(Resp(200, "{\"access_token\":\"y\",\"expires_in\":\"200\"}"));
		var s2 = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), shortLived);
		s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("expires_in \"200\" is read: not cached", "y", s2.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());

		var array = new Transport();
		array.Responses.Enqueue(Resp(200, "[1]"));
		var s3 = new EntraWnsTokenSource(new Monitor<WindowsPushOptions>(Opts()), array);
		Check.Throws<InvalidOperationException>("a non-object token response throws the fixed error",
			() => s3.GetTokenAsync(false, CancellationToken.None).GetAwaiter().GetResult());
	}
}
