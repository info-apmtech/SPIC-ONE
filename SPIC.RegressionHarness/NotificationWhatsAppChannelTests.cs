using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>WhatsApp channel outcome mapping and delivery receipts, over a fake IWhatsAppService and an InMemory database.</summary>
internal static class NotificationWhatsAppChannelTests
{
	private const string Real = "919876543210";

	public static void Run()
	{
		Console.WriteLine("Notification WhatsApp channel");

		WhatsApp_Template_Sent_StoresWamid();
		WhatsApp_NoTemplate_NoFreeTextFlag_IsPermanent();
		WhatsApp_FreeText_WhenAllowed();
		WhatsApp_429_AndRateCodes_AreRetryable();
		WhatsApp_Http500_Throws_SoTheRowBecomesUnknown();
		WhatsApp_Http500WithRateLimitCode_IsRetryable();
		WhatsApp_NoStatusFailure_Throws_SoTheRowBecomesUnknown();
		WhatsApp_ServiceThrows_Throws();
		WhatsApp_EmptyRecipient_IsInvalidRecipient_WithoutCallingService();
		WhatsApp_EmptyTemplateName_IsPermanent_WithoutCallingService();
		WhatsApp_FreeTextEmptyBody_IsPermanent_WithoutCallingService();
		WhatsApp_ProviderMessage_IsTruncatedTo500();
		WhatsApp_NotOnWhatsApp_IsInvalidRecipient();
		WhatsApp_Other400_IsPermanent();
		WhatsApp_ResendAfterCrash_IsFalse();
		WhatsApp_IsConfigured_MirrorsCanSend();
		Channel_NotAttempted_IsRetryable();
		Channel_ServiceResolutionFailure_IsRetryable();
		Channel_NoStatusWithoutNotAttempted_StillThrows();
		Codes_EveryRetryableCode_IsRetryableWhateverTheHttpStatus();
		Code131048_IsPermanent();
		Code131049_IsPermanent();
		Receipt_Delivered_Then_Read_MovesForward();
		Receipt_DeliveredAfterRead_ChangesNothing();
		Receipt_Failed_RecordsError();
		Receipt_MovesUnknownRowToDelivered();
		Receipt_UnknownMessageId_IsIgnored();
		Receipt_OtherStatuses_AreNotMoved_AndNeverThrows();
	}

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class FakeWhatsApp : IWhatsAppService
	{
		public readonly List<WhatsAppTemplateMessageRequest> Templates = new();
		public readonly List<WhatsAppTextMessageRequest> Texts = new();
		public WhatsAppMessageResponse Result = WhatsAppMessageResponse.Ok("wamid.TEST", 200);
		public bool Throw;
		public bool CancelOnSend;
		public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default)
		{
			Texts.Add(request);
			return Task.FromResult(Result);
		}
		public Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
		{
			Templates.Add(request);
			if (CancelOnSend) throw new OperationCanceledException();
			if (Throw) throw new HttpRequestException("boom");
			return Task.FromResult(Result);
		}
	}

	private sealed class Fx
	{
		private readonly string _dbName = Guid.NewGuid().ToString();
		public readonly FakeWhatsApp Meta = new();
		public readonly ServiceProvider Services;
		public readonly WhatsAppChannel Channel;
		public readonly WhatsAppReceiptHandler Handler;

		public Fx(WhatsAppOptions? options = null)
		{
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			services.AddScoped<IWhatsAppService>(_ => Meta);
			Services = services.BuildServiceProvider();
			var scopes = Services.GetRequiredService<IServiceScopeFactory>();
			Channel = new WhatsAppChannel(scopes, new Monitor<WhatsAppOptions>(options ?? Configured()), NullLogger<WhatsAppChannel>.Instance);
			Handler = new WhatsAppReceiptHandler(scopes, NullLogger<WhatsAppReceiptHandler>.Instance);
		}

		public static WhatsAppOptions Configured() => new() { AccessToken = "tok", PhoneNumberId = "123", ApiVersion = "v21.0" };

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public string AddRow(NotificationStatus status, string wamid, string? errorCode = null, string? errorMessage = null)
		{
			using var db = NewDb();
			db.NotificationMessages.Add(new NotificationMessage
			{
				Id = Guid.NewGuid(), Channel = NotificationChannelKind.WhatsApp, Recipient = "XXXXXX3210", Body = "hello",
				Status = status, ProviderMessageId = wamid, ErrorCode = errorCode, ErrorMessage = errorMessage, SourceModule = "t", CreatedAt = DateTime.UtcNow,
			});
			db.SaveChanges();
			return wamid;
		}

		public NotificationMessage Row(string wamid)
		{
			using var db = NewDb();
			return db.NotificationMessages.AsNoTracking().Single(m => m.ProviderMessageId == wamid);
		}
	}

	private static NotificationDelivery Delivery(NotificationPayload payload, string body = "free body") => DeliveryTo(Real, payload, body);

	private static NotificationDelivery DeliveryTo(string recipient, NotificationPayload payload, string body = "free body") =>
		new(new NotificationMessage { Id = Guid.NewGuid(), Channel = NotificationChannelKind.WhatsApp, Recipient = "XXXXXX3210", Body = body },
			recipient, payload, Array.Empty<NotificationAttachment>(), null);

	private static NotificationPayload Template() =>
		new() { WhatsAppTemplate = new WhatsAppTemplateInput("booking_ok", "en", new List<string> { "A", "B" }) };

	private static ChannelSendResult Send(Fx fx, NotificationPayload p) => fx.Channel.SendAsync(Delivery(p), CancellationToken.None).GetAwaiter().GetResult();

	private static ChannelOutcome OutcomeFor(WhatsAppMessageResponse r)
	{
		var fx = new Fx { Meta = { Result = r } };
		return Send(fx, Template()).Outcome;
	}

	private static void WhatsApp_Template_Sent_StoresWamid()
	{
		var fx = new Fx();
		var r = Send(fx, Template());
		Check.Equal("WA template: outcome Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("WA template: wamid returned", "wamid.TEST", r.ProviderMessageId);
		Check.Equal("WA template: one template call", 1, fx.Meta.Templates.Count);
		var t = fx.Meta.Templates[0];
		Check.Equal("WA template: sent to the real number, not the masked one", Real, t.To);
		Check.That("WA template: name, language and parameters",
			t.TemplateName == "booking_ok" && t.LanguageCode == "en" && t.BodyParameters.SequenceEqual(new[] { "A", "B" }));
		Check.Equal("WA template: no text call", 0, fx.Meta.Texts.Count);
	}

	private static void WhatsApp_NoTemplate_NoFreeTextFlag_IsPermanent()
	{
		var fx = new Fx();
		var r = Send(fx, new NotificationPayload());
		Check.Equal("WA no template: PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.That("WA no template: nothing sent", fx.Meta.Templates.Count == 0 && fx.Meta.Texts.Count == 0);
		Check.That("WA no template: says template required", (r.ErrorMessage ?? "").Contains("template required", StringComparison.OrdinalIgnoreCase));
	}

	private static void WhatsApp_FreeText_WhenAllowed()
	{
		var fx = new Fx();
		var r = Send(fx, new NotificationPayload { AllowWhatsAppFreeText = true });
		Check.Equal("WA free text: Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("WA free text: one text call", 1, fx.Meta.Texts.Count);
		Check.That("WA free text: real number and message body", fx.Meta.Texts[0].To == Real && fx.Meta.Texts[0].Body == "free body");
		Check.Equal("WA free text: no template call", 0, fx.Meta.Templates.Count);
	}

	private static void WhatsApp_Http500_Throws_SoTheRowBecomesUnknown()
	{
		foreach (var status in new[] { 500, 502, 503, 504 })
		{
			var fx = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("upstream error at graph.facebook.com", status) } };
			var ex = SendThrows(fx, Template());
			Check.That($"WA HTTP {status} without a retryable code throws IOException (no clear answer, like SMS)", ex is IOException, ex?.GetType().Name ?? "no exception");
			Check.That($"WA HTTP {status} exception is the generic no-clear-answer one",
				ex != null && ex.Message == "WhatsApp send had no clear provider answer." && !ex.Message.Contains("graph.facebook.com"));
		}
		var other = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("server", 500, 190) } };
		Check.That("WA HTTP 500 with a non-retryable code still throws", SendThrows(other, Template()) is IOException);
	}

	private static void WhatsApp_Http500WithRateLimitCode_IsRetryable()
	{
		foreach (var code in new[] { 130429, 131056, 131000, 133004 })
			Check.Equal($"WA HTTP 500 carrying code {code} is retryable (the code check comes first)", ChannelOutcome.RetryableFailure,
				OutcomeFor(WhatsAppMessageResponse.Fail("rate", 500, code)));
		Check.Equal("WA HTTP 503 carrying 133004 is retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("down", 503, 133004)));
	}

	private static void WhatsApp_429_AndRateCodes_AreRetryable()
	{
		Check.Equal("WA 429 retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("slow down", 429)));
		Check.Equal("WA 130429 rate limit retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("rate", 400, 130429)));
		Check.Equal("WA 131056 pair rate limit retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("rate", 400, 131056)));
		Check.Equal("WA 131000 generic retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("generic", 400, 131000)));
		Check.Equal("WA 133004 server unavailable retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("down", 400, 133004)));
	}

	private static Exception? SendThrows(Fx fx, NotificationPayload p, CancellationToken ct = default)
	{
		try { fx.Channel.SendAsync(Delivery(p), ct).GetAwaiter().GetResult(); return null; }
		catch (Exception ex) { return ex; }
	}

	private static void WhatsApp_NoStatusFailure_Throws_SoTheRowBecomesUnknown()
	{
		foreach (var msg in new[] { "The WhatsApp request timed out.", "Could not reach WhatsApp." })
		{
			var fx = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail(msg) } };
			var ex = SendThrows(fx, Template());
			Check.That($"WA no-status failure '{msg}' throws IOException", ex is IOException);
			Check.That("WA no-status exception text has no provider text, number or token",
				ex != null && !ex.Message.Contains(msg) && !ex.Message.Contains(Real) && !ex.Message.Contains("tok"));
		}
	}

	private static void WhatsApp_ServiceThrows_Throws()
	{
		var fx = new Fx { Meta = { Throw = true } };
		var ex = SendThrows(fx, Template());
		Check.That("WA service exception becomes IOException", ex is IOException);
		Check.That("WA service exception text is generic", ex != null && !ex.Message.Contains("boom") && !ex.Message.Contains(Real));
		var cts = new CancellationTokenSource();
		cts.Cancel();
		var cancelFx = new Fx { Meta = { CancelOnSend = true } };
		var c = SendThrows(cancelFx, Template(), cts.Token);
		Check.That("WA caller cancellation is rethrown as cancellation", c is OperationCanceledException);
	}

	private static void WhatsApp_EmptyRecipient_IsInvalidRecipient_WithoutCallingService()
	{
		foreach (var bad in new[] { "", "   ", "12345", "98765abc4321", "1234567890123456" })
		{
			var fx = new Fx();
			var r = fx.Channel.SendAsync(DeliveryTo(bad, Template()), CancellationToken.None).GetAwaiter().GetResult();
			Check.That($"WA bad recipient '{bad}' is InvalidRecipient, service not called",
				r.Outcome == ChannelOutcome.InvalidRecipient && fx.Meta.Templates.Count == 0 && fx.Meta.Texts.Count == 0);
		}
	}

	private static void WhatsApp_EmptyTemplateName_IsPermanent_WithoutCallingService()
	{
		var fx = new Fx();
		var p = new NotificationPayload { WhatsAppTemplate = new WhatsAppTemplateInput("  ", "en", new List<string>()) };
		var r = Send(fx, p);
		Check.That("WA empty template name is Permanent, service not called", r.Outcome == ChannelOutcome.PermanentFailure && fx.Meta.Templates.Count == 0);
	}

	private static void WhatsApp_FreeTextEmptyBody_IsPermanent_WithoutCallingService()
	{
		var fx = new Fx();
		var r = fx.Channel.SendAsync(Delivery(new NotificationPayload { AllowWhatsAppFreeText = true }, ""), CancellationToken.None).GetAwaiter().GetResult();
		Check.That("WA free text empty body is Permanent, service not called", r.Outcome == ChannelOutcome.PermanentFailure && fx.Meta.Texts.Count == 0);
	}

	private static void WhatsApp_ProviderMessage_IsTruncatedTo500()
	{
		var fx = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail(new string('x', 900), 400, 132000) } };
		var r = Send(fx, Template());
		Check.Equal("WA provider message truncated to 500", 500, r.ErrorMessage?.Length ?? -1);
	}

	private static void WhatsApp_NotOnWhatsApp_IsInvalidRecipient()
	{
		Check.Equal("WA 131026 invalid recipient", ChannelOutcome.InvalidRecipient, OutcomeFor(WhatsAppMessageResponse.Fail("undeliverable", 400, 131026)));
		Check.Equal("WA 131021 invalid recipient", ChannelOutcome.InvalidRecipient, OutcomeFor(WhatsAppMessageResponse.Fail("same as sender", 400, 131021)));
		var fx = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("undeliverable", 400, 131026) } };
		var r = Send(fx, Template());
		Check.Equal("WA invalid recipient keeps the code", "131026", r.ErrorCode);
	}

	private static void WhatsApp_Other400_IsPermanent()
	{
		Check.Equal("WA 132001 template missing permanent", ChannelOutcome.PermanentFailure, OutcomeFor(WhatsAppMessageResponse.Fail("no template", 404, 132001)));
		Check.Equal("WA 132000 param count permanent", ChannelOutcome.PermanentFailure, OutcomeFor(WhatsAppMessageResponse.Fail("params", 400, 132000)));
		Check.Equal("WA 401 permanent", ChannelOutcome.PermanentFailure, OutcomeFor(WhatsAppMessageResponse.Fail("auth", 401, 190)));
		var fx = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("bad", 400, 132000) } };
		var r = Send(fx, Template());
		Check.That("WA permanent keeps code and message", r.ErrorCode == "132000" && r.ErrorMessage == "bad");
		Check.That("WA error text never carries the token", !(r.ErrorMessage ?? "").Contains("tok"));
	}

	private static void Channel_NotAttempted_IsRetryable()
	{
		var fx = new Fx { Meta = { Result = new WhatsAppMessageResponse { Success = false, ErrorMessage = "Could not reach the WhatsApp API.", NotAttempted = true } } };
		var r = Send(fx, Template());
		Check.Equal("NotAttempted response is retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("NotAttempted code", "NotAttempted", r.ErrorCode);
		Check.That("the error text carries no number", !(r.ErrorMessage ?? "").Contains(Real));
		var text = new Fx { Meta = { Result = new WhatsAppMessageResponse { Success = false, ErrorMessage = "x", NotAttempted = true } } };
		Check.Equal("free text NotAttempted is retryable too", ChannelOutcome.RetryableFailure, Send(text, new NotificationPayload { AllowWhatsAppFreeText = true }).Outcome);
		var withStatus = new Fx { Meta = { Result = new WhatsAppMessageResponse { Success = false, HttpStatusCode = 500, NotAttempted = true } } };
		Check.Equal("NotAttempted wins over an HTTP 500", ChannelOutcome.RetryableFailure, Send(withStatus, Template()).Outcome);
	}

	private sealed class NoServiceProvider : IServiceScopeFactory
	{
		public int Creates;
		public IServiceScope CreateScope() { Creates++; throw new ObjectDisposedException("container"); }
	}

	private static void Channel_ServiceResolutionFailure_IsRetryable()
	{
		// the scope cannot be created: nothing was called, so nothing can have been sent
		var noScope = new NoServiceProvider();
		var ch = new WhatsAppChannel(noScope, new Monitor<WhatsAppOptions>(Fx.Configured()), NullLogger<WhatsAppChannel>.Instance);
		var r = ch.SendAsync(Delivery(Template()), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("scope creation failure is retryable", ChannelOutcome.RetryableFailure, r.Outcome);
		Check.Equal("scope creation failure code", "NotAttempted", r.ErrorCode);
		Check.Equal("scope creation attempted once", 1, noScope.Creates);

		// the service is not registered
		var empty = new ServiceCollection().BuildServiceProvider();
		var ch2 = new WhatsAppChannel(empty.GetRequiredService<IServiceScopeFactory>(), new Monitor<WhatsAppOptions>(Fx.Configured()), NullLogger<WhatsAppChannel>.Instance);
		var r2 = ch2.SendAsync(Delivery(Template()), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("unresolvable IWhatsAppService is retryable", ChannelOutcome.RetryableFailure, r2.Outcome);
		Check.Equal("unresolvable code", "NotAttempted", r2.ErrorCode);

		// a failure DURING the call still throws (Unknown)
		var during = new Fx { Meta = { Throw = true } };
		Check.That("a throw during the call is still no clear answer", SendThrows(during, Template()) is IOException);
	}

	private static void Channel_NoStatusWithoutNotAttempted_StillThrows()
	{
		var fx = new Fx { Meta = { Result = new WhatsAppMessageResponse { Success = false, ErrorMessage = "The WhatsApp API request timed out." } } };
		Check.That("no status and not NotAttempted throws IOException", SendThrows(fx, Template()) is IOException);
		var fx2 = new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("Could not reach the WhatsApp API.") } };
		Check.That("an unmarked 'could not reach' still throws", SendThrows(fx2, Template()) is IOException);
	}

	private static void Codes_EveryRetryableCode_IsRetryableWhateverTheHttpStatus()
	{
		foreach (var code in new[] { 130429, 131056, 131000, 133004, 131016, 2, 4, 80007 })
			foreach (var http in new[] { 400, 500, 503 })
				Check.Equal($"WA code {code} with HTTP {http} is retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("x", http, code)));
		Check.Equal("WA code 2 with HTTP 500 is retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("service", 500, 2)));
		Check.Equal("WA code 131016 with HTTP 503 is retryable", ChannelOutcome.RetryableFailure, OutcomeFor(WhatsAppMessageResponse.Fail("service", 503, 131016)));
	}

	private static void Code131048_IsPermanent()
	{
		Check.Equal("WA 131048 with HTTP 400 is permanent (a quality restriction, no retry advice)", ChannelOutcome.PermanentFailure,
			OutcomeFor(WhatsAppMessageResponse.Fail("spam", 400, 131048)));
		Check.That("WA 131048 with HTTP 500 is no longer made retryable by its code", SendThrows(new Fx { Meta = { Result = WhatsAppMessageResponse.Fail("spam", 500, 131048) } }, Template()) is IOException);
	}

	private static void Code131049_IsPermanent() =>
		Check.Equal("WA 131049 is permanent (Meta: wait 24 hours)", ChannelOutcome.PermanentFailure, OutcomeFor(WhatsAppMessageResponse.Fail("ecosystem", 400, 131049)));

	private static void WhatsApp_ResendAfterCrash_IsFalse()
	{
		Check.Equal("WA kind", NotificationChannelKind.WhatsApp, new Fx().Channel.Kind);
		Check.Equal("WA ResendAfterCrash false", false, new Fx().Channel.ResendAfterCrash);
	}

	private static void WhatsApp_IsConfigured_MirrorsCanSend()
	{
		Check.Equal("WA configured", true, new Fx().Channel.IsConfigured);
		Check.Equal("WA not configured without token", false, new Fx(new WhatsAppOptions { PhoneNumberId = "1", ApiVersion = "v21.0" }).Channel.IsConfigured);
	}

	private static WhatsAppStatusUpdate Update(string id, WhatsAppDeliveryState s, DateTimeOffset? at = null, int? code = null, string? msg = null) =>
		new(id, Real, s, at, code, msg);

	private static void Apply(Fx fx, WhatsAppStatusUpdate u) => fx.Handler.OnStatusUpdatedAsync(u, CancellationToken.None).GetAwaiter().GetResult();

	private static void Receipt_Delivered_Then_Read_MovesForward()
	{
		var fx = new Fx();
		var id = fx.AddRow(NotificationStatus.Sent, "wamid.A");
		var t1 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
		var t2 = t1.AddMinutes(3);
		Apply(fx, Update(id, WhatsAppDeliveryState.Delivered, t1));
		var r = fx.Row(id);
		Check.That("Receipt: Delivered status and time", r.Status == NotificationStatus.Delivered && r.DeliveredAt == t1.UtcDateTime);
		Apply(fx, Update(id, WhatsAppDeliveryState.Read, t2));
		r = fx.Row(id);
		Check.That("Receipt: Read status and time, delivered time kept", r.Status == NotificationStatus.Read && r.ReadAt == t2.UtcDateTime && r.DeliveredAt == t1.UtcDateTime);

		var id2 = fx.AddRow(NotificationStatus.Sent, "wamid.B");
		Apply(fx, Update(id2, WhatsAppDeliveryState.Read, t2));
		var r2 = fx.Row(id2);
		Check.That("Receipt: Read straight from Sent fills DeliveredAt", r2.Status == NotificationStatus.Read && r2.DeliveredAt == t2.UtcDateTime && r2.ReadAt == t2.UtcDateTime);
	}

	private static void Receipt_DeliveredAfterRead_ChangesNothing()
	{
		var fx = new Fx();
		var id = fx.AddRow(NotificationStatus.Sent, "wamid.C");
		var t = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
		Apply(fx, Update(id, WhatsAppDeliveryState.Read, t));
		var before = fx.Row(id);
		Apply(fx, Update(id, WhatsAppDeliveryState.Delivered, t.AddMinutes(9)));
		var after = fx.Row(id);
		Check.That("Receipt: late Delivered after Read changes nothing", after.Status == NotificationStatus.Read && after.DeliveredAt == before.DeliveredAt && after.ReadAt == before.ReadAt);
		Apply(fx, Update(id, WhatsAppDeliveryState.Failed, t, 131026, "x"));
		Check.Equal("Receipt: Failed after Read changes nothing", NotificationStatus.Read, fx.Row(id).Status);

		var id2 = fx.AddRow(NotificationStatus.Sent, "wamid.D");
		Apply(fx, Update(id2, WhatsAppDeliveryState.Delivered, t));
		Apply(fx, Update(id2, WhatsAppDeliveryState.Sent, t));
		Apply(fx, Update(id2, WhatsAppDeliveryState.Delivered, t.AddMinutes(1)));
		Check.That("Receipt: repeat Delivered and Sent leave Delivered alone", fx.Row(id2).Status == NotificationStatus.Delivered && fx.Row(id2).DeliveredAt == t.UtcDateTime);
		Apply(fx, Update(id2, WhatsAppDeliveryState.Failed, t, 131026, "x"));
		Check.Equal("Receipt: Failed after Delivered changes nothing", NotificationStatus.Delivered, fx.Row(id2).Status);
	}

	private static void Receipt_Failed_RecordsError()
	{
		var fx = new Fx();
		var id = fx.AddRow(NotificationStatus.Sent, "wamid.E");
		Apply(fx, Update(id, WhatsAppDeliveryState.Failed, null, 131026, "Message undeliverable"));
		var r = fx.Row(id);
		Check.That("Receipt: Failed status", r.Status == NotificationStatus.Failed);
		Check.Equal("Receipt: error code recorded", "131026", r.ErrorCode);
		Check.Equal("Receipt: error message recorded", "Message undeliverable", r.ErrorMessage);
		Check.That("Receipt: recipient not added to the row text", !(r.ErrorMessage ?? "").Contains(Real));
	}

	private static void Receipt_MovesUnknownRowToDelivered()
	{
		var fx = new Fx();
		var id = fx.AddRow(NotificationStatus.Unknown, "wamid.F", "Exception", "no answer");
		Apply(fx, Update(id, WhatsAppDeliveryState.Delivered, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)));
		Check.Equal("Receipt: Unknown row moves to Delivered", NotificationStatus.Delivered, fx.Row(id).Status);
		Check.That("Receipt: Unknown to Delivered clears the error", fx.Row(id).ErrorCode == null && fx.Row(id).ErrorMessage == null);
		var idR = fx.AddRow(NotificationStatus.Unknown, "wamid.F2", "Exception", "no answer");
		Apply(fx, Update(idR, WhatsAppDeliveryState.Read, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)));
		Check.That("Receipt: Unknown to Read clears the error", fx.Row(idR).Status == NotificationStatus.Read && fx.Row(idR).ErrorCode == null && fx.Row(idR).ErrorMessage == null);
		var id2 = fx.AddRow(NotificationStatus.Unknown, "wamid.G");
		Apply(fx, Update(id2, WhatsAppDeliveryState.Failed, null, 131000, "boom"));
		Check.Equal("Receipt: Unknown row moves to Failed", NotificationStatus.Failed, fx.Row(id2).Status);
	}

	private static void Receipt_UnknownMessageId_IsIgnored()
	{
		var fx = new Fx();
		fx.AddRow(NotificationStatus.Sent, "wamid.H");
		var threw = false;
		try
		{
			Apply(fx, Update("wamid.NOPE", WhatsAppDeliveryState.Delivered));
			Apply(fx, Update("", WhatsAppDeliveryState.Delivered));
		}
		catch { threw = true; }
		Check.That("Receipt: unknown or empty message id is ignored without error", !threw);
		Check.Equal("Receipt: other rows untouched", NotificationStatus.Sent, fx.Row("wamid.H").Status);
	}

	private static void Receipt_OtherStatuses_AreNotMoved_AndNeverThrows()
	{
		var fx = new Fx();
		foreach (var s in new[] { NotificationStatus.Failed, NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired, NotificationStatus.Queued, NotificationStatus.Sending })
		{
			var id = fx.AddRow(s, "wamid.S" + (int)s);
			Apply(fx, Update(id, WhatsAppDeliveryState.Delivered, DateTimeOffset.UtcNow));
			Apply(fx, Update(id, WhatsAppDeliveryState.Read, DateTimeOffset.UtcNow));
			Check.Equal($"Receipt: {s} row not moved by Delivered/Read", s, fx.Row(id).Status);
		}
		var failedId = fx.AddRow(NotificationStatus.Queued, "wamid.Q");
		Apply(fx, Update(failedId, WhatsAppDeliveryState.Failed, null, 1, "x"));
		Check.Equal("Receipt: Failed receipt does not touch a Queued row", NotificationStatus.Queued, fx.Row(failedId).Status);

		// A broken database must not throw into the webhook endpoint.
		var broken = new ServiceCollection();
		broken.AddScoped<AppDbContext>(_ => throw new InvalidOperationException("db down"));
		var handler = new WhatsAppReceiptHandler(broken.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<WhatsAppReceiptHandler>.Instance);
		var threw = false;
		try
		{
			handler.OnStatusUpdatedAsync(Update("wamid.X", WhatsAppDeliveryState.Delivered), CancellationToken.None).GetAwaiter().GetResult();
			handler.OnMessageReceivedAsync(new WhatsAppIncomingMessage("id", Real, "text", null, "hi", true), CancellationToken.None).GetAwaiter().GetResult();
		}
		catch { threw = true; }
		Check.That("Receipt: handler never throws when the database fails", !threw);
	}
}
