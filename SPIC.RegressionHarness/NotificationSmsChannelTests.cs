using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Sms;
using Spic.Infrastructure.Services.Sms;

namespace SPIC.RegressionHarness;

/// <summary>
/// The SMS plug-in of the notification service: OTP vs general text, the 10-digit rule, the permanent refusals,
/// and the MSG91 text call over a fake HTTP handler. No test opens a network connection.
/// </summary>
internal static class NotificationSmsChannelTests
{
	public static void Run()
	{
		Console.WriteLine("Notification SMS channel");

		Sms_Otp_UsesSendOtp_AndReturnsProviderCode();
		Sms_Text_PassesTemplateIdAndVariables();
		Sms_StripsCountryCodeTo10Digits();
		Sms_ApmGatewayText_IsPermanentFailure();
		Sms_Msg91WithoutTemplate_IsPermanentFailure();
		Sms_LogProviderInProduction_NotConfigured();
		Sms_ResendAfterCrash_IsFalse();
		Sms_Rejected_IsPermanent();
		Sms_RateLimited_IsRetryable();
		Sms_NotConfigured_IsNotConfigured();
		Sms_AmbiguousFailure_Throws_SoTheRowBecomesUnknown();
		Sms_UnclassifiedFailure_Throws();
		Sms_Otp_AmbiguousFailure_Throws();
		Sms_CallerCancellation_IsRethrown();
		Msg91_SendText_Http500_IsAmbiguous();
		Msg91_SendText_Timeout_IsAmbiguous();
		Msg91_SendText_Http400_IsRejected();
		Msg91_SendText_Http429_IsRateLimited();
		Msg91_SendText_200WithErrorBody_IsRejected();
		Msg91_SendText_200WithUnreadableBody_IsAmbiguous();
		Msg91_SendText_MissingKey_IsNotConfigured();
		Msg91_SendText_PostsFlowWithTemplateAndVariables();
		Msg91_SendText_NeverLogsOrReturnsAuthKey();
		Msg91_DnsFailure_IsNotAttempted();
		Msg91_OtherConnectFailures_AreNotAttempted();
		ApmGateway_ConnectionRefused_IsNotAttempted();
		ConnectionError_WithConnectionRefused_IsNotAttempted();
		ConnectionError_WithoutSocketRefusal_StaysAmbiguous();
		Msg91_Timeout_StaysAmbiguous();
		Msg91_ResponseEndedEarly_StaysAmbiguous();
		SmsChannel_NotAttempted_IsRetryable();
	}

	// ---- fixtures ----------------------------------------------------------------------------------

	private sealed class FakeSender(bool deliversReal = true) : ISmsSender
	{
		public string ProviderName => "Fake";
		public bool DeliversRealSms => deliversReal;
		public string? OtpPhone, OtpCode, TextPhone, TextBody, TextTemplate;
		public IReadOnlyDictionary<string, string>? TextVariables;
		public int OtpCalls, TextCalls;
		public SmsSendResult OtpResult = SmsSendResult.Ok, TextResult = SmsSendResult.Ok;

		public Task<SmsSendResult> SendOtpAsync(string phone, string code, CancellationToken ct = default)
		{
			OtpCalls++; OtpPhone = phone; OtpCode = code;
			return Task.FromResult(OtpResult);
		}

		public Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default)
		{
			TextCalls++; TextPhone = phone; TextBody = text; TextTemplate = templateId; TextVariables = variables;
			return Task.FromResult(TextResult);
		}
	}

	private sealed class FakeEnv(string name) : IHostEnvironment
	{
		public string EnvironmentName { get; set; } = name;
		public string ApplicationName { get; set; } = "Test";
		public string ContentRootPath { get; set; } = ".";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
	}

	private sealed class CapturingLogger<T> : ILogger<T>
	{
		public readonly List<string> Lines = new();
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
	}

	private sealed class RecordingHandler(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
	{
		public int Calls;
		public string? Url, AuthKeyHeader, Body;
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			Calls++;
			Url = request.RequestUri?.ToString();
			AuthKeyHeader = request.Headers.TryGetValues("authkey", out var v) ? v.FirstOrDefault() : null;
			Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
			return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
		}
	}

	private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private static NotificationMessage Row(string recipient = "98xxxxxx10") => new()
	{
		Id = Guid.NewGuid(), Channel = NotificationChannelKind.Sms, Recipient = recipient, Title = "t", Body = "Your sample is ready"
	};

	private static NotificationDelivery Delivery(string recipient = "919876543210", string? secret = null, Dictionary<string, string>? data = null, string? body = "Your sample is ready")
	{
		var m = Row();
		m.Body = body;
		return new NotificationDelivery(m, recipient, new NotificationPayload { Data = data }, Array.Empty<NotificationAttachment>(), secret);
	}

	private static SmsChannel Channel(ISmsSender sender, string env = "Development") => new(sender, new FakeEnv(env));

	private static ChannelSendResult Send(SmsChannel ch, NotificationDelivery d) => ch.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static SmsOptions Msg91Options(string? authKey = "AUTHKEY-SECRET-123", string? template = "tpl-default") => new()
	{
		Provider = SmsOptions.Msg91Provider,
		Msg91 = new Msg91Options { AuthKey = authKey, TemplateId = template, SenderId = "SPICIN" }
	};

	// ---- tests -------------------------------------------------------------------------------------

	private static void Sms_Otp_UsesSendOtp_AndReturnsProviderCode()
	{
		var sender = new FakeSender { OtpResult = SmsSendResult.WithProviderCode("482913") };
		var r = Send(Channel(sender), Delivery(secret: "111222"));
		Check.Equal("OTP outcome", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("OTP goes through SendOtpAsync once", 1, sender.OtpCalls);
		Check.Equal("OTP does not use the text call", 0, sender.TextCalls);
		Check.Equal("OTP code passed", "111222", sender.OtpCode);
		Check.Equal("provider's own code passes through", "482913", r.ProviderGeneratedCode);
	}

	private static void Sms_Text_PassesTemplateIdAndVariables()
	{
		var sender = new FakeSender();
		var data = new Dictionary<string, string> { ["smsTemplateId"] = "tpl-77", ["name"] = "Ravi", ["id"] = "S-12" };
		var r = Send(Channel(sender), Delivery(data: data));
		Check.Equal("text outcome", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("text call once", 1, sender.TextCalls);
		Check.Equal("OTP call not used", 0, sender.OtpCalls);
		Check.Equal("template id from Data", "tpl-77", sender.TextTemplate);
		Check.Equal("body passed", "Your sample is ready", sender.TextBody);
		Check.Equal("variable name", "Ravi", sender.TextVariables?["name"]);
		Check.Equal("variable id", "S-12", sender.TextVariables?["id"]);

		var none = new FakeSender();
		var r2 = Send(Channel(none), Delivery(data: null));
		Check.Equal("null Data still sends", ChannelOutcome.Sent, r2.Outcome);
		Check.That("null Data gives null template id", none.TextTemplate is null);
	}

	private static void Sms_StripsCountryCodeTo10Digits()
	{
		var sender = new FakeSender();
		Send(Channel(sender), Delivery(recipient: "919876543210"));
		Check.Equal("text phone is bare 10 digits", "9876543210", sender.TextPhone);

		var otp = new FakeSender();
		Send(Channel(otp), Delivery(recipient: "919876543210", secret: "123456"));
		Check.Equal("OTP phone is bare 10 digits", "9876543210", otp.OtpPhone);

		var bad = new FakeSender();
		var r = Send(Channel(bad), Delivery(recipient: "12345"));
		Check.Equal("not a 91 + 10 digit number is an invalid recipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("sender not called for an invalid number", 0, bad.TextCalls + bad.OtpCalls);
	}

	private static void Sms_ApmGatewayText_IsPermanentFailure()
	{
		var apm = new ApmGatewaySmsSender(new StubFactory(new RecordingHandler(System.Net.HttpStatusCode.OK, "\"123456\"")),
			Options.Create(new SmsOptions { Provider = SmsOptions.ApmGatewayProvider }),
			new CapturingLogger<ApmGatewaySmsSender>());
		var r = Send(Channel(apm), Delivery());
		Check.Equal("APM gateway free text is permanent", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("APM refusal text", "The APM gateway sends OTP only", r.ErrorMessage);
	}

	private static void Sms_Msg91WithoutTemplate_IsPermanentFailure()
	{
		var handler = new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"success\"}");
		var msg91 = new Msg91SmsSender(new StubFactory(handler), Options.Create(Msg91Options(template: null)), new CapturingLogger<Msg91SmsSender>());
		var r = Send(Channel(msg91), Delivery(data: null));
		Check.Equal("MSG91 without a template is permanent", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("MSG91 refusal text", "MSG91 needs an approved template id", r.ErrorMessage);
		Check.Equal("no HTTP call made without a template", 0, handler.Calls);
	}

	private static void Sms_LogProviderInProduction_NotConfigured()
	{
		var log = new FakeSender(deliversReal: false);
		Check.That("Log provider in Production is not configured", !Channel(log, "Production").IsConfigured);
		Check.That("Log provider in Development is configured", Channel(log, "Development").IsConfigured);
		Check.That("real provider in Production is configured", Channel(new FakeSender(true), "Production").IsConfigured);
		Check.Equal("kind", NotificationChannelKind.Sms, Channel(log).Kind);
	}

	private static void Sms_ResendAfterCrash_IsFalse() =>
		Check.That("SMS is never resent after a crash", !Channel(new FakeSender()).ResendAfterCrash);

	private static SmsSendResult Fail(SmsFailureKind kind) => SmsSendResult.Fail(kind, "SMS could not be sent.");

	private static void Sms_Rejected_IsPermanent()
	{
		var r = Send(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.Rejected) }), Delivery(recipient: "919876543210"));
		Check.Equal("rejected is permanent", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.That("error has no full number", !((r.ErrorCode ?? "") + (r.ErrorMessage ?? "")).Contains("9876543210"));
		var refused = Send(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.Refused) }), Delivery());
		Check.Equal("refused is permanent", ChannelOutcome.PermanentFailure, refused.Outcome);
	}

	private static void Sms_RateLimited_IsRetryable() =>
		Check.Equal("429 is retryable", ChannelOutcome.RetryableFailure,
			Send(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.RateLimited) }), Delivery()).Outcome);

	private static void Sms_NotConfigured_IsNotConfigured() =>
		Check.Equal("missing credentials is NotConfigured", ChannelOutcome.NotConfigured,
			Send(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.NotConfigured) }), Delivery()).Outcome);

	private const string NoAnswer = "SMS send had no clear provider answer.";

	/// <summary>The IOException a send throws, or null when it did not throw one.</summary>
	private static IOException? ThrownIo(SmsChannel ch, NotificationDelivery d)
	{
		try { ch.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult(); }
		catch (IOException ex) { return ex; }
		return null;
	}

	private static void Sms_AmbiguousFailure_Throws_SoTheRowBecomesUnknown()
	{
		// A channel that is not resent after a crash and throws makes the row Unknown, never retried.
		var ex = ThrownIo(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.Ambiguous) }), Delivery(recipient: "919876543210"));
		Check.That("ambiguous failure throws IOException", ex is not null);
		Check.Equal("fixed message", NoAnswer, ex?.Message);
		Check.That("message names no number", ex is not null && !ex.Message.Contains("9876543210") && !ex.Message.Contains("3210"));
	}

	private static void Sms_UnclassifiedFailure_Throws()
	{
		var ex = ThrownIo(Channel(new FakeSender { TextResult = new SmsSendResult(false, "boom") }), Delivery());
		Check.That("a failure with no kind throws IOException", ex is not null);
		Check.That("message has no provider text", ex is not null && !ex.Message.Contains("boom"));
	}

	private static void Sms_Otp_AmbiguousFailure_Throws()
	{
		var ex = ThrownIo(Channel(new FakeSender { OtpResult = Fail(SmsFailureKind.Ambiguous) }), Delivery(secret: "111222"));
		Check.That("OTP ambiguous throws IOException", ex is not null);
		Check.Equal("fixed message", NoAnswer, ex?.Message);
		Check.That("message has no code or number", ex is not null && !ex.Message.Contains("111222") && !ex.Message.Contains("9876543210"));
		Check.Equal("OTP rejected is permanent", ChannelOutcome.PermanentFailure,
			Send(Channel(new FakeSender { OtpResult = Fail(SmsFailureKind.Rejected) }), Delivery(secret: "111222")).Outcome);
	}

	private static void Sms_CallerCancellation_IsRethrown()
	{
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		var ch = Channel(new FakeSender { TextResult = Fail(SmsFailureKind.Ambiguous) });
		Check.Throws<OperationCanceledException>("a cancelled caller is not an ambiguous send",
			() => ch.SendAsync(Delivery(), cts.Token).GetAwaiter().GetResult());
	}

	private static SmsSendResult TextVia(RecordingHandler handler, SmsOptions? o = null, CapturingLogger<Msg91SmsSender>? log = null) =>
		new Msg91SmsSender(new StubFactory(handler), Options.Create(o ?? Msg91Options()), log ?? new CapturingLogger<Msg91SmsSender>())
			.SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult();

	private static void Msg91_SendText_Http500_IsAmbiguous() =>
		Check.Equal("HTTP 500", SmsFailureKind.Ambiguous, TextVia(new RecordingHandler(System.Net.HttpStatusCode.InternalServerError, "oops")).FailureKind);

	private static void Msg91_SendText_Timeout_IsAmbiguous()
	{
		var r = new Msg91SmsSender(new StubFactory(new TimeoutHandler()), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>())
			.SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult();
		Check.Equal("timeout", SmsFailureKind.Ambiguous, r.FailureKind);
		var conn = new Msg91SmsSender(new StubFactory(new ThrowingHandler()), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>())
			.SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult();
		Check.Equal("connection error", SmsFailureKind.Ambiguous, conn.FailureKind);
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		Check.Throws<OperationCanceledException>("caller cancellation is rethrown, not classified",
			() => new Msg91SmsSender(new StubFactory(new TimeoutHandler()), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>())
				.SendTextAsync("9876543210", "x", "tpl", null, cts.Token).GetAwaiter().GetResult());
	}

	private static void Msg91_SendText_Http400_IsRejected() =>
		Check.Equal("HTTP 400", SmsFailureKind.Rejected, TextVia(new RecordingHandler(System.Net.HttpStatusCode.BadRequest, "{}")).FailureKind);

	private static void Msg91_SendText_Http429_IsRateLimited() =>
		Check.Equal("HTTP 429", SmsFailureKind.RateLimited, TextVia(new RecordingHandler((System.Net.HttpStatusCode)429, "{}")).FailureKind);

	private static void Msg91_SendText_200WithErrorBody_IsRejected() =>
		Check.Equal("200 with error body", SmsFailureKind.Rejected,
			TextVia(new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"error\",\"message\":\"bad template\"}")).FailureKind);

	private static void Msg91_SendText_200WithUnreadableBody_IsAmbiguous() =>
		Check.Equal("200 with unreadable body", SmsFailureKind.Ambiguous, TextVia(new RecordingHandler(System.Net.HttpStatusCode.OK, "<html>")).FailureKind);

	private static void Msg91_SendText_MissingKey_IsNotConfigured()
	{
		var handler = new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"success\"}");
		var r = TextVia(handler, Msg91Options(authKey: null));
		Check.Equal("missing key", SmsFailureKind.NotConfigured, r.FailureKind);
		Check.Equal("no HTTP without a key", 0, handler.Calls);
	}

	private sealed class TimeoutHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
			ct.IsCancellationRequested ? Task.FromCanceled<HttpResponseMessage>(ct) : throw new TaskCanceledException("timed out");
	}

	private static void Msg91_SendText_PostsFlowWithTemplateAndVariables()
	{
		var handler = new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"success\",\"message\":\"abc\"}");
		var msg91 = new Msg91SmsSender(new StubFactory(handler), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>());
		var vars = new Dictionary<string, string> { ["name"] = "Ravi", ["id"] = "S-12" };
		var r = msg91.SendTextAsync("9876543210", "ignored body", "tpl-77", vars).GetAwaiter().GetResult();
		Check.That("text send succeeded", r.Success);
		Check.Equal("one POST", 1, handler.Calls);
		Check.That("posts to the flow endpoint", handler.Url == "https://control.msg91.com/api/v5/flow");
		Check.Equal("authkey header", "AUTHKEY-SECRET-123", handler.AuthKeyHeader);
		using var doc = JsonDocument.Parse(handler.Body!);
		var root = doc.RootElement;
		Check.Equal("call's template wins over configured one", "tpl-77", root.GetProperty("template_id").GetString());
		Check.Equal("sender id", "SPICIN", root.GetProperty("sender").GetString());
		var rec = root.GetProperty("recipients")[0];
		Check.Equal("mobiles has country code", "919876543210", rec.GetProperty("mobiles").GetString());
		Check.Equal("variable name", "Ravi", rec.GetProperty("name").GetString());
		Check.Equal("variable id", "S-12", rec.GetProperty("id").GetString());

		// a call without a template id is refused: the configured OTP template is never borrowed
		var h2 = new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"success\"}");
		var m2 = new Msg91SmsSender(new StubFactory(h2), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>());
		var r2 = m2.SendTextAsync("9876543210", "x", null, null).GetAwaiter().GetResult();
		Check.That("no template id given is refused", !r2.Success && r2.Error == "MSG91 needs an approved template id");
		Check.Equal("refused before any HTTP", 0, h2.Calls);

		// a variable cannot overwrite the mobile number
		var h3 = new RecordingHandler(System.Net.HttpStatusCode.OK, "{\"type\":\"success\"}");
		var m3 = new Msg91SmsSender(new StubFactory(h3), Options.Create(Msg91Options()), new CapturingLogger<Msg91SmsSender>());
		m3.SendTextAsync("9876543210", "x", "tpl", new Dictionary<string, string> { ["mobiles"] = "910000000000" }).GetAwaiter().GetResult();
		using var d3 = JsonDocument.Parse(h3.Body!);
		Check.Equal("a variable named mobiles cannot redirect the SMS", "919876543210",
			d3.RootElement.GetProperty("recipients")[0].GetProperty("mobiles").GetString());
	}

	private static void Msg91_SendText_NeverLogsOrReturnsAuthKey()
	{
		const string key = "AUTHKEY-SECRET-123";
		var logger = new CapturingLogger<Msg91SmsSender>();
		// the provider echoes the key back in its error body: it must not reach our logs or result
		var handler = new RecordingHandler(System.Net.HttpStatusCode.Unauthorized, "{\"type\":\"error\",\"message\":\"bad authkey " + key + "\"}");
		var msg91 = new Msg91SmsSender(new StubFactory(handler), Options.Create(Msg91Options(key)), logger);
		var r = msg91.SendTextAsync("9876543210", "x", "tpl", new Dictionary<string, string> { ["name"] = "Ravi" }).GetAwaiter().GetResult();
		Check.That("failure reported", !r.Success);
		var everything = string.Join("\n", logger.Lines) + (r.Error ?? "");
		Check.That("auth key not in logs or error", !everything.Contains(key));
		Check.That("full number not in logs or error", !everything.Contains("9876543210"));
		Check.That("last four digits are the only part shown", logger.Lines.Any(l => l.Contains("3210")));

		var logger2 = new CapturingLogger<Msg91SmsSender>();
		var throwing = new Msg91SmsSender(new StubFactory(new ThrowingHandler()), Options.Create(Msg91Options(key)), logger2);
		var r2 = throwing.SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult();
		var all2 = string.Join("\n", logger2.Lines) + (r2.Error ?? "");
		Check.That("exception path: no key", !all2.Contains(key));
		Check.That("exception path: no full number", !all2.Contains("9876543210"));
	}

	// ---- "nothing was sent" classification ---------------------------------------------------------

	private sealed class ErrorHandler(System.Net.Http.HttpRequestError error, Exception? inner = null) : HttpMessageHandler
	{
		public int Calls;
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			Calls++;
			throw new HttpRequestException(error, "failed for 9876543210 AUTHKEY-SECRET-123", inner);
		}
	}

	private static Msg91SmsSender Msg91Over(HttpMessageHandler h, CapturingLogger<Msg91SmsSender>? log = null) =>
		new(new StubFactory(h), Options.Create(Msg91Options()), log ?? new CapturingLogger<Msg91SmsSender>());

	private static void Msg91_DnsFailure_IsNotAttempted()
	{
		var log = new CapturingLogger<Msg91SmsSender>();
		var text = Msg91Over(new ErrorHandler(System.Net.Http.HttpRequestError.NameResolutionError), log).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult();
		Check.That("DNS failure is a failure", !text.Success);
		Check.Equal("text: DNS failure is NotAttempted", SmsFailureKind.NotAttempted, text.FailureKind);
		var otp = Msg91Over(new ErrorHandler(System.Net.Http.HttpRequestError.NameResolutionError), log).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult();
		Check.Equal("OTP: DNS failure is NotAttempted", SmsFailureKind.NotAttempted, otp.FailureKind);
		var all = string.Join("\n", log.Lines) + (text.Error ?? "") + (otp.Error ?? "");
		Check.That("no full number, key or exception text in logs or error",
			!all.Contains("9876543210") && !all.Contains("AUTHKEY-SECRET-123") && !all.Contains("failed for"));
	}

	private static Exception Refused() => new IOException("wrapped", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

	private static ApmGatewaySmsSender ApmOver(HttpMessageHandler h) => new(new StubFactory(h),
		Options.Create(new SmsOptions { Provider = SmsOptions.ApmGatewayProvider, ApmGateway = new ApmGatewayOptions { BaseUrl = "https://gw.example", ApiKey = "k" } }),
		new CapturingLogger<ApmGatewaySmsSender>());

	private static void ConnectionError_WithConnectionRefused_IsNotAttempted()
	{
		var h = new ErrorHandler(System.Net.Http.HttpRequestError.ConnectionError, Refused());
		Check.Equal("Msg91 text: refused is NotAttempted", SmsFailureKind.NotAttempted, Msg91Over(h).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult().FailureKind);
		Check.Equal("Msg91 OTP: refused is NotAttempted", SmsFailureKind.NotAttempted, Msg91Over(h).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
		Check.Equal("APM: refused is NotAttempted", SmsFailureKind.NotAttempted, ApmOver(h).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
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
			var h = new ErrorHandler(System.Net.Http.HttpRequestError.ConnectionError, inner);
			var tag = inner?.GetType().Name ?? "no inner";
			Check.Equal($"Msg91 text ({tag}) stays Ambiguous", SmsFailureKind.Ambiguous, Msg91Over(h).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult().FailureKind);
			Check.Equal($"Msg91 OTP ({tag}) stays Ambiguous", SmsFailureKind.Ambiguous, Msg91Over(h).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
			Check.Equal($"APM ({tag}) stays Ambiguous", SmsFailureKind.Ambiguous, ApmOver(h).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
		}
	}

	private static void Msg91_OtherConnectFailures_AreNotAttempted()
	{
		foreach (var e in new[] { System.Net.Http.HttpRequestError.SecureConnectionError })
			Check.Equal($"{e} is NotAttempted", SmsFailureKind.NotAttempted,
				Msg91Over(new ErrorHandler(e)).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult().FailureKind);
	}

	private static void ApmGateway_ConnectionRefused_IsNotAttempted()
	{
		var apm = new ApmGatewaySmsSender(new StubFactory(new ErrorHandler(System.Net.Http.HttpRequestError.NameResolutionError)),
			Options.Create(new SmsOptions { Provider = SmsOptions.ApmGatewayProvider, ApmGateway = new ApmGatewayOptions { BaseUrl = "https://gw.example", ApiKey = "k" } }),
			new CapturingLogger<ApmGatewaySmsSender>());
		var r = apm.SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult();
		Check.Equal("APM gateway DNS failure is NotAttempted", SmsFailureKind.NotAttempted, r.FailureKind);

		var ambiguous = new ApmGatewaySmsSender(new StubFactory(new ErrorHandler(System.Net.Http.HttpRequestError.ResponseEnded)),
			Options.Create(new SmsOptions { Provider = SmsOptions.ApmGatewayProvider, ApmGateway = new ApmGatewayOptions { BaseUrl = "https://gw.example", ApiKey = "k" } }),
			new CapturingLogger<ApmGatewaySmsSender>());
		Check.Equal("APM gateway response ended early stays Ambiguous", SmsFailureKind.Ambiguous,
			ambiguous.SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
	}

	private static void Msg91_Timeout_StaysAmbiguous()
	{
		Check.Equal("text timeout", SmsFailureKind.Ambiguous,
			Msg91Over(new TimeoutHandler()).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult().FailureKind);
		Check.Equal("OTP timeout", SmsFailureKind.Ambiguous,
			Msg91Over(new TimeoutHandler()).SendOtpAsync("9876543210", "123456").GetAwaiter().GetResult().FailureKind);
	}

	private static void Msg91_ResponseEndedEarly_StaysAmbiguous()
	{
		foreach (var e in new[] { System.Net.Http.HttpRequestError.ResponseEnded, System.Net.Http.HttpRequestError.Unknown, System.Net.Http.HttpRequestError.InvalidResponse })
			Check.Equal($"{e} stays Ambiguous", SmsFailureKind.Ambiguous,
				Msg91Over(new ErrorHandler(e)).SendTextAsync("9876543210", "x", "tpl", null).GetAwaiter().GetResult().FailureKind);
	}

	private static void SmsChannel_NotAttempted_IsRetryable()
	{
		var text = Send(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.NotAttempted) }), Delivery());
		Check.Equal("text NotAttempted is retryable", ChannelOutcome.RetryableFailure, text.Outcome);
		Check.Equal("text NotAttempted code", "SmsNotAttempted", text.ErrorCode);
		var otp = Send(Channel(new FakeSender { OtpResult = Fail(SmsFailureKind.NotAttempted) }), Delivery(secret: "111222"));
		Check.Equal("OTP NotAttempted is retryable", ChannelOutcome.RetryableFailure, otp.Outcome);
		Check.That("no number or code in the error", !((otp.ErrorCode ?? "") + (otp.ErrorMessage ?? "")).Contains("111222") && !((text.ErrorMessage ?? "").Contains("9876543210")));
		Check.That("Ambiguous still throws", ThrownIo(Channel(new FakeSender { TextResult = Fail(SmsFailureKind.Ambiguous) }), Delivery()) is not null);
	}

	private sealed class ThrowingHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
			throw new HttpRequestException("connect failed to https://control.msg91.com/?authkey=AUTHKEY-SECRET-123");
	}
}
