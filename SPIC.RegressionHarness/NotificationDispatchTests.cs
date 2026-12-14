using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Recipients;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>
/// Notification dispatch: retry arithmetic, the processor's outcome table and send-now, over an InMemory
/// <see cref="AppDbContext"/> and fake channels. A claim is simulated by setting <c>Sending</c> and incrementing
/// <c>AttemptCount</c>, as the real queue does; the fenced record and release go through <see cref="InMemoryQueue"/>,
/// a double with the same conditions as the SQL. The real SQL is covered by <see cref="NotificationQueuePostgresTests"/>.
/// </summary>
internal static class NotificationDispatchTests
{
	public static void Run()
	{
		Console.WriteLine("Notification dispatch");

		Retry_FirstFiveFailuresReschedule();
		Retry_SixthFailureIsNull();
		Retry_ReadsMaxRetriesFromOptions();
		Process_Sent_RecordsProviderIdAndClearsAttachmentContent();
		Process_Retryable_RequeuesWithDelay();
		Process_AfterFiveRetries_IsNotSent();
		Process_Permanent_IsFailed();
		Process_InvalidRecipient_DeactivatesDevice();
		Process_ChannelDisabled_IsSkipped();
		Process_NoPluginForKind_IsSkipped();
		Process_ChannelThrows_IsRetryable_AndDoesNotThrow();
		Process_NonResendableChannelThrows_IsUnknown_AndDoesNotThrow();
		Process_NonResendableChannelReturnsRetryable_IsRequeued();
		Process_RowChangedOrDeleted_DoesNotThrow();
		Process_LostClaim_DoesNotSend();
		Processor_ClaimLostWhenRequeueCountDiffers();
		Process_Unstarted_IsReleased();
		Process_SendTimeout_Email_IsRetryable();
		Process_SendTimeout_WhatsApp_IsUnknown();
		Process_Expired_NotSent_ChannelNotCalled();
		SendNow_ReturnsProviderCode_AndStoresNoSecret();
		SensitiveRow_StoresNoBodyNoDataNoTemplateParametersNoAttachments();
		SendNow_NonSensitive_StoresRowAndFailureIsFailed();
		SendNow_MoreThanOneRecipient_Throws();
		SendNow_ErrorNeverContainsRealRecipientOrSecret();
		Enqueue_NotifiesSignalOnlyAfterOwnSave();
		Options_LockSecondsBelow30_IsTreatedAs30();
		Process_ShutdownDuringNonResendableSend_LetsItFinish_AndRecordsRealOutcome();
		Process_ShutdownDuringResendableSend_IsCancelled_AsRetryable();
		Dispatcher_BackoffDelay_DoublesAndCapsAt300s();
		Dispatcher_BackoffDelay_ResetsAfterSuccess();
		Dispatcher_QueueFailure_DoesNotStopTheLoop();
	}

	// ---- shutdown during a send -------------------------------------------------------------------

	/// <summary>A provider that answers after <paramref name="delayMs"/> unless its token is cancelled; records the token it got.</summary>
	private sealed class SlowChannel(NotificationChannelKind kind, int delayMs) : INotificationChannel
	{
		public NotificationChannelKind Kind => kind;
		public bool IsConfigured => true;
		public bool ResendAfterCrash => kind is not (NotificationChannelKind.Sms or NotificationChannelKind.WhatsApp);
		public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public CancellationToken Token;
		public int Calls;

		public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
		{
			Calls++;
			Token = ct;
			Started.TrySetResult();
			await Task.Delay(delayMs, ct);
			return Sent("slow-1");
		}
	}

	/// <summary>Claims and processes the row, cancelling the host token once the channel has started sending.</summary>
	private static void ProcessWithShutdownMidSend(Fx fx, SlowChannel channel, Guid id)
	{
		var claim = fx.Claim(id);
		using var host = new CancellationTokenSource();
		var run = fx.Processor.ProcessAsync(claim, host.Token);
		channel.Started.Task.Wait(TimeSpan.FromSeconds(10));
		host.Cancel(); // the host is stopping while the provider call is on the wire
		run.Wait(TimeSpan.FromSeconds(10));
	}

	private static void Process_ShutdownDuringNonResendableSend_LetsItFinish_AndRecordsRealOutcome()
	{
		foreach (var kind in new[] { NotificationChannelKind.WhatsApp, NotificationChannelKind.Sms })
		{
			var channel = new SlowChannel(kind, 300);
			using var fx = new Fx(null, channel);
			var id = fx.AddRow(kind);
			ProcessWithShutdownMidSend(fx, channel, id);
			var row = fx.Row(id);
			Check.That($"{kind} shutdown mid-send: the send finished and is recorded Sent, not Unknown",
				row.Status == NotificationStatus.Sent && row.ProviderMessageId == "slow-1", $"{row.Status} {row.ErrorMessage}");
			Check.That($"{kind} shutdown mid-send: the channel's token was not cancelled by the shutdown", !channel.Token.IsCancellationRequested);
			Check.Equal($"{kind} shutdown mid-send: sent once", 1, channel.Calls);
		}

		// A sensitive row on a resendable channel (Email) is never resent either, so it also finishes.
		var email = new SlowChannel(NotificationChannelKind.Email, 300);
		using var fx2 = new Fx(null, email);
		var sid = fx2.AddRow(NotificationChannelKind.Email, m => m.Sensitive = true);
		ProcessWithShutdownMidSend(fx2, email, sid);
		Check.That("sensitive Email shutdown mid-send: finished and recorded Sent", fx2.Row(sid).Status == NotificationStatus.Sent, fx2.Row(sid).Status.ToString());

		// The send timeout still bounds it.
		var hung = new FakeChannel(NotificationChannelKind.WhatsApp, _ => Sent(), hang: true);
		using var fx3 = new Fx(null, hung);
		fx3.Processor.SendTimeout = TimeSpan.FromMilliseconds(200);
		var hid = fx3.AddRow(NotificationChannelKind.WhatsApp);
		var claim = fx3.Claim(hid);
		using var host = new CancellationTokenSource();
		var sw = Stopwatch.StartNew();
		var run = fx3.Processor.ProcessAsync(claim, host.Token);
		host.Cancel();
		run.Wait(TimeSpan.FromSeconds(10));
		var hrow = fx3.Row(hid);
		Check.That("non-resendable hung send during shutdown: still cut off by the send timeout, Unknown",
			run.IsCompleted && hrow.Status == NotificationStatus.Unknown && hrow.ErrorMessage == NotificationProcessor.TimedOutReason && sw.ElapsedMilliseconds < 5000,
			$"{hrow.Status} {hrow.ErrorMessage} {sw.ElapsedMilliseconds} ms");
	}

	private static void Process_ShutdownDuringResendableSend_IsCancelled_AsRetryable()
	{
		var email = new SlowChannel(NotificationChannelKind.Email, 5000);
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var sw = Stopwatch.StartNew();
		ProcessWithShutdownMidSend(fx, email, id);
		var row = fx.Row(id);
		Check.That("Email shutdown mid-send: cancelled at once, not waited for", sw.ElapsedMilliseconds < 4000, $"{sw.ElapsedMilliseconds} ms");
		Check.That("Email shutdown mid-send: retryable, Queued for later, says shutdown",
			row.Status == NotificationStatus.Queued && row.ErrorCode == "timeout" && row.ErrorMessage!.Contains("shutdown"), $"{row.Status} {row.ErrorMessage}");
	}

	// ---- dispatcher loop: back-off ----------------------------------------------------------------

	private static void Dispatcher_BackoffDelay_DoublesAndCapsAt300s()
	{
		Check.Equal("back-off: no failure waits the poll interval", TimeSpan.FromSeconds(5), NotificationDispatcher.BackoffDelay(5, 0));
		Check.Equal("back-off: 1 failure => 10 s", TimeSpan.FromSeconds(10), NotificationDispatcher.BackoffDelay(5, 1));
		Check.Equal("back-off: 2 failures => 20 s", TimeSpan.FromSeconds(20), NotificationDispatcher.BackoffDelay(5, 2));
		Check.Equal("back-off: 5 failures => 160 s", TimeSpan.FromSeconds(160), NotificationDispatcher.BackoffDelay(5, 5));
		Check.Equal("back-off: 6 failures => capped at 300 s", TimeSpan.FromSeconds(300), NotificationDispatcher.BackoffDelay(5, 6));
		Check.Equal("back-off: 1000 failures => still 300 s (no overflow)", TimeSpan.FromSeconds(300), NotificationDispatcher.BackoffDelay(5, 1000));
		Check.Equal("back-off: a poll of 0 is treated as 1 s", TimeSpan.FromSeconds(2), NotificationDispatcher.BackoffDelay(0, 1));
		Check.Equal("back-off: a huge poll is capped at 300 s once failing", TimeSpan.FromSeconds(300), NotificationDispatcher.BackoffDelay(int.MaxValue, 1));
	}

	private static void Dispatcher_BackoffDelay_ResetsAfterSuccess()
	{
		var streak = new NotificationDispatcher.FailureStreak();
		Check.That("streak: the first failure is the first of its streak", streak.Fail());
		Check.That("streak: the second is not", !streak.Fail());
		Check.That("streak: nor the third", !streak.Fail());
		Check.Equal("streak: after 3 failures the wait is 40 s (poll 5)", TimeSpan.FromSeconds(40), streak.Delay(5));
		streak.Succeed();
		Check.Equal("streak: a good pass resets the wait to the poll interval", TimeSpan.FromSeconds(5), streak.Delay(5));
		Check.That("streak: the next failure starts a new streak", streak.Fail());
		Check.Equal("streak: ... waiting 10 s again", TimeSpan.FromSeconds(10), streak.Delay(5));
	}

	private sealed class ThrowsOnceMonitor(NotificationOptions value) : IOptionsMonitor<NotificationOptions>
	{
		private int _reads;
		public NotificationOptions CurrentValue => ++_reads == 1 ? throw new InvalidOperationException("Failed to convert configuration value 'abc' to Int32.") : value;
		public NotificationOptions Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<NotificationOptions, string?> listener) => null;
	}

	private sealed class FailingQueue(int failures, CancellationTokenSource stop) : INotificationQueue
	{
		public int RecoverCalls;
		public Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct)
		{
			if (++RecoverCalls <= failures) throw new InvalidOperationException("relation \"NotificationMessages\" does not exist");
			stop.Cancel(); // the first good pass ends the test
			return Task.FromResult(0);
		}
		public Task<IReadOnlyList<NotificationClaim>> ClaimBatchAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<NotificationClaim>>(Array.Empty<NotificationClaim>());
		public Task<bool> RecordAsync(NotificationClaim claim, ClaimOutcome outcome, CancellationToken ct) => throw new NotSupportedException();
		public Task<bool> ReleaseAsync(NotificationClaim claim, CancellationToken ct) => throw new NotSupportedException();
	}

	private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
	{
		public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, Exception? Exception, string Message)> Entries = new();
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
		public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			lock (Entries) Entries.Add((logLevel, exception, formatter(state, exception)));
		}
	}

	private static void Dispatcher_QueueFailure_DoesNotStopTheLoop()
	{
		using var stop = new CancellationTokenSource();
		var queue = new FailingQueue(failures: 2, stop);
		var services = new ServiceCollection();
		services.AddSingleton<INotificationQueue>(queue);
		using var provider = services.BuildServiceProvider();
		var log = new ListLogger<NotificationDispatcher>();
		// The first options read throws (a malformed Notifications__* value), then two passes fail in the queue.
		var dispatcher = new NotificationDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), new NotificationSignal(),
			new ThrowsOnceMonitor(new NotificationOptions { PollSeconds = 1 }), Array.Empty<INotificationChannel>(), log);
		var waits = new List<TimeSpan>();
		dispatcher.BackoffWait = (delay, _) => { lock (waits) waits.Add(delay); return Task.CompletedTask; };

		dispatcher.StartAsync(stop.Token).GetAwaiter().GetResult();
		var task = dispatcher.ExecuteTask!;
		bool finished;
		try { finished = task.Wait(TimeSpan.FromSeconds(15)); }
		catch (AggregateException) { finished = true; } // faulted: reported below
		if (!finished) stop.Cancel();
		Check.That("loop: a throwing options read and failing passes never fault the loop", finished && !task.IsFaulted,
			task.Exception?.InnerException?.Message ?? (finished ? null : "still running"));
		Check.Equal("loop: it went on to the good pass after two queue failures", 3, queue.RecoverCalls);
		Check.That("loop: the waits between failed passes back off (10 s from the default poll, then 4 s, 8 s at poll 1)",
			waits.SequenceEqual(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) }), string.Join(", ", waits));
		List<(Microsoft.Extensions.Logging.LogLevel Level, Exception? Exception, string Message)> entries;
		lock (log.Entries) entries = log.Entries.ToList();
		var errors = entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).ToList();
		var warnings = entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
		Check.That("loop: the first failure of the streak is one Error with the exception", errors.Count == 1 && errors[0].Exception != null, $"{errors.Count} error(s)");
		Check.That("loop: later failures are Warnings with the exception type only, one per pass",
			warnings.Count == 2 && warnings.All(w => w.Exception == null && w.Message.Contains(nameof(InvalidOperationException)) && !w.Message.Contains("does not exist")),
			string.Join(" | ", warnings.Select(w => w.Message)));
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	private sealed class FakeChannel(NotificationChannelKind kind, Func<NotificationDelivery, ChannelSendResult> send, bool configured = true, bool hang = false) : INotificationChannel
	{
		public NotificationChannelKind Kind => kind;
		public bool IsConfigured => configured;
		public bool ResendAfterCrash => kind is not (NotificationChannelKind.Sms or NotificationChannelKind.WhatsApp);
		public readonly List<NotificationDelivery> Deliveries = new();
		public int Calls => Deliveries.Count;

		public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
		{
			Deliveries.Add(delivery);
			if (hang) await Task.Delay(Timeout.Infinite, ct); // a provider that never answers
			return send(delivery);
		}
	}

	/// <summary>The fenced record and release of <see cref="PostgresNotificationQueue"/>, with the same conditions, over EF.</summary>
	private sealed class InMemoryQueue(AppDbContext db) : INotificationQueue
	{
		public Task<IReadOnlyList<NotificationClaim>> ClaimBatchAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct) =>
			throw new NotSupportedException("Claims are simulated in these tests.");

		public Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct) =>
			throw new NotSupportedException("Covered by the PostgreSQL tests.");

		public async Task<bool> RecordAsync(NotificationClaim claim, ClaimOutcome outcome, CancellationToken ct)
		{
			var row = await db.NotificationMessages.Include(m => m.Attachments).SingleOrDefaultAsync(m => m.Id == claim.Id, ct);
			if (row == null || row.AttemptCount != claim.AttemptCount || row.RequeueCount != claim.RequeueCount || row.Status is not (NotificationStatus.Sending or NotificationStatus.Unknown)) return false;
			var now = DateTime.UtcNow;
			row.Status = outcome.Status;
			row.LockedUntil = null;
			row.ErrorCode = outcome.ErrorCode;
			row.ErrorMessage = outcome.ErrorMessage;
			if (outcome.Status == NotificationStatus.Sent)
			{
				row.SentAt = now;
				row.ProviderMessageId = outcome.ProviderMessageId;
				foreach (var a in row.Attachments) a.Content = Array.Empty<byte>();
			}
			if (outcome.RetryAfter is { } delay) row.NextAttemptAt = now + delay;
			if (outcome.DeactivateDeviceId is { } deviceId && await db.NotificationDevices.SingleOrDefaultAsync(d => d.Id == deviceId && d.IsActive, ct) is { } device)
			{
				device.IsActive = false;
				device.DeactivatedAt = now;
				device.DeactivatedReason = outcome.DeactivatedReason;
			}
			await db.SaveChangesAsync(ct);
			return true;
		}

		public async Task<bool> ReleaseAsync(NotificationClaim claim, CancellationToken ct)
		{
			var row = await db.NotificationMessages.SingleOrDefaultAsync(m => m.Id == claim.Id, ct);
			if (row == null || row.AttemptCount != claim.AttemptCount || row.RequeueCount != claim.RequeueCount || row.Status != NotificationStatus.Sending) return false;
			row.Status = NotificationStatus.Queued;
			row.AttemptCount--;
			row.LockedUntil = null;
			await db.SaveChangesAsync(ct);
			return true;
		}
	}

	private static ChannelSendResult Sent(string id = "pm-1", string? code = null) => new(ChannelOutcome.Sent, id, ProviderGeneratedCode: code);

	private sealed class Fx : IDisposable
	{
		private readonly ServiceProvider _provider;
		private readonly string _dbName = Guid.NewGuid().ToString();
		public readonly NotificationOptions Options;
		public readonly NotificationSignal Signal = new();
		public readonly NotificationService Service;
		public readonly NotificationProcessor Processor;

		public Fx(NotificationOptions? options = null, params INotificationChannel[] channels)
		{
			Options = options ?? new NotificationOptions();
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			foreach (var c in channels) services.AddSingleton(c);
			services.AddSingleton<IOptionsMonitor<NotificationOptions>>(new Monitor<NotificationOptions>(Options));
			services.AddLogging();
			services.AddScoped<INotificationQueue, InMemoryQueue>();
			services.AddScoped<NotificationProcessor>();
			_provider = services.BuildServiceProvider();
			var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
			Processor = new NotificationProcessor(scopes, channels, new Monitor<NotificationOptions>(Options), NullLogger<NotificationProcessor>.Instance);
			Service = new NotificationService(scopes, new NoAudience(), new NotificationContactResolver(new Monitor<SPIC.WhatsApp.Models.WhatsAppOptions>(new SPIC.WhatsApp.Models.WhatsAppOptions())),
				new Monitor<SPIC.WhatsApp.Models.WhatsAppOptions>(new SPIC.WhatsApp.Models.WhatsAppOptions()), new Monitor<NotificationOptions>(Options), Signal, NullLogger<NotificationService>.Instance);
		}

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public NotificationMessage Row(Guid id) { using var db = NewDb(); return db.NotificationMessages.AsNoTracking().Include(m => m.Attachments).Single(m => m.Id == id); }

		public List<NotificationMessage> Rows() { using var db = NewDb(); return db.NotificationMessages.AsNoTracking().Include(m => m.Attachments).ToList(); }

		public void Seed(Action<AppDbContext> seed) { using var db = NewDb(); seed(db); db.SaveChanges(); }

		public Guid AddRow(NotificationChannelKind channel, Action<NotificationMessage>? configure = null)
		{
			var now = DateTime.UtcNow;
			var m = new NotificationMessage
			{
				Id = Guid.NewGuid(), Channel = channel, Recipient = channel == NotificationChannelKind.Email ? "a@x.com" : "919876543210",
				Title = "T", Body = "B", SourceModule = "Test", Status = NotificationStatus.Queued, NextAttemptAt = now, CreatedAt = now,
			};
			configure?.Invoke(m);
			Seed(db => db.NotificationMessages.Add(m));
			return m.Id;
		}

		/// <summary>What the queue's claim does: Sending, one more attempt, locked. Returns the claim (the fence).</summary>
		public NotificationClaim Claim(Guid id)
		{
			NotificationClaim claim = null!;
			Seed(db =>
			{
				var m = db.NotificationMessages.Single(x => x.Id == id);
				m.Status = NotificationStatus.Sending;
				m.AttemptCount++;
				m.LockedUntil = DateTime.UtcNow.AddMinutes(2);
				claim = new NotificationClaim(m.Id, m.Channel, m.AttemptCount, m.RequeueCount);
			});
			return claim;
		}

		public void Process(NotificationClaim claim, CancellationToken ct = default) => Processor.ProcessAsync(claim, ct).GetAwaiter().GetResult();

		public void ClaimAndProcess(Guid id) => Process(Claim(id));

		public void Dispose() => _provider.Dispose();
	}

	private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

	// ---- retry policy -----------------------------------------------------------------------------

	private static void Retry_FirstFiveFailuresReschedule()
	{
		var o = new NotificationOptions();
		var expected = new[] { 1, 5, 30, 120, 360 };
		for (var n = 1; n <= 5; n++)
			Check.Equal($"failure {n} => +{expected[n - 1]}m", (DateTime?)T0.AddMinutes(expected[n - 1]), RetryPolicy.NextAttempt(n, o, T0));
	}

	private static void Retry_SixthFailureIsNull() =>
		Check.That("failure 6 => no retry left", RetryPolicy.NextAttempt(6, new NotificationOptions(), T0) == null);

	private static void Retry_ReadsMaxRetriesFromOptions()
	{
		var two = new NotificationOptions { MaxRetries = 2 };
		Check.Equal("MaxRetries=2: failure 2 => +5m", (DateTime?)T0.AddMinutes(5), RetryPolicy.NextAttempt(2, two, T0));
		Check.That("MaxRetries=2: failure 3 => null", RetryPolicy.NextAttempt(3, two, T0) == null);

		var shortList = new NotificationOptions { MaxRetries = 7, RetryDelaysMinutes = new() { 2, 10 } };
		Check.Equal("configured delays replace the defaults (failure 1)", (DateTime?)T0.AddMinutes(2), RetryPolicy.NextAttempt(1, shortList, T0));
		Check.Equal("delays shorter than MaxRetries reuse the last (failure 5)", (DateTime?)T0.AddMinutes(10), RetryPolicy.NextAttempt(5, shortList, T0));
		Check.Equal("... and failure 7", (DateTime?)T0.AddMinutes(10), RetryPolicy.NextAttempt(7, shortList, T0));
		Check.That("MaxRetries=7: failure 8 => null", RetryPolicy.NextAttempt(8, shortList, T0) == null);
		Check.That("MaxRetries=0: the first failure is final", RetryPolicy.NextAttempt(1, new NotificationOptions { MaxRetries = 0 }, T0) == null);
	}

	// ---- processor --------------------------------------------------------------------------------

	private static void Process_Sent_RecordsProviderIdAndClearsAttachmentContent()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent("pm-42"));
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email, m =>
		{
			m.PayloadJson = "{\"ReplyToEmail\":\"r@x.com\",\"Cc\":[\"c@x.com\"]}";
			m.Attachments.Add(new NotificationAttachment { FileName = "a.pdf", ContentType = "application/pdf", Content = new byte[] { 1, 2, 3 } });
		});
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.Equal("status Sent", NotificationStatus.Sent, row.Status);
		Check.That("SentAt set", row.SentAt != null);
		Check.Equal("provider id kept", "pm-42", row.ProviderMessageId);
		Check.That("lock released", row.LockedUntil == null);
		Check.Equal("attachment row kept", 1, row.Attachments.Count);
		Check.Equal("attachment content deleted", 0, row.Attachments[0].Content.Length);
		var d = email.Deliveries.Single();
		Check.That("channel got the content, recipient and payload",
			d.Attachments.Single().Content.Length == 3 && d.Recipient == "a@x.com" && d.Payload.ReplyToEmail == "r@x.com" && d.Payload.Cc.Single() == "c@x.com" && d.SecretText == null);
	}

	private static void Process_Retryable_RequeuesWithDelay()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: new string('C', 80), ErrorMessage: new string('x', 1500)));
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var before = DateTime.UtcNow;
		fx.ClaimAndProcess(id);
		var after = DateTime.UtcNow;
		var row = fx.Row(id);
		Check.Equal("status Queued", NotificationStatus.Queued, row.Status);
		Check.That("next attempt in 1 minute", row.NextAttemptAt >= before.AddMinutes(1) && row.NextAttemptAt <= after.AddMinutes(1));
		Check.Equal("ErrorMessage truncated to the column", 1000, row.ErrorMessage!.Length);
		Check.Equal("ErrorCode truncated to the column", 50, row.ErrorCode!.Length);
		Check.That("lock released", row.LockedUntil == null);
		Check.Equal("AttemptCount untouched by the processor", 1, row.AttemptCount);
	}

	private static void Process_AfterFiveRetries_IsNotSent()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorMessage: "down"));
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var statuses = new List<NotificationStatus>();
		for (var i = 0; i < 6; i++) { fx.ClaimAndProcess(id); statuses.Add(fx.Row(id).Status); }
		Check.That("failures 1-5 requeue", statuses.Take(5).All(s => s == NotificationStatus.Queued));
		var row = fx.Row(id);
		Check.Equal("after the sixth attempt: NotSent", NotificationStatus.NotSent, row.Status);
		Check.Equal("AttemptCount 6", 6, row.AttemptCount);
		Check.Equal("channel called six times", 6, email.Calls);
	}

	private static void Process_Permanent_IsFailed()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "550", ErrorMessage: "rejected"));
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("Failed with the provider's reason", row.Status == NotificationStatus.Failed && row.ErrorCode == "550" && row.ErrorMessage == "rejected");
	}

	private static void Process_InvalidRecipient_DeactivatesDevice()
	{
		var fcm = new FakeChannel(NotificationChannelKind.Fcm, _ => new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "UNREGISTERED"));
		using var fx = new Fx(new NotificationOptions { ChannelEnabled = new() { ["Fcm"] = true } }, fcm);
		fx.Seed(db => db.NotificationDevices.AddRange(
			new NotificationDevice { Id = 7, UserId = "u1", Platform = NotificationDevicePlatform.Android, Token = "t7", TokenHash = "h7", IsActive = true },
			new NotificationDevice { Id = 8, UserId = "u1", Platform = NotificationDevicePlatform.Android, Token = "t8", TokenHash = "h8", IsActive = true }));
		var id = fx.AddRow(NotificationChannelKind.Fcm, m => { m.Recipient = "device:7"; m.DeviceId = 7; m.TargetUserId = "u1"; });
		fx.ClaimAndProcess(id);
		Check.Equal("row Failed", NotificationStatus.Failed, fx.Row(id).Status);
		using var db = fx.NewDb();
		var dev = db.NotificationDevices.Single(d => d.Id == 7);
		Check.That("device 7 deactivated with the reason", !dev.IsActive && dev.DeactivatedReason == "UNREGISTERED" && dev.DeactivatedAt != null);
		Check.That("device 8 untouched", db.NotificationDevices.Single(d => d.Id == 8).IsActive);
	}

	private static void Process_ChannelDisabled_IsSkipped()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		var wa = new FakeChannel(NotificationChannelKind.WhatsApp, _ => Sent(), configured: false);
		using var fx = new Fx(new NotificationOptions { ChannelEnabled = new() { ["Email"] = false } }, email, wa);
		var id = fx.AddRow(NotificationChannelKind.Email);
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("switched-off channel: Skipped, says which", row.Status == NotificationStatus.Skipped && row.ErrorMessage!.Contains("Email") && row.ErrorMessage.Contains("off"));
		Check.Equal("switched-off channel not called", 0, email.Calls);

		var waId = fx.AddRow(NotificationChannelKind.WhatsApp);
		fx.ClaimAndProcess(waId);
		var waRow = fx.Row(waId);
		Check.That("unconfigured channel: Skipped, says which", waRow.Status == NotificationStatus.Skipped && waRow.ErrorMessage!.Contains("WhatsApp") && waRow.ErrorMessage.Contains("not configured"));
		Check.Equal("unconfigured channel not called", 0, wa.Calls);
	}

	private static void Process_NoPluginForKind_IsSkipped()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		using var fx = new Fx(new NotificationOptions { ChannelEnabled = new() { ["Fcm"] = true } }, email);
		var id = fx.AddRow(NotificationChannelKind.Fcm, m => m.Recipient = "device:1");
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("no plug-in: Skipped, says which", row.Status == NotificationStatus.Skipped && row.ErrorMessage!.Contains("Fcm") && row.ErrorMessage.Contains("plug-in"));

		using var fx2 = new Fx(null, email);
		var off = fx2.AddRow(NotificationChannelKind.Apns, m => m.Recipient = "device:2");
		fx2.ClaimAndProcess(off);
		Check.That("push channels are off unless ChannelEnabled says so", fx2.Row(off).Status == NotificationStatus.Skipped && fx2.Row(off).ErrorMessage!.Contains("off"));
	}

	private static void Process_ChannelThrows_IsRetryable_AndDoesNotThrow()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => throw new InvalidOperationException("provider is down"));
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		Exception? thrown = null;
		try { fx.ClaimAndProcess(id); } catch (Exception ex) { thrown = ex; }
		Check.That("ProcessAsync does not throw", thrown == null, thrown?.Message);
		var row = fx.Row(id);
		Check.That("treated as retryable: Queued with a reason", row.Status == NotificationStatus.Queued && row.ErrorMessage != null && row.NextAttemptAt > DateTime.UtcNow);
	}

	private static void Process_NonResendableChannelThrows_IsUnknown_AndDoesNotThrow()
	{
		// Thrown, not returned: the provider may already have the message (e.g. an HTTP timeout after the request went out).
		var wa = new FakeChannel(NotificationChannelKind.WhatsApp, _ => throw new IOException("connection reset after send to 919876543210"));
		using var fx = new Fx(null, wa);
		var id = fx.AddRow(NotificationChannelKind.WhatsApp);
		Exception? thrown = null;
		try { fx.ClaimAndProcess(id); } catch (Exception ex) { thrown = ex; }
		Check.That("ProcessAsync does not throw", thrown == null, thrown?.Message);
		var row = fx.Row(id);
		Check.That("WhatsApp throw: Unknown, not resent, with the exception type",
			row.Status == NotificationStatus.Unknown && row.ErrorMessage!.StartsWith("Send failed without a clear provider answer; not resent automatically.") && row.ErrorMessage.Contains("IOException"), row.ErrorMessage);
		Check.That("the exception text (with the phone) is not stored", !row.ErrorMessage!.Contains("9876543210"));

		var email = new FakeChannel(NotificationChannelKind.Email, _ => throw new IOException("reset"));
		using var fx2 = new Fx(null, email);
		var r = new NotificationRequest { Title = "Reset", SourceModule = "Auth", Channels = new() { NotificationChannelKind.Email }, EmailAddresses = new() { "a@x.com" }, Sensitive = true };
		var result = fx2.Service.SendNowAsync(r, "s3cret").GetAwaiter().GetResult();
		Check.That("sensitive Email send-now that throws: Unknown, reported as failed",
			!result.Success && fx2.Rows().Single().Status == NotificationStatus.Unknown);
	}

	private static void Process_NonResendableChannelReturnsRetryable_IsRequeued()
	{
		var sms = new FakeChannel(NotificationChannelKind.Sms, _ => new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "429", ErrorMessage: "rate limited"));
		using var fx = new Fx(null, sms);
		var id = fx.AddRow(NotificationChannelKind.Sms);
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("Sms returned RetryableFailure: requeued (the channel says nothing was sent)",
			row.Status == NotificationStatus.Queued && row.ErrorCode == "429" && row.NextAttemptAt > DateTime.UtcNow);
	}

	private static void Process_RowChangedOrDeleted_DoesNotThrow()
	{
		Fx? fxRef = null;
		Guid target = default;
		var email = new FakeChannel(NotificationChannelKind.Email, _ =>
		{
			fxRef!.Seed(db => db.NotificationMessages.Remove(db.NotificationMessages.Single(m => m.Id == target)));
			return Sent();
		});
		using var fx = new Fx(null, email);
		fxRef = fx;
		target = fx.AddRow(NotificationChannelKind.Email);
		Exception? thrown = null;
		try { fx.ClaimAndProcess(target); } catch (Exception ex) { thrown = ex; }
		Check.That("row deleted during the send: no throw", thrown == null, thrown?.Message);
		Check.Equal("the send still happened", 1, email.Calls);

		try { fx.Process(new NotificationClaim(Guid.NewGuid(), NotificationChannelKind.Email, 1)); } catch (Exception ex) { thrown = ex; }
		Check.That("unknown id: no throw", thrown == null, thrown?.Message);

		var notClaimed = fx.AddRow(NotificationChannelKind.Email);
		fx.Process(new NotificationClaim(notClaimed, NotificationChannelKind.Email, 0));
		Check.That("a row that is not Sending is left alone", fx.Row(notClaimed).Status == NotificationStatus.Queued && email.Calls == 1);
	}

	private static void Process_LostClaim_DoesNotSend()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var claim = fx.Claim(id);
		fx.Process(claim with { AttemptCount = claim.AttemptCount + 1 }); // another replica's later claim owns the row
		var row = fx.Row(id);
		Check.Equal("lost claim: channel not called", 0, email.Calls);
		Check.That("lost claim: row unchanged", row.Status == NotificationStatus.Sending && row.AttemptCount == 1 && row.LockedUntil != null);

		// Re-claimed by another replica while this send was in flight: the late outcome is dropped, not written over.
		Fx? fxRef = null;
		var reclaiming = new FakeChannel(NotificationChannelKind.Email, _ =>
		{
			fxRef!.Seed(db => db.NotificationMessages.Single(m => m.Id == id).Status = NotificationStatus.Queued);
			fxRef.Claim(id);
			return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorMessage: "late");
		});
		using var fx2 = new Fx(null, reclaiming);
		fxRef = fx2;
		id = fx2.AddRow(NotificationChannelKind.Email);
		fx2.ClaimAndProcess(id);
		var row2 = fx2.Row(id);
		Check.That("late outcome dropped: the newer claim still holds the row", row2.Status == NotificationStatus.Sending && row2.AttemptCount == 2 && row2.ErrorMessage == null);
	}

	private static void Processor_ClaimLostWhenRequeueCountDiffers()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email, m => m.RequeueCount = 1);
		var claim = fx.Claim(id);
		Check.Equal("the claim carries the row's RequeueCount", 1, claim.RequeueCount);
		fx.Process(claim with { RequeueCount = 0 }); // an older generation's claim: same AttemptCount, different RequeueCount
		var row = fx.Row(id);
		Check.Equal("older generation's claim: channel not called", 0, email.Calls);
		Check.That("older generation's claim: row unchanged", row.Status == NotificationStatus.Sending && row.AttemptCount == 1 && row.RequeueCount == 1 && row.LockedUntil != null);
	}

	private static void Process_Unstarted_IsReleased()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var before = fx.Row(id).NextAttemptAt;
		var claim = fx.Claim(id);
		using var cts = new CancellationTokenSource();
		cts.Cancel(); // shutdown before the send started
		fx.Process(claim, cts.Token);
		var row = fx.Row(id);
		Check.Equal("unstarted: channel not called", 0, email.Calls);
		Check.That("unstarted: released to Queued, attempt given back, unlocked, same due time",
			row.Status == NotificationStatus.Queued && row.AttemptCount == 0 && row.LockedUntil == null && row.NextAttemptAt == before);
	}

	private static void Process_SendTimeout_Email_IsRetryable()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent(), hang: true);
		using var fx = new Fx(null, email);
		fx.Processor.SendTimeout = TimeSpan.FromMilliseconds(50);
		var id = fx.AddRow(NotificationChannelKind.Email);
		var sw = Stopwatch.StartNew();
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("the send was cut off by the timeout", sw.ElapsedMilliseconds < 5000, $"{sw.ElapsedMilliseconds} ms");
		Check.That("Email timeout: retryable, Queued for later", row.Status == NotificationStatus.Queued && row.ErrorCode == "timeout" && row.NextAttemptAt > DateTime.UtcNow);
	}

	private static void Process_SendTimeout_WhatsApp_IsUnknown()
	{
		var wa = new FakeChannel(NotificationChannelKind.WhatsApp, _ => Sent(), hang: true);
		using var fx = new Fx(null, wa);
		fx.Processor.SendTimeout = TimeSpan.FromMilliseconds(50);
		var id = fx.AddRow(NotificationChannelKind.WhatsApp);
		fx.ClaimAndProcess(id);
		var row = fx.Row(id);
		Check.That("WhatsApp timeout: Unknown, not resent", row.Status == NotificationStatus.Unknown && row.ErrorMessage == "Send timed out; not resent automatically.");
		Check.Equal("called once", 1, wa.Calls);
	}

	private static void Process_Expired_NotSent_ChannelNotCalled()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent());
		using var fx = new Fx(null, email);
		var id = fx.AddRow(NotificationChannelKind.Email, m => m.ExpiresAt = DateTime.UtcNow.AddMinutes(-1));
		fx.ClaimAndProcess(id);
		Check.Equal("Expired", NotificationStatus.Expired, fx.Row(id).Status);
		Check.Equal("channel not called", 0, email.Calls);
	}

	// ---- send now ---------------------------------------------------------------------------------

	private static IEnumerable<string> StringColumns(NotificationMessage m) =>
		typeof(NotificationMessage).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => (string?)p.GetValue(m) ?? "");

	private static void SendNow_ReturnsProviderCode_AndStoresNoSecret()
	{
		var sms = new FakeChannel(NotificationChannelKind.Sms, d => Sent("sms-1", code: "778899"));
		using var fx = new Fx(null, sms);
		var r = new NotificationRequest
		{
			Title = "OTP", Body = "Your code is 123456", SourceModule = "FarmerOtp", Channels = new() { NotificationChannelKind.Sms },
			PhoneNumbers = new() { "+91 98765 43210" }, Sensitive = true, Data = new() { ["otp"] = "123456" },
		};
		var result = fx.Service.SendNowAsync(r, "123456").GetAwaiter().GetResult();
		Check.That("success", result.Success && result.Error == null);
		Check.Equal("provider-generated code returned", "778899", result.ProviderGeneratedCode);
		var row = fx.Rows().Single();
		Check.Equal("result names the row", row.Id, result.MessageId);
		Check.That("row Sent, one attempt, sensitive", row.Status == NotificationStatus.Sent && row.AttemptCount == 1 && row.Sensitive && row.ProviderMessageId == "sms-1");
		Check.That("the secret is in no column", StringColumns(row).All(s => !s.Contains("123456")));
		Check.That("the provider code is in no column", StringColumns(row).All(s => !s.Contains("778899")));
		Check.Equal("channel got the secret", "123456", sms.Deliveries.Single().SecretText);
	}

	private static void SensitiveRow_StoresNoBodyNoDataNoTemplateParametersNoAttachments()
	{
		var wa = new FakeChannel(NotificationChannelKind.WhatsApp, _ => Sent("wamid.1"));
		var email = new FakeChannel(NotificationChannelKind.Email, _ => Sent("mail-1"));
		using var fx = new Fx(null, wa, email);
		var r = new NotificationRequest
		{
			Title = "Login code", Body = "BODY-SECRET", HtmlBody = "<b>HTML-SECRET</b>", SourceModule = "FarmerOtp", SourceKey = "KEY-1",
			Channels = new() { NotificationChannelKind.WhatsApp }, PhoneNumbers = new() { "09876543210" }, Sensitive = true,
			Data = new() { ["k"] = "DATA-SECRET" }, WhatsAppTemplate = new WhatsAppTemplateInput("otp_tpl", "en", new() { "PARAM-SECRET" }),
			Attachments = new() { new NotificationAttachmentInput("a.txt", "text/plain", new byte[] { 9 }) },
		};
		var result = fx.Service.SendNowAsync(r, "s3cret").GetAwaiter().GetResult();
		Check.That("sent", result.Success);
		var row = fx.Rows().Single();
		Check.That("Body and HtmlBody null", row.Body == null && row.HtmlBody == null);
		Check.Equal("recipient masked", PhoneNumbers.Mask("919876543210"), row.Recipient);
		Check.That("SourceKey null", row.SourceKey == null);
		Check.That("PayloadJson holds neither Data nor template parameters",
			row.PayloadJson != null && !row.PayloadJson.Contains("DATA-SECRET") && !row.PayloadJson.Contains("PARAM-SECRET") && row.PayloadJson.Contains("otp_tpl"));
		Check.Equal("no attachments stored", 0, row.Attachments.Count);
		Check.That("no secret in any column", StringColumns(row).All(s => !s.Contains("SECRET") && !s.Contains("s3cret")));
		var d = wa.Deliveries.Single();
		Check.Equal("channel got the real phone", "919876543210", d.Recipient);
		Check.That("channel got the real template parameters and data",
			d.Payload.WhatsAppTemplate!.BodyParameters.SequenceEqual(new[] { "PARAM-SECRET" }) && d.Payload.Data!["k"] == "DATA-SECRET");
		Check.Equal("channel got the secret text", "s3cret", d.SecretText);
		Check.Equal("sensitive row: the stored title is the fixed text, never the caller's", "Sensitive message", row.Title);
		Check.Equal("sensitive row: the fixed title is the service's constant", NotificationService.SensitiveTitle, row.Title);
		Check.Equal("sensitive row: the channel still got the real title", "Login code", d.Message.Title);

		var er = new NotificationRequest
		{
			Title = "Reset", Body = "BODY-SECRET", SourceModule = "Auth", Channels = new() { NotificationChannelKind.Email },
			EmailAddresses = new() { "U@X.com" }, Sensitive = true,
			Attachments = new() { new NotificationAttachmentInput("a.txt", "text/plain", new byte[] { 9, 9 }) },
		};
		fx.Service.SendNowAsync(er).GetAwaiter().GetResult();
		using (var db = fx.NewDb()) Check.Equal("sensitive email: no attachment rows at all", 0, db.NotificationAttachments.Count());
		var ed = email.Deliveries.Single();
		Check.That("sensitive email: channel got the attachment and body in memory", ed.Attachments.Single().Content.Length == 2 && ed.Recipient == "u@x.com" && ed.Message.Body == "BODY-SECRET");
		Check.Equal("sensitive email: the channel got the real subject", "Reset", ed.Message.Title);
		using (var db = fx.NewDb())
			Check.Equal("sensitive email: the stored subject is the fixed text", "Sensitive message", db.NotificationMessages.Single(m => m.Channel == NotificationChannelKind.Email).Title);
	}

	private static void SendNow_NonSensitive_StoresRowAndFailureIsFailed()
	{
		var email = new FakeChannel(NotificationChannelKind.Email, _ => new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "421", ErrorMessage: "try later"));
		using var fx = new Fx(null, email);
		var r = new NotificationRequest
		{
			Title = "Hi", Body = "Plain body", SourceModule = "Test", SourceKey = "S1", Channels = new() { NotificationChannelKind.Email },
			EmailAddresses = new() { "a@x.com" },
		};
		var result = fx.Service.SendNowAsync(r).GetAwaiter().GetResult();
		Check.That("failure reported", !result.Success && result.Error != null);
		var row = fx.Rows().Single();
		Check.That("stored normally", row.Body == "Plain body" && row.SourceKey == "S1" && row.Recipient == "a@x.com" && !row.Sensitive);
		Check.Equal("a send-now failure is Failed, not requeued", NotificationStatus.Failed, row.Status);
		Check.That("lock released", row.LockedUntil == null);
	}

	private static void SendNow_MoreThanOneRecipient_Throws()
	{
		var sms = new FakeChannel(NotificationChannelKind.Sms, _ => Sent());
		using var fx = new Fx(null, sms);
		NotificationRequest Ok() => new() { Title = "T", SourceModule = "Test", Channels = new() { NotificationChannelKind.Sms }, PhoneNumbers = new() { "9876543210" } };
		void Reject(string name, Action<NotificationRequest> mutate)
		{
			var r = Ok(); mutate(r);
			Check.Throws<ArgumentException>(name, () => fx.Service.SendNowAsync(r).GetAwaiter().GetResult());
		}
		Reject("two phones", r => r.PhoneNumbers.Add("9123456780"));
		Reject("a phone and an email", r => r.EmailAddresses.Add("a@x.com"));
		Reject("two channels", r => { r.Channels.Add(NotificationChannelKind.WhatsApp); r.AllowWhatsAppFreeText = true; });
		Reject("all push channels", r => r.AllPushChannels = true);
		Reject("an audience", r => { r.PhoneNumbers.Clear(); r.Audience = new NotificationAudience("MDO", null, null); });
		Reject("an invalid phone (no deliverable recipient)", r => r.PhoneNumbers = new() { "12345" });
		Check.Equal("nothing stored, nothing sent", 0, fx.Rows().Count + sms.Calls);
	}

	private static void SendNow_ErrorNeverContainsRealRecipientOrSecret()
	{
		var sms = new FakeChannel(NotificationChannelKind.Sms, _ =>
			new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "REJ", ErrorMessage: "Number 919876543210 (9876543210) rejected text 'code 123456'"));
		using var fx = new Fx(null, sms);
		var r = new NotificationRequest
		{
			Title = "OTP", SourceModule = "FarmerOtp", Channels = new() { NotificationChannelKind.Sms }, PhoneNumbers = new() { "9876543210" }, Sensitive = true,
		};
		var result = fx.Service.SendNowAsync(r, "123456").GetAwaiter().GetResult();
		Check.That("failure reported", !result.Success && result.Error != null);
		Check.That("returned error has neither the phone nor the secret", !result.Error!.Contains("9876543210") && !result.Error.Contains("123456"), result.Error);
		var row = fx.Rows().Single();
		Check.That("stored error has neither the phone nor the secret", row.ErrorMessage != null && !row.ErrorMessage.Contains("9876543210") && !row.ErrorMessage.Contains("123456"), row.ErrorMessage);
	}

	private static void Options_LockSecondsBelow30_IsTreatedAs30()
	{
		Check.Equal("LockSeconds 5 => effective 30", 30, new NotificationOptions { LockSeconds = 5 }.EffectiveLockSeconds);
		Check.Equal("LockSeconds 0 => effective 30", 30, new NotificationOptions { LockSeconds = 0 }.EffectiveLockSeconds);
		Check.Equal("LockSeconds 120 => 120", 120, new NotificationOptions { LockSeconds = 120 }.EffectiveLockSeconds);
		Check.Equal("default is 120", 120, new NotificationOptions().EffectiveLockSeconds);
	}

	private static void Enqueue_NotifiesSignalOnlyAfterOwnSave()
	{
		using var fx = new Fx();
		using (var callerDb = fx.NewDb())
		{
			var r = new NotificationRequest { Title = "T", SourceModule = "Test", Channels = new() { NotificationChannelKind.Email }, EmailAddresses = new() { "a@x.com" } };
			fx.Service.EnqueueAsync(r, callerDb).GetAwaiter().GetResult();
		}
		var sw = Stopwatch.StartNew();
		fx.Signal.WaitAsync(TimeSpan.FromMilliseconds(300), default).GetAwaiter().GetResult();
		Check.That("caller's own db: no signal (nothing committed yet)", sw.ElapsedMilliseconds >= 250, $"{sw.ElapsedMilliseconds} ms");

		var own = new NotificationRequest { Title = "T", SourceModule = "Test", Channels = new() { NotificationChannelKind.Email }, EmailAddresses = new() { "b@x.com" } };
		fx.Service.EnqueueAsync(own).GetAwaiter().GetResult();
		sw.Restart();
		fx.Signal.WaitAsync(TimeSpan.FromSeconds(10), default).GetAwaiter().GetResult();
		Check.That("own save: the dispatcher is woken at once", sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
	}
}
