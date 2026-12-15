using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Ifms.Automation.Alerts;
using SPIC.Ifms.Automation.Options;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 11 of plan 4: the IFMS automation's push hook behind its own switch (<c>Notifications:Modules:Ifms</c>, read from the
/// automation's own configuration). The real <see cref="PushAlertSink"/> (compiled in as linked source) runs over a stub
/// <see cref="HttpMessageHandler"/>: nothing opens a network connection. Switch OFF must be today's request to the old notify
/// endpoint; switch ON must be one post to the notification service's outside door with the same title and body.
/// </summary>
internal static class ModuleMoveIfmsTests
{
	private const string Base = "https://api.example.test";
	private const string AutomationKey = "automation-key-for-test";
	private const string NotifyKey = "SECRET-NOTIFY-KEY-for-test";

	public static void Run()
	{
		Console.WriteLine("Module move: IFMS push hook");

		Ifms_SwitchOff_PostsToNotifyAsToday();
		Ifms_SwitchOff_IgnoresTheNotificationKey();
		Ifms_SwitchOn_PostsToOutsideDoor();
		Ifms_SwitchOn_SameTitleAndBodyAsTheOldRequest();
		Ifms_SwitchOn_NoKey_SendsNothing();
		Ifms_SwitchOn_Http500_DoesNotThrow();
		Ifms_SwitchOn_ConnectionFailure_DoesNotThrow_KeyNotLogged();
		Ifms_SwitchOn_SourceKeyStablePerEvent();
		Ifms_SwitchOn_PushDisabled_SendsNothing();
		Ifms_SwitchFlip_TakesEffectWithoutRestartOfTheSink();
	}

	// ---- fakes ------------------------------------------------------------------------------------

	private sealed record Seen(HttpMethod Method, string Url, Dictionary<string, string> Headers, string Body);

	private sealed class Handler(Func<HttpResponseMessage>? respond = null, Exception? throws = null) : HttpMessageHandler
	{
		public List<Seen> Calls { get; } = new();

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
			var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			Calls.Add(new Seen(request.Method, request.RequestUri!.ToString(), headers, body));
			if (throws != null) throw throws;
			return respond?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.OK);
		}
	}

	private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private sealed class CapturingLog : ILogger<PushAlertSink>
	{
		public List<(LogLevel Level, string Text)> Lines { get; } = new();
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Lines.Add((logLevel, formatter(state, exception) + (exception == null ? "" : " | " + exception)));
		public string All => string.Join("\n", Lines.Select(l => l.Text));
	}

	private sealed class Clock(DateTimeOffset now) : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = now;
		public override DateTimeOffset GetUtcNow() => Now;
	}

	private sealed class Rig
	{
		public Handler Handler { get; }
		public CapturingLog Log { get; } = new();
		public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 14, 10, 30, 15, TimeSpan.Zero));
		public Dictionary<string, string?> Config { get; } = new();
		public PushAlertSink Sink { get; }

		public Rig(bool switchOn, string notificationKey = NotifyKey, bool pushEnabled = true, Handler? handler = null)
		{
			Handler = handler ?? new Handler();
			var options = new AlertOptions
			{
				Push = new PushAlertOptions { Enabled = pushEnabled, ApiBaseUrl = Base + "/", ApiKey = AutomationKey, NotificationKey = notificationKey },
			};
			Config["Notifications:Modules:Ifms"] = switchOn ? "true" : "false";
			IConfiguration configuration = new ConfigurationBuilder().Add(new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = Config }).Build();
			Sink = new PushAlertSink(new Factory(Handler), Options.Create(options), configuration, Log, Clock);
			Configuration = configuration;
		}

		public IConfiguration Configuration { get; }
	}

	private static RunSummary Summary(int runId = 41, IfmsRunStatus status = IfmsRunStatus.PartiallySucceeded) => new()
	{
		RunId = runId,
		ReportDate = new DateTime(2026, 12, 13),
		StartedAtLocal = new DateTime(2026, 12, 14, 4, 5, 0),
		CompletedAtLocal = new DateTime(2026, 12, 14, 4, 20, 0),
		Status = status,
		Attempt = 1,
		SitePortalReachable = true,
		LoginSucceeded = true,
		AccountsTotal = 2,
		AccountsSucceeded = 2,
		Reports =
		{
			new ReportSummary { JobKey = "a", Title = "Stock", CategoryId = "c", Status = IfmsRunStatus.Succeeded, RowsInserted = 5, RowsUpdated = 1 },
			new ReportSummary { JobKey = "b", Title = "Sales", CategoryId = "c", Status = IfmsRunStatus.Failed, ErrorMessage = "no rows" },
		},
	};

	private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement.Clone();

	// ---- switch OFF -------------------------------------------------------------------------------

	private static void Ifms_SwitchOff_PostsToNotifyAsToday()
	{
		var rig = new Rig(switchOn: false);
		rig.Sink.SendNoticeAsync("Relay quiet", "Plug the phone in.", urgent: true, CancellationToken.None).GetAwaiter().GetResult();
		rig.Sink.NotifyCaptchaWaitingAsync(7, 2, new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc), CancellationToken.None).GetAwaiter().GetResult();
		rig.Sink.SendRunSummaryAsync(Summary(), CancellationToken.None).GetAwaiter().GetResult();

		Check.Equal("off: three posts", 3, rig.Handler.Calls.Count);
		var notice = rig.Handler.Calls[0];
		Check.Equal("off: notice goes to the old notify endpoint", Base + "/api/IfmsAutomation/notify", notice.Url);
		Check.Equal("off: POST", HttpMethod.Post, notice.Method);
		Check.Equal("off: X-Automation-Key header as today", AutomationKey, notice.Headers.GetValueOrDefault("X-Automation-Key") ?? "");
		Check.That("off: no X-Notify-Key header", !notice.Headers.ContainsKey("X-Notify-Key"));
		Check.Equal("off: notice body is exactly today's", "{\"kind\":\"Notice\",\"title\":\"Relay quiet\",\"body\":\"Plug the phone in.\",\"urgent\":true}", notice.Body);

		var captcha = rig.Handler.Calls[1];
		Check.Equal("off: captcha body is exactly today's",
			"{\"kind\":\"CaptchaWaiting\",\"challengeRequestId\":7,\"round\":2,\"expiresAtUtc\":\"2026-12-14T11:00:00Z\",\"title\":\"IFMS needs the CAPTCHA\","
			+ "\"body\":\"That code arrived too late — here is a fresh CAPTCHA. Please type it now.\",\"urgent\":true}",
			Regex(captcha.Body));

		var run = rig.Handler.Calls[2];
		Check.Equal("off: run summary body is exactly today's",
			"{\"kind\":\"RunSummary\",\"runId\":41,\"reportDate\":\"2026-12-13\",\"status\":\"PartiallySucceeded\",\"title\":\"IFMS import needs attention\","
			+ "\"body\":\"IFMS 13-Dec: 1 of 2 reports imported, 1 failed.\",\"action\":\"Download and upload these manually: Sales\",\"reportsSucceeded\":1,"
			+ "\"reportsTotal\":2,\"rowsInserted\":5,\"rowsUpdated\":1,\"failed\":[{\"jobKey\":\"b\",\"title\":\"Sales\",\"errorMessage\":\"no rows\"}]}",
			Regex(run.Body));
		Check.That("off: nothing logged", rig.Log.Lines.Count == 0);
	}

	/// <summary>The serializer escapes the em dash as —; compare on the decoded text.</summary>
	private static string Regex(string body) => System.Text.RegularExpressions.Regex.Unescape(body);

	private static void Ifms_SwitchOff_IgnoresTheNotificationKey()
	{
		var withKey = new Rig(switchOn: false, notificationKey: NotifyKey);
		var noKey = new Rig(switchOn: false, notificationKey: "");
		withKey.Sink.SendNoticeAsync("T", "B", false, CancellationToken.None).GetAwaiter().GetResult();
		noKey.Sink.SendNoticeAsync("T", "B", false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("off: same request with or without a notification key", noKey.Handler.Calls.Single().Body, withKey.Handler.Calls.Single().Body);
		Check.Equal("off: same url", noKey.Handler.Calls.Single().Url, withKey.Handler.Calls.Single().Url);
		Check.That("off: a missing notification key is not a warning", noKey.Log.Lines.Count == 0);
	}

	// ---- switch ON --------------------------------------------------------------------------------

	private static void Ifms_SwitchOn_PostsToOutsideDoor()
	{
		var rig = new Rig(switchOn: true);
		rig.Sink.SendNoticeAsync("Relay quiet", "Plug the phone in.", urgent: true, CancellationToken.None).GetAwaiter().GetResult();

		var call = rig.Handler.Calls.Single();
		Check.Equal("on: url is the outside door", Base + "/api/notifications/send", call.Url);
		Check.Equal("on: POST", HttpMethod.Post, call.Method);
		Check.Equal("on: X-Notify-Key carries the notification key", NotifyKey, call.Headers.GetValueOrDefault("X-Notify-Key") ?? "");
		Check.That("on: the old automation key is not sent to the door", !call.Headers.ContainsKey("X-Automation-Key"));

		var json = Json(call.Body);
		Check.Equal("on: toMyAudience", true, json.GetProperty("toMyAudience").GetBoolean());
		var channels = json.GetProperty("channels").EnumerateArray().Select(c => c.GetString()).ToList();
		Check.That("on: the four push channels and no others", channels.Count == 4 && new[] { "Fcm", "Apns", "WebPush", "Windows" }.All(channels.Contains));
		Check.Equal("on: route is the IFMS automation page", "/IfmsAutoImport", json.GetProperty("route").GetString());
		Check.Equal("on: title", "Relay quiet", json.GetProperty("title").GetString());
		Check.Equal("on: body", "Plug the phone in.", json.GetProperty("body").GetString());
		Check.That("on: no recipients in the body", !json.TryGetProperty("emailAddresses", out _) && !json.TryGetProperty("userIds", out _) && !json.TryGetProperty("phoneNumbers", out _));
		Check.That("on: the key is not in the body", !call.Body.Contains(NotifyKey));
		Check.That("on: nothing logged", rig.Log.Lines.Count == 0);
	}

	private static void Ifms_SwitchOn_SameTitleAndBodyAsTheOldRequest()
	{
		void Compare(string what, Action<PushAlertSink> send)
		{
			var off = new Rig(switchOn: false);
			var on = new Rig(switchOn: true);
			send(off.Sink); send(on.Sink);
			var old = Json(off.Handler.Calls.Single().Body);
			var door = Json(on.Handler.Calls.Single().Body);
			Check.Equal(what + ": title equals the old request's", old.GetProperty("title").GetString(), door.GetProperty("title").GetString());
			Check.Equal(what + ": body equals the old request's", old.GetProperty("body").GetString(), door.GetProperty("body").GetString());
		}

		Compare("summary failed", s => s.SendRunSummaryAsync(Summary(), CancellationToken.None).GetAwaiter().GetResult());
		Compare("summary ok", s => s.SendRunSummaryAsync(Summary(status: IfmsRunStatus.Succeeded), CancellationToken.None).GetAwaiter().GetResult());
		Compare("notice", s => s.SendNoticeAsync("Relay quiet", "Plug the phone in.", false, CancellationToken.None).GetAwaiter().GetResult());
		Compare("captcha round 1", s => s.NotifyCaptchaWaitingAsync(3, 1, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult());
		Compare("captcha round 2", s => s.NotifyCaptchaWaitingAsync(3, 2, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult());
	}

	private static void Ifms_SwitchOn_NoKey_SendsNothing()
	{
		foreach (var blank in new[] { "", "   " })
		{
			var rig = new Rig(switchOn: true, notificationKey: blank);
			rig.Sink.SendRunSummaryAsync(Summary(), CancellationToken.None).GetAwaiter().GetResult();
			rig.Sink.NotifyCaptchaWaitingAsync(1, 1, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult();
			Check.Equal($"on, key '{blank}': no request at all", 0, rig.Handler.Calls.Count);
			Check.Equal($"on, key '{blank}': one warning per send", 2, rig.Log.Lines.Count(l => l.Level == LogLevel.Warning));
			Check.That($"on, key '{blank}': the warning names the setting", rig.Log.All.Contains("Alerts:Push:NotificationKey"));
		}
	}

	private static void Ifms_SwitchOn_Http500_DoesNotThrow()
	{
		var rig = new Rig(switchOn: true, handler: new Handler(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
		var ex = Record.Exception(() => rig.Sink.SendNoticeAsync("T", "B", true, CancellationToken.None).GetAwaiter().GetResult());
		Check.That("on, 500: does not throw", ex == null);
		Check.Equal("on, 500: one request, no retry", 1, rig.Handler.Calls.Count);
		Check.That("on, 500: a warning with the status", rig.Log.Lines.Any(l => l.Level == LogLevel.Warning && l.Text.Contains("500")));
		Check.That("on, 500: the key is not logged", !rig.Log.All.Contains(NotifyKey));

		var denied = new Rig(switchOn: true, handler: new Handler(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
		var ex2 = Record.Exception(() => denied.Sink.SendNoticeAsync("T", "B", true, CancellationToken.None).GetAwaiter().GetResult());
		Check.That("on, 401: does not throw", ex2 == null);
	}

	private static void Ifms_SwitchOn_ConnectionFailure_DoesNotThrow_KeyNotLogged()
	{
		var rig = new Rig(switchOn: true, handler: new Handler(throws: new HttpRequestException("connection refused")));
		var ex = Record.Exception(() => rig.Sink.NotifyCaptchaWaitingAsync(1, 1, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult());
		Check.That("on, connection failure: does not throw", ex == null);
		Check.That("on, connection failure: logged as an error", rig.Log.Lines.Any(l => l.Level == LogLevel.Error));
		Check.That("on, connection failure: the key is not logged", !rig.Log.All.Contains(NotifyKey));
	}

	private static void Ifms_SwitchOn_SourceKeyStablePerEvent()
	{
		string KeyOf(Rig r) => Json(r.Handler.Calls.Last().Body).GetProperty("sourceKey").GetString()!;

		var rig = new Rig(switchOn: true);
		rig.Sink.SendRunSummaryAsync(Summary(runId: 41), CancellationToken.None).GetAwaiter().GetResult();
		var run41 = KeyOf(rig);
		rig.Sink.SendRunSummaryAsync(Summary(runId: 41, status: IfmsRunStatus.Failed), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("summary: the same run id gives the same source key", run41, KeyOf(rig));
		rig.Sink.SendRunSummaryAsync(Summary(runId: 42), CancellationToken.None).GetAwaiter().GetResult();
		Check.That("summary: another run gives another key", run41 != KeyOf(rig));
		Check.That("summary: the key carries the run id", run41.Contains("41"));

		rig.Sink.SendNoticeAsync("Relay quiet", "a", true, CancellationToken.None).GetAwaiter().GetResult();
		var n1 = KeyOf(rig);
		rig.Clock.Now = rig.Clock.Now.AddSeconds(20); // same UTC minute (10:30:15 -> 10:30:35)
		rig.Sink.SendNoticeAsync("Relay quiet", "different words", true, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("notice: same title in the same UTC minute gives the same key", n1, KeyOf(rig));
		rig.Sink.SendNoticeAsync("Another title", "a", true, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("notice: another title gives another key", n1 != KeyOf(rig));
		rig.Clock.Now = rig.Clock.Now.AddMinutes(1);
		rig.Sink.SendNoticeAsync("Relay quiet", "a", true, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("notice: the next minute gives another key", n1 != KeyOf(rig));
		var longTitle = new string('x', 500);
		rig.Sink.SendNoticeAsync(longTitle, "a", true, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("notice: a long title still gives a key the door accepts (200 characters at most)", KeyOf(rig).Length <= 200);

		rig.Sink.NotifyCaptchaWaitingAsync(7, 1, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult();
		var c71 = KeyOf(rig);
		rig.Sink.NotifyCaptchaWaitingAsync(7, 1, DateTime.UtcNow.AddMinutes(3), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("captcha: same challenge and round gives the same key", c71, KeyOf(rig));
		rig.Sink.NotifyCaptchaWaitingAsync(7, 2, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("captcha: another round gives another key", c71 != KeyOf(rig));
		rig.Sink.NotifyCaptchaWaitingAsync(8, 1, DateTime.UtcNow, CancellationToken.None).GetAwaiter().GetResult();
		Check.That("captcha: another challenge gives another key", c71 != KeyOf(rig));
	}

	private static void Ifms_SwitchOn_PushDisabled_SendsNothing()
	{
		var rig = new Rig(switchOn: true, pushEnabled: false);
		Check.That("on, push sink disabled: sink reports disabled", !rig.Sink.Enabled);
		rig.Sink.SendNoticeAsync("T", "B", true, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("on, push sink disabled: no request", 0, rig.Handler.Calls.Count);
	}

	private static void Ifms_SwitchFlip_TakesEffectWithoutRestartOfTheSink()
	{
		var rig = new Rig(switchOn: false);
		rig.Sink.SendNoticeAsync("T", "B", false, CancellationToken.None).GetAwaiter().GetResult();
		rig.Configuration["Notifications:Modules:Ifms"] = "true";
		rig.Sink.SendNoticeAsync("T", "B", false, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("flip: first send went to the old endpoint", Base + "/api/IfmsAutomation/notify", rig.Handler.Calls[0].Url);
		Check.Equal("flip: second send went to the door", Base + "/api/notifications/send", rig.Handler.Calls[1].Url);
	}

	private static class Record
	{
		public static Exception? Exception(Action action)
		{
			try { action(); return null; } catch (Exception ex) { return ex; }
		}
	}
}
