using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Sms;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 10 of plan 4: the Farmer Portal sign-in OTP behind <c>Notifications:Modules:FarmerOtp</c>. The real
/// <see cref="FarmerAuthController"/> runs on the local PostgreSQL (it needs advisory locks and ExecuteUpdate) with a fake
/// <see cref="ISmsSender"/>. With the switch on, the real <see cref="NotificationService"/>, <see cref="NotificationProcessor"/>,
/// <see cref="PostgresNotificationQueue"/> and <see cref="SmsChannel"/> stand between the controller and the same fake, so
/// "same sender call" is judged on what the fake receives. Every row a test makes (challenges for its own number and IP,
/// FarmerOtp notification rows, a seeded staff user) is deleted in Dispose.
/// </summary>
internal static class ModuleMoveFarmerOtpTests
{
	private const string Pepper = "test-pepper-farmer-otp-module-move";
	private const string Module = "FarmerOtp";

	public static void Run()
	{
		Console.WriteLine("Module move: Farmer Portal OTP");
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  Farmer OTP module move (SPIC_TEST_PG not set)");
			return;
		}

		Step("FarmerOtp_SwitchOff_CallsSmsSenderDirectly", () => FarmerOtp_SwitchOff_CallsSmsSenderDirectly(cs));
		Step("FarmerOtp_SwitchOn_SameSenderCall", () => FarmerOtp_SwitchOn_SameSenderCall(cs));
		Step("FarmerOtp_SwitchOn_RowIsSensitive", () => FarmerOtp_SwitchOn_RowIsSensitive(cs));
		Step("FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies", () => FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies(cs));
		Step("FarmerOtp_SwitchOn_SenderFails_502", () => FarmerOtp_SwitchOn_SenderFails_502(cs));
		Step("FarmerOtp_SwitchOn_SenderAmbiguous_502_RowUnknown", () => FarmerOtp_SwitchOn_SenderAmbiguous_502_RowUnknown(cs));
		Step("FarmerOtp_SwitchOn_SendNowThrows_502_NoFallback", () => FarmerOtp_SwitchOn_SendNowThrows_502_NoFallback(cs));
		Step("FarmerOtp_SwitchOn_GatesUnchanged", () => FarmerOtp_SwitchOn_GatesUnchanged(cs));
		Step("FarmerOtp_SwitchOn_DispatcherDisabled_StillSends", () => FarmerOtp_SwitchOn_DispatcherDisabled_StillSends(cs));
		Step("FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502", () => FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502(cs));
	}

	private static void Step(string name, Func<Task> body)
	{
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	// ---- fakes ------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Switch : INotificationModuleSwitch
	{
		public bool On;
		public bool IsOn(string module) => On && module == NotificationModules.FarmerOtp;
	}

	private sealed class FakeSms : ISmsSender
	{
		public readonly List<(string Phone, string Code)> Calls = new();
		public bool Real;
		/// <summary>The provider's answer for (phone, code); Ok by default.</summary>
		public Func<string, string, SmsSendResult> Answer = (_, _) => SmsSendResult.Ok;
		public string ProviderName => Real ? "Fake" : "Log";
		public bool DeliversRealSms => Real;
		public Task<SmsSendResult> SendOtpAsync(string phone, string code, CancellationToken ct = default)
		{
			Calls.Add((phone, code));
			return Task.FromResult(Answer(phone, code));
		}
		public Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default) =>
			throw new InvalidOperationException("The Farmer OTP never sends a general text.");
	}

	private sealed class ThrowingNotifications(Exception toThrow) : INotificationService
	{
		public int Calls;
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The Farmer OTP never queues.");
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default)
		{
			Calls++;
			throw toThrow;
		}
	}

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	private sealed class Env(string name) : IHostEnvironment
	{
		public string EnvironmentName { get; set; } = name;
		public string ApplicationName { get; set; } = "SpicAPI";
		public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
	}

	/// <summary>Every log line (message and exception) of the controller and the notification library.</summary>
	private sealed class LogSink : ILoggerProvider
	{
		public readonly ConcurrentQueue<string> Lines = new();
		public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
		public void Dispose() { }

		private sealed class Sink(LogSink owner, string category) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
			public bool IsEnabled(LogLevel logLevel) => true;
			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
				owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
		}
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Fx : IDisposable
	{
		private readonly string _cs;
		private readonly ServiceProvider _services;
		private readonly IConfiguration _config;
		private readonly Env _env;
		private readonly INotificationService _notifications;
		private string? _staffUserId;

		public readonly string Phone;
		public readonly string Ip;
		public readonly FakeSms Sms;
		public readonly Switch Switch = new();
		public readonly LogSink Logs = new();
		private readonly ILoggerFactory _logFactory;

		public Fx(string cs, bool on, string? phone = null, NotificationOptions? options = null, string environment = "Development",
			FakeSms? sms = null, INotificationService? notifications = null)
		{
			_cs = cs;
			Switch.On = on;
			Phone = phone ?? NewPhone();
			Ip = $"10.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}";
			Sms = sms ?? new FakeSms();
			_env = new Env(environment);
			_config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FarmerPortal:OtpPepper"] = Pepper }).Build();

			var services = new ServiceCollection();
			services.AddLogging(b => b.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
			services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
			services.AddSingleton<IOptionsMonitor<NotificationOptions>>(new Monitor<NotificationOptions>(options ?? new NotificationOptions()));
			services.AddSingleton<INotificationChannel>(new SmsChannel(Sms, _env));
			services.AddScoped<INotificationQueue, PostgresNotificationQueue>();
			services.AddScoped<NotificationProcessor>();
			_services = services.BuildServiceProvider();
			_logFactory = _services.GetRequiredService<ILoggerFactory>();

			var whatsApp = new Monitor<WhatsAppOptions>(new WhatsAppOptions());
			_notifications = notifications ?? new NotificationService(_services.GetRequiredService<IServiceScopeFactory>(), new NoAudience(),
				new NotificationContactResolver(whatsApp), whatsApp, _services.GetRequiredService<IOptionsMonitor<NotificationOptions>>(),
				new NotificationSignal(), _logFactory.CreateLogger<NotificationService>());
		}

		/// <summary>A 10-digit Indian mobile (first digit 7) no other test uses.</summary>
		public static string NewPhone() => "7" + Random.Shared.NextInt64(100_000_000, 999_999_999).ToString();

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_cs).Options);

		/// <summary>
		/// The real controller, built through its public constructor by parameter type, so this file compiles whatever
		/// the constructor's order. The verify-success path (UserManager, token issuer) is never reached here.
		/// </summary>
		private FarmerAuthController Controller(AppDbContext db)
		{
			var ctor = typeof(FarmerAuthController).GetConstructors().Single();
			var args = ctor.GetParameters().Select(p => p.ParameterType switch
			{
				var t when t == typeof(AppDbContext) => db,
				var t when t == typeof(ISmsSender) => Sms,
				var t when t == typeof(IConfiguration) => _config,
				var t when t == typeof(IHostEnvironment) => _env,
				var t when t == typeof(ILogger<FarmerAuthController>) => _logFactory.CreateLogger<FarmerAuthController>(),
				var t when t == typeof(SpicAPI.Services.FarmerSignupLimiter) => new SpicAPI.Services.FarmerSignupLimiter(),
				var t when t == typeof(INotificationService) => _notifications,
				var t when t == typeof(INotificationModuleSwitch) => Switch,
				var t when t == typeof(Microsoft.AspNetCore.Identity.UserManager<UserInfo>) || t == typeof(SpicAPI.Services.ITokenIssuer) => (object?)null,
				var t => throw new InvalidOperationException($"FarmerAuthController takes an unexpected {t.Name}."),
			}).ToArray();
			var controller = (FarmerAuthController)ctor.Invoke(args);
			var http = new DefaultHttpContext();
			http.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		public async Task<Answer> RequestAsync(string? rawPhone = null)
		{
			await using var db = NewDb();
			var c = Controller(db);
			var result = await c.RequestOtp(new FarmerOtpRequestDto { Phone = rawPhone ?? Phone });
			return Answer.From(result, c.Response.Headers.RetryAfter.ToString());
		}

		public async Task<Answer> VerifyAsync(string code)
		{
			await using var db = NewDb();
			var c = Controller(db);
			return Answer.From(await c.VerifyOtp(new FarmerOtpVerifyDto { Phone = Phone, Code = code }), c.Response.Headers.RetryAfter.ToString());
		}

		public List<FarmerOtpChallenge> Challenges()
		{
			using var db = NewDb();
			return db.FarmerOtpChallenges.AsNoTracking().Where(c => c.Phone == Phone).OrderBy(c => c.Id).ToList();
		}

		public List<NotificationMessage> Outbox()
		{
			using var db = NewDb();
			return db.NotificationMessages.AsNoTracking().Where(m => m.SourceModule == Module).OrderBy(m => m.CreatedAt).ToList();
		}

		/// <summary>Challenge rows for this number, sent the given times ago.</summary>
		public void SeedSends(params TimeSpan[] agos)
		{
			using var db = NewDb();
			var now = DateTime.UtcNow;
			foreach (var ago in agos)
				db.FarmerOtpChallenges.Add(new FarmerOtpChallenge
				{
					Phone = Phone, CodeHash = "seeded", CreatedAtUtc = now - ago, ExpiresAtUtc = now - ago + FarmerOtpRules.CodeLifetime, RequestIp = Ip
				});
			db.SaveChanges();
		}

		/// <summary>A staff (MDO) account carrying this number.</summary>
		public void SeedStaffUser()
		{
			using var db = NewDb();
			var now = DateTime.UtcNow;
			var user = new UserInfo
			{
				Name = "Test staff", UserName = "test-farmerotp-" + Guid.NewGuid().ToString("N")[..12], PhoneNumber = Phone, Role = AppRole.MDO, IsActive = true,
				Password = string.Empty, CreatedAt = now, UpdatedAt = now, CreatedBy = "test", UpdatedBy = "test",
			};
			db.Users.Add(user);
			db.SaveChanges();
			_staffUserId = user.Id;
		}

		/// <summary>True when no log line holds the full number (bare or with 91) or any of the given codes.</summary>
		public bool LogsClean(params string[] codes) =>
			Logs.Lines.All(l => !l.Contains(Phone) && codes.All(code => string.IsNullOrEmpty(code) || !l.Contains(code)));

		public void Dispose()
		{
			try
			{
				using var db = NewDb();
				db.FarmerOtpChallenges.Where(c => c.Phone == Phone || c.RequestIp == Ip).ExecuteDelete();
				db.NotificationMessages.Where(m => m.SourceModule == Module).ExecuteDelete();
				if (_staffUserId != null) db.Users.Where(u => u.Id == _staffUserId).ExecuteDelete();
			}
			finally
			{
				_services.Dispose();
			}
		}
	}

	/// <summary>What the caller sees: status code, JSON body and the Retry-After header.</summary>
	private sealed record Answer(int? Status, string Body, string RetryAfter, object? Value)
	{
		public static Answer From(IActionResult result, string retryAfter)
		{
			var value = (result as ObjectResult)?.Value;
			return new Answer((result as IStatusCodeActionResult)?.StatusCode, value == null ? "" : JsonSerializer.Serialize(value), retryAfter, value);
		}

		public FarmerOtpRequestResponse? Ok => Value as FarmerOtpRequestResponse;
	}

	private static IEnumerable<string> StringColumns(NotificationMessage m) =>
		typeof(NotificationMessage).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => (string?)p.GetValue(m) ?? "");

	private static string Hash(string code, string phone) => FarmerOtpRules.HashCode(code, phone, Pepper);

	private const string SmsFailedBody = "We could not send the SMS right now. Please try again in a minute.";

	// ---- tests ------------------------------------------------------------------------------------

	private static async Task FarmerOtp_SwitchOff_CallsSmsSenderDirectly(string cs)
	{
		using var fx = new Fx(cs, on: false);
		var a = await fx.RequestAsync();
		Check.Equal("FarmerOtp_SwitchOff: 200", 200, a.Status);
		Check.Equal("FarmerOtp_SwitchOff_CallsSmsSenderDirectly: the sender is called once", 1, fx.Sms.Calls.Count);
		Check.Equal("FarmerOtp_SwitchOff: the bare 10 digits reach the sender", fx.Phone, fx.Sms.Calls.Single().Phone);
		Check.Equal("FarmerOtp_SwitchOff: the sent code is the one hashed in the challenge row", Hash(fx.Sms.Calls[0].Code, fx.Phone), fx.Challenges().Single().CodeHash);
		Check.Equal("FarmerOtp_SwitchOff_CallsSmsSenderDirectly: no notification row", 0, fx.Outbox().Count);
	}

	private static async Task FarmerOtp_SwitchOn_SameSenderCall(string cs)
	{
		// Same number, same raw input, both paths (one after the other: the first fixture's rows are gone before the second).
		var phone = Fx.NewPhone();
		var raw = "+91 " + phone[..5] + " " + phone[5..];
		(string Phone, string Code) oldCall, newCall;
		Answer oldAnswer, newAnswer;
		using (var off = new Fx(cs, on: false, phone: phone))
		{
			oldAnswer = await off.RequestAsync(raw);
			oldCall = off.Sms.Calls.Single();
		}
		using var on = new Fx(cs, on: true, phone: phone);
		newAnswer = await on.RequestAsync(raw);
		Check.Equal("FarmerOtp_SwitchOn_SameSenderCall: 200 as the old path", oldAnswer.Status, newAnswer.Status);
		Check.Equal("FarmerOtp_SwitchOn_SameSenderCall: the sender is called once", 1, on.Sms.Calls.Count);
		if (on.Sms.Calls.Count != 1) return;
		newCall = on.Sms.Calls[0];
		Check.Equal("FarmerOtp_SwitchOn_SameSenderCall: the number reaches the sender byte-for-byte as on the old path", oldCall.Phone, newCall.Phone);
		Check.Equal("FarmerOtp_SwitchOn_SameSenderCall: the number is the bare 10 digits", phone, newCall.Phone);
		Check.Equal("FarmerOtp_SwitchOn_SameSenderCall: the code sent is the one hashed in the challenge row", Hash(newCall.Code, phone), on.Challenges().Single().CodeHash);
		Check.That("FarmerOtp_SwitchOn_SameSenderCall: a 6-digit code as on the old path", FarmerOtpRules.IsWellFormedCode(newCall.Code) && FarmerOtpRules.IsWellFormedCode(oldCall.Code));
		Check.That("FarmerOtp_SwitchOn_SameSenderCall: same response shape (expiry, resend, dev code = the code sent)",
			newAnswer.Ok is { Success: true } n && oldAnswer.Ok is { } o && n.ExpiresInSeconds == o.ExpiresInSeconds && n.ResendInSeconds == o.ResendInSeconds
			&& n.DevCode == newCall.Code && o.DevCode == oldCall.Code);
	}

	private static async Task FarmerOtp_SwitchOn_RowIsSensitive(string cs)
	{
		using var fx = new Fx(cs, on: true);
		var a = await fx.RequestAsync();
		Check.Equal("FarmerOtp_SwitchOn_RowIsSensitive: 200", 200, a.Status);
		var rows = fx.Outbox();
		Check.Equal("FarmerOtp_SwitchOn_RowIsSensitive: exactly one row", 1, rows.Count);
		if (rows.Count != 1 || fx.Sms.Calls.Count != 1) return;
		var row = rows[0];
		var code = fx.Sms.Calls[0].Code;
		Check.That("FarmerOtp_SwitchOn_RowIsSensitive: Sensitive, SMS, FarmerOtp, Sent", row.Sensitive && row.Channel == NotificationChannelKind.Sms
			&& row.SourceModule == Module && row.Status == NotificationStatus.Sent);
		Check.That("FarmerOtp_SwitchOn_RowIsSensitive: Body and HtmlBody null", row.Body == null && row.HtmlBody == null);
		Check.Equal("FarmerOtp_SwitchOn_RowIsSensitive: Title is the fixed text", "Sensitive message", row.Title);
		Check.Equal("FarmerOtp_SwitchOn_RowIsSensitive: Recipient shows only the last four digits", "********" + fx.Phone[^4..], row.Recipient);
		Check.Equal("FarmerOtp_SwitchOn_RowIsSensitive: SourceKey null", null, row.SourceKey);
		Check.That("FarmerOtp_SwitchOn_RowIsSensitive: the code is in no column (PayloadJson included)", StringColumns(row).All(s => !s.Contains(code)));
		Check.That("FarmerOtp_SwitchOn_RowIsSensitive: the full number is in no column", StringColumns(row).All(s => !s.Contains(fx.Phone)));
		Check.That("FarmerOtp_SwitchOn_RowIsSensitive: no log line holds the number or the code", fx.LogsClean(code));
	}

	private static async Task FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies(string cs)
	{
		// APM-style: the provider ignores our code and sends its own.
		string ProviderCode(string ours) => ((int.Parse(ours) + 1) % 1_000_000).ToString("D6");
		var sms = new FakeSms { Real = true, Answer = (_, ours) => SmsSendResult.WithProviderCode(ProviderCode(ours)) };
		using var fx = new Fx(cs, on: true, sms: sms);
		var a = await fx.RequestAsync();
		Check.Equal("FarmerOtp_SwitchOn_ProviderGeneratedCode: 200", 200, a.Status);
		Check.That("FarmerOtp_SwitchOn_ProviderGeneratedCode: no dev code (real provider)", a.Ok is { DevCode: null });
		if (sms.Calls.Count != 1) { Check.Equal("FarmerOtp_SwitchOn_ProviderGeneratedCode: one send", 1, sms.Calls.Count); return; }
		var ours = sms.Calls[0].Code;
		var theirs = ProviderCode(ours);
		Check.Equal("FarmerOtp_SwitchOn_ProviderGeneratedCode: the row is re-hashed to the provider's code", Hash(theirs, fx.Phone), fx.Challenges().Single().CodeHash);

		var wrong = await fx.VerifyAsync(ours);
		Check.That("FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies: the generated code fails", wrong.Status == 400 && wrong.Body.Contains("That code is not right"), wrong.Body);
		// The success path signs a user in (UserManager, tokens); the decision it rests on is checked on the stored row.
		var row = fx.Challenges().Single();
		Check.Equal("FarmerOtp_SwitchOn_ProviderGeneratedCode_Verifies: the provider's code verifies", OtpVerifyOutcome.Ok,
			FarmerOtpRules.DecideVerify(DateTime.UtcNow, row.ExpiresAtUtc, row.ConsumedAtUtc, row.Attempts, row.CodeHash, Hash(theirs, fx.Phone)));
		var stored = fx.Outbox().Single();
		Check.That("FarmerOtp_SwitchOn_ProviderGeneratedCode: neither code is stored", StringColumns(stored).All(s => !s.Contains(ours) && !s.Contains(theirs)));
		Check.That("FarmerOtp_SwitchOn_ProviderGeneratedCode: no log line holds the number or either code", fx.LogsClean(ours, theirs));
	}

	private static async Task<(Answer Answer, FakeSms Sms, string HashBefore, string HashAfter, List<NotificationMessage> Rows, bool LogsClean)> FailedSend(string cs, bool on, SmsSendResult answer)
	{
		var sms = new FakeSms { Real = true, Answer = (_, _) => answer };
		using var fx = new Fx(cs, on, sms: sms);
		var a = await fx.RequestAsync();
		var row = fx.Challenges().Single();
		var sent = sms.Calls.Count == 1 ? Hash(sms.Calls[0].Code, fx.Phone) : "";
		return (a, sms, sent, row.CodeHash, fx.Outbox(), fx.LogsClean(sms.Calls.Select(c => c.Code).ToArray()));
	}

	private static async Task FarmerOtp_SwitchOn_SenderFails_502(string cs)
	{
		var refused = SmsSendResult.Fail(SmsFailureKind.Rejected, "provider said no");
		var old = await FailedSend(cs, on: false, refused);
		var neu = await FailedSend(cs, on: true, refused);
		Check.Equal("FarmerOtp_SwitchOn_SenderFails_502: 502", 502, neu.Answer.Status);
		Check.Equal("FarmerOtp_SwitchOn_SenderFails_502: same status as the old path", old.Answer.Status, neu.Answer.Status);
		Check.Equal("FarmerOtp_SwitchOn_SenderFails_502: same body as the old path", old.Answer.Body, neu.Answer.Body);
		Check.That("FarmerOtp_SwitchOn_SenderFails_502: the message is the old one", neu.Answer.Body.Contains(SmsFailedBody));
		Check.Equal("FarmerOtp_SwitchOn_SenderFails_502: tried once", 1, neu.Sms.Calls.Count);
		Check.That("FarmerOtp_SwitchOn_SenderFails_502: the challenge row stays with its code (as today)", neu.HashBefore != "" && neu.HashBefore == neu.HashAfter);
		Check.That("FarmerOtp_SwitchOn_SenderFails_502: one row, Failed", neu.Rows.Count == 1 && neu.Rows[0].Status == NotificationStatus.Failed);
		Check.That("FarmerOtp_SwitchOn_SenderFails_502: logs clean", neu.LogsClean);
	}

	private static async Task FarmerOtp_SwitchOn_SenderAmbiguous_502_RowUnknown(string cs)
	{
		var unclear = SmsSendResult.Fail(SmsFailureKind.Ambiguous, "HTTP 503");
		var old = await FailedSend(cs, on: false, unclear);
		var neu = await FailedSend(cs, on: true, unclear);
		Check.Equal("FarmerOtp_SwitchOn_SenderAmbiguous_502: 502", 502, neu.Answer.Status);
		Check.Equal("FarmerOtp_SwitchOn_SenderAmbiguous_502: same body as the old path", old.Answer.Body, neu.Answer.Body);
		Check.Equal("FarmerOtp_SwitchOn_SenderAmbiguous_502: tried once, never resent", 1, neu.Sms.Calls.Count);
		Check.That("FarmerOtp_SwitchOn_SenderAmbiguous_502_RowUnknown: one row, Unknown", neu.Rows.Count == 1 && neu.Rows[0].Status == NotificationStatus.Unknown,
			string.Join(",", neu.Rows.Select(r => r.Status)));
		Check.That("FarmerOtp_SwitchOn_SenderAmbiguous_502: the challenge row stays", neu.HashBefore != "" && neu.HashBefore == neu.HashAfter);
		Check.That("FarmerOtp_SwitchOn_SenderAmbiguous_502: logs clean", neu.LogsClean);
	}

	/// <summary>Owner's ruling: SendNowAsync throwing is answered as a failed SMS (502), never by the old sender.</summary>
	private static async Task FarmerOtp_SwitchOn_SendNowThrows_502_NoFallback(string cs)
	{
		var old = await FailedSend(cs, on: false, SmsSendResult.Fail(SmsFailureKind.Rejected, "no"));
		foreach (var ex in new Exception[] { new InvalidOperationException("database down for 9876543210 code 123456"), new ArgumentException("rejected request") })
		{
			var name = $"FarmerOtp_SwitchOn_SendNowThrows_502_NoFallback ({ex.GetType().Name})";
			var throwing = new ThrowingNotifications(ex);
			using var fx = new Fx(cs, on: true, notifications: throwing);
			var a = await fx.RequestAsync();
			Check.Equal($"{name}: 502", 502, a.Status);
			Check.Equal($"{name}: same body as a failed SMS on the old path", old.Answer.Body, a.Body);
			Check.Equal($"{name}: SendNowAsync was called once", 1, throwing.Calls);
			Check.Equal($"{name}: the old sender is NOT called", 0, fx.Sms.Calls.Count);
			Check.That($"{name}: the challenge row stays (as after a failed SMS)", fx.Challenges().Count == 1 && fx.Challenges()[0].CodeHash.Length == 64);
			Check.That($"{name}: a warning names the exception type",
				fx.Logs.Lines.Any(l => l.StartsWith("Warning") && l.Contains(ex.GetType().Name)));
			Check.That($"{name}: the exception's own text is not logged", fx.Logs.Lines.All(l => !l.Contains(ex.Message)));
			Check.That($"{name}: logs clean", fx.LogsClean());
		}
	}

	private sealed record GateOutcome(int? Status, string Body, string RetryAfter, int Sends, int Rows);

	private static async Task<GateOutcome> Gate(string cs, bool on, string phone, string environment, Action<Fx> seed)
	{
		using var fx = new Fx(cs, on, phone: phone, environment: environment);
		seed(fx);
		var before = fx.Challenges().Count;
		var a = await fx.RequestAsync();
		return new GateOutcome(a.Status, a.Body, a.RetryAfter, fx.Sms.Calls.Count, fx.Outbox().Count + fx.Challenges().Count - before);
	}

	private static async Task FarmerOtp_SwitchOn_GatesUnchanged(string cs)
	{
		var gates = new (string Name, string Env, int Status, Action<Fx> Seed)[]
		{
			("Production + Log sender", "Production", 503, _ => { }),
			("second request inside 30 s", "Development", 429, fx => fx.SeedSends(TimeSpan.FromSeconds(10.5))),
			("sixth in an hour", "Development", 429, fx => fx.SeedSends(TimeSpan.FromMinutes(50.5), TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(10))),
			("staff number", "Development", 409, fx => fx.SeedStaffUser()),
		};
		foreach (var (name, env, status, seed) in gates)
		{
			var phone = Fx.NewPhone();
			var off = await Gate(cs, on: false, phone, env, seed);
			var neu = await Gate(cs, on: true, phone, env, seed);
			var n = $"FarmerOtp_SwitchOn_GatesUnchanged ({name})";
			Check.Equal($"{n}: status", status, neu.Status);
			Check.Equal($"{n}: identical to the switch-off run", off, neu);
			Check.Equal($"{n}: no send", 0, neu.Sends);
			Check.Equal($"{n}: no notification row and no new code row", 0, neu.Rows);
		}
	}

	private static async Task FarmerOtp_SwitchOn_DispatcherDisabled_StillSends(string cs)
	{
		using var fx = new Fx(cs, on: true, options: new NotificationOptions { DispatcherEnabled = false });
		var a = await fx.RequestAsync();
		Check.Equal("FarmerOtp_SwitchOn_DispatcherDisabled_StillSends: 200", 200, a.Status);
		Check.Equal("FarmerOtp_SwitchOn_DispatcherDisabled_StillSends: sent inline", 1, fx.Sms.Calls.Count);
		Check.That("FarmerOtp_SwitchOn_DispatcherDisabled_StillSends: row Sent", fx.Outbox() is [{ Status: NotificationStatus.Sent }]);
	}

	private static async Task FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502(string cs)
	{
		using var fx = new Fx(cs, on: true, options: new NotificationOptions { ChannelEnabled = new() { ["Sms"] = false } });
		var a = await fx.RequestAsync();
		Check.Equal("FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502: 502 (switching the module on needs Notifications:ChannelEnabled:Sms)", 502, a.Status);
		Check.That("FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502: the old message", a.Body.Contains(SmsFailedBody));
		Check.Equal("FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502: nothing sent", 0, fx.Sms.Calls.Count);
		Check.That("FarmerOtp_SwitchOn_SmsChannelSwitchedOff_502: row Skipped", fx.Outbox() is [{ Status: NotificationStatus.Skipped }]);
	}
}
