using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.WhatsApp.Extensions;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using SpicAPI.Controllers;

namespace SPIC.RegressionHarness;

/// <summary>SPIC.WhatsApp: no real WhatsApp calls, a fake HttpMessageHandler stands in for Meta.</summary>
internal static class WhatsAppTests
{
	private const string Secret = "test-app-secret";

	public static void Run()
	{
		Console.WriteLine("WhatsApp integration");
		Verification();
		Incoming();
		Signature();
		Sending();
		DevelopmentSendingGuard();
		Wiring();
		WhatsAppService_ConnectionError_SetsNotAttempted();
		WhatsAppService_Timeout_DoesNotSetNotAttempted();
		ConnectionError_WithConnectionRefused_IsNotAttempted();
		ConnectionError_WithoutSocketRefusal_StaysAmbiguous();
	}

	private static WhatsAppMessageResponse SendHi(FakeMeta meta, CancellationToken ct = default) =>
		Sender(Configured(), meta).SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }, ct).GetAwaiter().GetResult();

	private static void WhatsAppService_ConnectionError_SetsNotAttempted()
	{
		foreach (var e in new[] { HttpRequestError.NameResolutionError, HttpRequestError.SecureConnectionError })
		{
			var r = SendHi(new FakeMeta(throws: new HttpRequestException(e, "boom")));
			Check.That($"{e}: failed result with NotAttempted set", !r.Success && r.NotAttempted);
		}
		foreach (var e in new[] { HttpRequestError.Unknown, HttpRequestError.ResponseEnded, HttpRequestError.InvalidResponse, HttpRequestError.ProxyTunnelError })
		{
			var r = SendHi(new FakeMeta(throws: new HttpRequestException(e, "boom")));
			Check.That($"{e}: failed but NotAttempted stays false", !r.Success && !r.NotAttempted);
		}
		Check.That("an HttpRequestException without an error value is not NotAttempted", !SendHi(new FakeMeta(throws: new HttpRequestException("boom"))).NotAttempted);
		Check.That("a successful send and a Meta rejection are not NotAttempted",
			!SendHi(new FakeMeta(HttpStatusCode.OK, """{"messages":[{"id":"w"}]}""")).NotAttempted
			&& !SendHi(new FakeMeta(HttpStatusCode.BadRequest, """{"error":{"message":"x","code":131030}}""")).NotAttempted
			&& !SendHi(new FakeMeta(HttpStatusCode.InternalServerError, "{}")).NotAttempted);
		Check.That("the default response is not NotAttempted", !new WhatsAppMessageResponse().NotAttempted && !WhatsAppMessageResponse.Fail("x").NotAttempted);
	}

	private static Exception Refused() => new IOException("w", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

	private static void ConnectionError_WithConnectionRefused_IsNotAttempted()
	{
		var r = SendHi(new FakeMeta(throws: new HttpRequestException(HttpRequestError.ConnectionError, "boom", Refused())));
		Check.That("ConnectionError with ConnectionRefused: NotAttempted", !r.Success && r.NotAttempted);
	}

	private static void ConnectionError_WithoutSocketRefusal_StaysAmbiguous()
	{
		var inners = new Exception?[]
		{
			null, new IOException("reset"), new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset),
			new IOException("w", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)),
		};
		foreach (var inner in inners)
		{
			var r = SendHi(new FakeMeta(throws: new HttpRequestException(HttpRequestError.ConnectionError, "boom", inner)));
			Check.That($"ConnectionError ({inner?.GetType().Name ?? "no inner"}) stays not-NotAttempted", !r.Success && !r.NotAttempted);
		}
	}

	private static void WhatsAppService_Timeout_DoesNotSetNotAttempted()
	{
		var timeout = SendHi(new FakeMeta(throws: new TaskCanceledException()));
		Check.That("timeout is a failure and not NotAttempted", !timeout.Success && !timeout.NotAttempted && (timeout.ErrorMessage ?? "").Contains("timed out"));
		var inner = SendHi(new FakeMeta(throws: new HttpRequestException(HttpRequestError.ConnectionError, "x", new TaskCanceledException(null, Refused()))));
		Check.That("a refused connection stays NotAttempted when nested deeper in the chain", inner.NotAttempted);
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		Exception? thrown = null;
		try { SendHi(new FakeMeta(throws: new TaskCanceledException()), cts.Token); } catch (Exception ex) { thrown = ex; }
		Check.That("a cancelled caller is not turned into a NotAttempted result", thrown is OperationCanceledException);
	}

	private static IOptionsMonitor<WhatsAppOptions> Opts(WhatsAppOptions o) => new FixedOptions(o);

	private static WhatsAppWebhookService Webhook(WhatsAppOptions o, RecordingHandler? h = null) =>
		new(Opts(o), h ?? new RecordingHandler(), NullLogger<WhatsAppWebhookService>.Instance);

	private static WhatsAppOptions Configured() => new()
	{
		AccessToken = "SECRET-TOKEN", PhoneNumberId = "123", ApiVersion = "v99.0", WebhookVerifyToken = "verify-me"
	};

	private static void Verification()
	{
		var svc = Webhook(Configured());
		var ok = svc.Verify("subscribe", "verify-me", "CHALLENGE");
		Check.That("GET verify: valid token returns the challenge", ok.Success && ok.Challenge == "CHALLENGE");
		Check.That("GET verify: wrong token is refused", !svc.Verify("subscribe", "nope", "C").Success);
		Check.That("GET verify: wrong mode is refused", !svc.Verify("unsubscribe", "verify-me", "C").Success);
		Check.That("GET verify: missing challenge is refused", !svc.Verify("subscribe", "verify-me", "").Success);
		Check.That("GET verify: unconfigured token never verifies", !Webhook(new WhatsAppOptions()).Verify("subscribe", "", "C").Success);

		var controller = new WhatsAppWebhookController(svc, NullLogger<WhatsAppWebhookController>.Instance);
		var good = controller.VerifyWebhook("subscribe", "verify-me", "CH") as ContentResult;
		Check.That("Controller GET: 200 text/plain challenge", good?.Content == "CH" && good.ContentType == "text/plain");
		Check.That("Controller GET: bad token is 401", controller.VerifyWebhook("subscribe", "bad", "CH") is UnauthorizedResult);
	}

	private const string TextPayload = """
	{"object":"whatsapp_business_account","entry":[{"id":"1","changes":[{"field":"messages","value":{"messages":[
	 {"from":"919876543210","id":"wamid.A","timestamp":"1700000000","type":"text","text":{"body":"Hello SPIC"}}]}}]}]}
	""";

	private static void Incoming()
	{
		var rec = new RecordingHandler();
		var svc = Webhook(Configured(), rec);

		var r = svc.ProcessAsync(TextPayload, null).GetAwaiter().GetResult();
		var m = r.Messages.FirstOrDefault();
		Check.That("POST: text message is parsed",
			r.Outcome == WhatsAppWebhookOutcome.Processed && m != null && m.From == "919876543210"
			&& m.MessageId == "wamid.A" && m.MessageType == "text" && m.TextBody == "Hello SPIC"
			&& m.Timestamp == DateTimeOffset.FromUnixTimeSeconds(1700000000) && m.IsSupported);
		Check.Equal("POST: handler receives the message once", 1, rec.Messages.Count);

		var again = svc.ProcessAsync(TextPayload, null).GetAwaiter().GetResult();
		Check.That("POST: duplicate message id is skipped", again.Messages.Count == 0 && again.DuplicatesSkipped == 1 && rec.Messages.Count == 1);

		const string statuses = """
		{"entry":[{"changes":[{"value":{"statuses":[
		 {"id":"wamid.S","status":"delivered","timestamp":"1700000001","recipient_id":"919876543210"},
		 {"id":"wamid.S","status":"read","timestamp":"1700000002","recipient_id":"919876543210"},
		 {"id":"wamid.F","status":"failed","timestamp":"1700000003","recipient_id":"1","errors":[{"code":131026,"title":"Undeliverable"}]}]}}]}]}
		""";
		var s = svc.ProcessAsync(statuses, null).GetAwaiter().GetResult();
		Check.That("POST: delivered, read and failed statuses are parsed",
			s.Statuses.Count == 3 && s.Statuses[0].State == WhatsAppDeliveryState.Delivered
			&& s.Statuses[1].State == WhatsAppDeliveryState.Read
			&& s.Statuses[2].State == WhatsAppDeliveryState.Failed && s.Statuses[2].ErrorCode == 131026);

		const string image = """{"entry":[{"changes":[{"value":{"messages":[{"from":"1","id":"wamid.I","type":"image"}]}}]}]}""";
		var rec2 = new RecordingHandler();
		var u = Webhook(Configured(), rec2).ProcessAsync(image, null).GetAwaiter().GetResult();
		Check.That("POST: unsupported type is acknowledged without crashing",
			u.Accepted && u.Messages.Count == 1 && !u.Messages[0].IsSupported && rec2.Messages.Count == 0);

		Check.That("POST: malformed JSON is reported", Webhook(Configured()).ProcessAsync("{not json", null).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.MalformedPayload);
		Check.That("POST: empty body is accepted", Webhook(Configured()).ProcessAsync("", null).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.EmptyPayload);
		Check.That("POST: payload without messages is accepted", Webhook(Configured()).ProcessAsync("""{"entry":[{"changes":[{"value":{}}]}]}""", null).GetAwaiter().GetResult().Accepted);
	}

	private static void Signature()
	{
		var o = Configured();
		o.AppSecret = Secret;
		var svc = Webhook(o);
		var good = "sha256=" + WhatsAppWebhookService.ComputeSignature(TextPayload, Secret);

		Check.That("Signature: valid HMAC is accepted", svc.ProcessAsync(TextPayload, good).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.Processed);
		Check.That("Signature: wrong HMAC is rejected", Webhook(o).ProcessAsync(TextPayload, "sha256=" + new string('0', 64)).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.InvalidSignature);
		Check.That("Signature: missing header is rejected", Webhook(o).ProcessAsync(TextPayload, null).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.InvalidSignature);
		Check.That("Signature: tampered body is rejected", Webhook(o).ProcessAsync(TextPayload + " ", good).GetAwaiter().GetResult().Outcome == WhatsAppWebhookOutcome.InvalidSignature);

		var controller = new WhatsAppWebhookController(Webhook(o), NullLogger<WhatsAppWebhookController>.Instance)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
		};
		controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(TextPayload));
		controller.Request.Headers["X-Hub-Signature-256"] = "sha256=" + new string('a', 64);
		Check.That("Controller POST: invalid signature is 401", controller.ReceiveWebhook(default).GetAwaiter().GetResult() is UnauthorizedResult);

		controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(TextPayload));
		controller.Request.Headers["X-Hub-Signature-256"] = good;
		Check.That("Controller POST: valid signature is 200", controller.ReceiveWebhook(default).GetAwaiter().GetResult() is OkResult);

		controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{bad"));
		controller.Request.Headers["X-Hub-Signature-256"] = "sha256=" + WhatsAppWebhookService.ComputeSignature("{bad", Secret);
		Check.That("Controller POST: malformed body is 400", controller.ReceiveWebhook(default).GetAwaiter().GetResult() is BadRequestResult);
	}

	private static WhatsAppService Sender(WhatsAppOptions o, FakeMeta meta) =>
		new(new FakeFactory(meta), Opts(o), NullLogger<WhatsAppService>.Instance);

	private static void Sending()
	{
		var meta = new FakeMeta(HttpStatusCode.OK, """{"messages":[{"id":"wamid.OUT"}]}""");
		var sender = Sender(Configured(), meta);
		var text = sender.SendTextAsync(new WhatsAppTextMessageRequest { To = "98765 43210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Send text: success returns the Meta message id", text.Success && text.MessageId == "wamid.OUT");
		Check.That("Send text: posts to {base}/{version}/{phoneId}/messages",
			meta.LastUri?.ToString() == "https://graph.facebook.com/v99.0/123/messages");
		Check.That("Send text: bearer token sent, number normalised to 91...",
			meta.LastAuth == "Bearer SECRET-TOKEN" && meta.LastBody!.Contains("\"to\":\"919876543210\"") && meta.LastBody.Contains("\"type\":\"text\""));

		var tpl = sender.SendTemplateAsync(new WhatsAppTemplateMessageRequest
		{
			To = "+91 98765-43210", TemplateName = "order_update", LanguageCode = "en", BodyParameters = { "A", "B" }
		}).GetAwaiter().GetResult();
		Check.That("Send template: success with name, language and parameters",
			tpl.Success && meta.LastBody!.Contains("\"name\":\"order_update\"") && meta.LastBody.Contains("\"code\":\"en\"")
			&& meta.LastBody.Contains("\"text\":\"A\"") && meta.LastBody.Contains("\"text\":\"B\""));

		var failMeta = new FakeMeta(HttpStatusCode.BadRequest,
			"""{"error":{"message":"Recipient not in allowed list","code":131030,"fbtrace_id":"TRACE1"}}""");
		var fail = Sender(Configured(), failMeta).SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Meta failure: error code, message and trace are returned",
			!fail.Success && fail.HttpStatusCode == 400 && fail.ErrorCode == 131030 && fail.TraceId == "TRACE1"
			&& fail.ErrorMessage == "Recipient not in allowed list");
		Check.That("Meta failure: response never contains the access token", !(fail.ErrorMessage ?? "").Contains("SECRET-TOKEN"));

		var down = Sender(Configured(), new FakeMeta(throws: new HttpRequestException("boom")))
			.SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Network error: reported as a failed result", !down.Success);
		var timeout = Sender(Configured(), new FakeMeta(throws: new TaskCanceledException()))
			.SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Timeout: reported as a failed result", !timeout.Success && (timeout.ErrorMessage ?? "").Contains("timed out"));

		var untouched = new FakeMeta(HttpStatusCode.OK, "{}");
		var noCfg = Sender(new WhatsAppOptions(), untouched).SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Missing configuration: clear failure and no HTTP call", !noCfg.Success && untouched.Calls == 0 && (noCfg.ErrorMessage ?? "").Contains("not configured"));

		var badNumber = sender.SendTextAsync(new WhatsAppTextMessageRequest { To = "abc", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Invalid recipient number is rejected before sending", !badNumber.Success);
	}

	// Development/non-Production outbound safeguard (WhatsAppService.ValidateOutboundEnvironmentAndRecipient) -
	// confirmed root cause of "WhatsApp messages not sending" for real bookings tested on localhost: this
	// gate runs BEFORE any HTTP call to Meta, so FakeMeta.Calls stays 0 whenever it blocks.
	private static void DevelopmentSendingGuard()
	{
		var baseOptions = Configured();

		var devBlocked = new FakeMeta(HttpStatusCode.OK, "{}");
		var blockedResult = Sender(new WhatsAppOptions
		{
			AccessToken = baseOptions.AccessToken, PhoneNumberId = baseOptions.PhoneNumberId, ApiVersion = baseOptions.ApiVersion,
			EnvironmentName = "Development", AllowSendingInNonProduction = false
		}, devBlocked).SendTextAsync(new WhatsAppTextMessageRequest { To = "917530015558", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Development with AllowSendingInNonProduction=false: blocked before any Meta call",
			!blockedResult.Success && devBlocked.Calls == 0 && (blockedResult.ErrorMessage ?? "").Contains("disabled in Development"));

		var allowlisted = new WhatsAppOptions
		{
			AccessToken = baseOptions.AccessToken, PhoneNumberId = baseOptions.PhoneNumberId, ApiVersion = baseOptions.ApiVersion,
			EnvironmentName = "Development", AllowSendingInNonProduction = true, AllowedTestRecipients = { "917530015558" }
		};

		var devAllowed = new FakeMeta(HttpStatusCode.OK, """{"messages":[{"id":"wamid.DEV"}]}""");
		var allowedResult = Sender(allowlisted, devAllowed).SendTextAsync(new WhatsAppTextMessageRequest { To = "917530015558", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Development with the recipient in AllowedTestRecipients: the Meta call actually happens",
			allowedResult.Success && devAllowed.Calls == 1);

		var devRejected = new FakeMeta(HttpStatusCode.OK, "{}");
		var rejectedResult = Sender(allowlisted, devRejected).SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Development with a recipient NOT in AllowedTestRecipients: still blocked, never reaches Meta",
			!rejectedResult.Success && devRejected.Calls == 0 && (rejectedResult.ErrorMessage ?? "").Contains("not in AllowedTestRecipients"));

		var prodMeta = new FakeMeta(HttpStatusCode.OK, """{"messages":[{"id":"wamid.PROD"}]}""");
		var prodResult = Sender(new WhatsAppOptions
		{
			AccessToken = baseOptions.AccessToken, PhoneNumberId = baseOptions.PhoneNumberId, ApiVersion = baseOptions.ApiVersion,
			EnvironmentName = "Production", AllowSendingInNonProduction = false
		}, prodMeta).SendTextAsync(new WhatsAppTextMessageRequest { To = "9876543210", Body = "Hi" }).GetAwaiter().GetResult();
		Check.That("Production always sends regardless of AllowSendingInNonProduction", prodResult.Success && prodMeta.Calls == 1);
	}

	private static void Wiring()
	{
		var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["WhatsApp:ApiVersion"] = "v21.0", ["WhatsApp:WebhookVerifyToken"] = "t"
		}).Build();
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddWhatsAppIntegration(config);
		using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
		using var scope = sp.CreateScope();
		Check.That("DI: webhook and sender services resolve",
			scope.ServiceProvider.GetService<IWhatsAppWebhookService>() != null && scope.ServiceProvider.GetService<IWhatsAppService>() != null);
		Check.That("DI: options bind from the WhatsApp section", scope.ServiceProvider.GetRequiredService<IOptions<WhatsAppOptions>>().Value.ApiVersion == "v21.0");

		var type = typeof(WhatsAppWebhookController);
		var route = type.GetCustomAttribute<RouteAttribute>()?.Template;
		Check.Equal("Route: api/whatsapp/webhook preserved", "api/whatsapp/webhook", route ?? "");
		Check.That("Route: GET verify and POST receive both exist",
			type.GetMethod("VerifyWebhook")?.GetCustomAttribute<HttpGetAttribute>() != null
			&& type.GetMethod("ReceiveWebhook")?.GetCustomAttribute<HttpPostAttribute>() != null);
	}

	// ---- test doubles ------------------------------------------------------------------------

	private sealed class FixedOptions(WhatsAppOptions v) : IOptionsMonitor<WhatsAppOptions>
	{
		public WhatsAppOptions CurrentValue => v;
		public WhatsAppOptions Get(string? name) => v;
		public IDisposable? OnChange(Action<WhatsAppOptions, string?> listener) => null;
	}

	private sealed class RecordingHandler : IWhatsAppEventHandler
	{
		public List<WhatsAppIncomingMessage> Messages { get; } = new();
		public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken ct) { Messages.Add(message); return Task.CompletedTask; }
		public Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken ct) => Task.CompletedTask;
	}

	private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private sealed class FakeMeta : HttpMessageHandler
	{
		private readonly HttpStatusCode _status;
		private readonly string _body;
		private readonly Exception? _throws;
		public Uri? LastUri; public string? LastAuth; public string? LastBody; public int Calls;

		public FakeMeta(HttpStatusCode status = HttpStatusCode.OK, string body = "{}", Exception? throws = null)
		{ _status = status; _body = body; _throws = throws; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			Calls++;
			LastUri = request.RequestUri;
			LastAuth = request.Headers.Authorization?.ToString();
			LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
			if (_throws != null) throw _throws;
			return new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") };
		}
	}
}
