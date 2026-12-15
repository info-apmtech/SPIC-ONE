using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>
/// <see cref="PostgresNotificationQueue"/> against a real PostgreSQL named by env var <c>SPIC_TEST_PG</c> (the local dev
/// database only). Test rows carry a unique <c>SourceModule</c> and are inserted committed, then deleted in a finally.
/// Every queue call runs inside a transaction that is rolled back, so a row that is not ours (any other Queued or
/// stale row in the database) is never changed. No DateTime crosses the wire: times are offsets from the server's UTC now.
/// </summary>
internal static class NotificationQueuePostgresTests
{
	private const string Utc = "(now() AT TIME ZONE 'utc')";

	public static void Run()
	{
		Console.WriteLine("Notification queue (PostgreSQL)");
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  notification queue (SPIC_TEST_PG not set)");
			return;
		}

		ColumnTypes(cs);
		Queue_ClaimsOnlyDueQueuedRows(cs);
		Queue_ClaimReturnsChannelAndAttemptCount(cs);
		Queue_ClaimReturnsRequeueCount(cs);
		Queue_HighPriorityFirst(cs);
		Queue_ClaimsAtMostPerChannelLimit(cs);
		Queue_ClaimRespectsTotalBatchSize(cs);
		Queue_ClaimBatch_CancelledMidway_ClaimsNothing(cs);
		Queue_ClaimBatch_FailureMidway_ClaimsNothing(cs);
		Queue_TwoClaimersNeverShareARow(cs);
		Queue_RecordIsFenced_StaleClaimCannotOverwrite(cs);
		Queue_RecordWritesEachOutcome(cs);
		Queue_ReleaseUnstarted_ReturnsToQueuedAndRestoresAttemptCount(cs);
		Queue_ReleaseIsFenced(cs);
		Queue_RecordFencedByRequeueCount(cs);
		Queue_ReleaseFencedByRequeueCount(cs);
		Queue_StaleEmailIsRequeued(cs);
		Queue_StaleWhatsAppBecomesUnknown(cs);
		Queue_FreshLockIsLeftAlone(cs);
		Pg_ClaimKind_OnlyThatKindAndHonoursLimit(cs);
		Pg_ClaimKind_TwoConnectionsNeverShareARow(cs);
		Pg_DueKinds_OrderAndOnlyDue(cs);
		Pg_Record_FinalStatusEmptiesAttachment(cs);
		Pg_Record_QueuedForRetryKeepsAttachment(cs);
		Pg_Enqueue_RepeatRequeuesOnce_ReplacesAttachments(cs);
		Pg_Enqueue_StaleSecondRequeue_DoesNotResetRow(cs);
	}

	// ---- attachment bytes are emptied on every final status ---------------------------------------

	private static int AttachmentLength(AppDbContext db, Guid id) =>
		db.Database.SqlQueryRaw<int>("""SELECT length("Content") AS "Value" FROM "NotificationAttachments" WHERE "MessageId" = @id""", new NpgsqlParameter("id", id)).AsEnumerable().Single();

	private static void AddAttachment(AppDbContext db, Guid id) =>
		db.Database.ExecuteSqlRaw("""INSERT INTO "NotificationAttachments" ("MessageId", "FileName", "ContentType", "Content") VALUES (@id, 'a.pdf', 'application/pdf', '\x0203'::bytea)""", new NpgsqlParameter("id", id));

	private static void Pg_Record_FinalStatusEmptiesAttachment(string cs)
	{
		foreach (var status in new[] { NotificationStatus.Failed, NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired, NotificationStatus.Unknown })
		{
			using var rows = new Rows(cs);
			var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
			InRolledBackTx(cs, (db, q) =>
			{
				AddAttachment(db, id);
				var claim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
				Check.Equal($"Pg_Record_Final {status}: bytes present before", 2, AttachmentLength(db, id));
				Check.That($"Pg_Record_Final {status}: record applies", Record(q, claim, new ClaimOutcome(status, "E", "x")));
				Check.Equal($"Pg_Record_Final {status}: content length 0", 0, AttachmentLength(db, id));
				Check.Equal($"Pg_Record_Final {status}: attachment row kept", 1,
					db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "NotificationAttachments" WHERE "MessageId" = @id AND "FileName" = 'a.pdf'""", new NpgsqlParameter("id", id)).AsEnumerable().Single());
				return 0;
			});
		}
	}

	private static void Pg_Record_QueuedForRetryKeepsAttachment(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
		InRolledBackTx(cs, (db, q) =>
		{
			AddAttachment(db, id);
			var claim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			Check.That("Pg_Record_QueuedForRetry: record applies", Record(q, claim, new ClaimOutcome(NotificationStatus.Queued, "421", "later", RetryAfter: TimeSpan.FromMinutes(5))));
			Check.Equal("Pg_Record_QueuedForRetry: bytes kept", 2, AttachmentLength(db, id));
			return 0;
		});
	}

	// ---- repeat enqueue of a requeueable row is atomic ---------------------------------------------

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private const string RepeatRecipient = "repeat@example.invalid";

	/// <summary>The real service on the local PostgreSQL, its contexts retrying on failure as the API's pool does.</summary>
	private static (NotificationService Service, ServiceProvider Provider) RealService(string cs)
	{
		var services = new ServiceCollection();
		services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs, b => b.EnableRetryOnFailure()));
		var provider = services.BuildServiceProvider();
		var whatsApp = new Monitor<WhatsAppOptions>(new WhatsAppOptions());
		var service = new NotificationService(provider.GetRequiredService<IServiceScopeFactory>(), new NoAudience(), new NotificationContactResolver(whatsApp),
			whatsApp, new Monitor<NotificationOptions>(new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance);
		return (service, provider);
	}

	/// <summary>One committed Failed Email row with SourceKey "k" (requeue generation 0), as the repeat request would find it.</summary>
	private static Guid InsertFailedKeyedRow(string cs, Rows rows)
	{
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Failed, attemptCount: 5)[0];
		using var db = NewDb(cs);
		db.Database.ExecuteSqlRaw("""UPDATE "NotificationMessages" SET "SourceKey" = 'k', "Recipient" = @r WHERE "Id" = @id""",
			new NpgsqlParameter("r", RepeatRecipient), new NpgsqlParameter("id", id));
		return id;
	}

	private static NotificationRequest RepeatRequest(string module, byte[]? attachment = null)
	{
		var r = new NotificationRequest
		{
			Title = "repeat", Body = "b", SourceModule = module, SourceKey = "k",
			Channels = { NotificationChannelKind.Email }, EmailAddresses = { RepeatRecipient },
		};
		if (attachment != null) r.Attachments.Add(new NotificationAttachmentInput("new.pdf", "application/pdf", attachment));
		return r;
	}

	private sealed record RequeueState(int Status, int AttemptCount, int RequeueCount, int Attachments, int Bytes);

	private static RequeueState StateOf(string cs, Guid id)
	{
		using var db = NewDb(cs);
		return db.Database.SqlQueryRaw<RequeueState>("""
			SELECT m."Status", m."AttemptCount", m."RequeueCount",
			       (SELECT count(*)::int FROM "NotificationAttachments" a WHERE a."MessageId" = m."Id") AS "Attachments",
			       (SELECT coalesce(sum(length(a."Content")), 0)::int FROM "NotificationAttachments" a WHERE a."MessageId" = m."Id") AS "Bytes"
			FROM "NotificationMessages" m WHERE m."Id" = @id
			""", new NpgsqlParameter("id", id)).AsEnumerable().Single();
	}

	/// <summary>A single repeat on PostgreSQL requeues the row once and replaces its emptied attachment with the request's bytes.</summary>
	private static void Pg_Enqueue_RepeatRequeuesOnce_ReplacesAttachments(string cs)
	{
		const string name = "Pg_Enqueue_RepeatRequeuesOnce";
		using var rows = new Rows(cs);
		var id = InsertFailedKeyedRow(cs, rows);
		using (var db = NewDb(cs))
			db.Database.ExecuteSqlRaw("""INSERT INTO "NotificationAttachments" ("MessageId", "FileName", "ContentType", "Content") VALUES (@id, 'old.pdf', 'application/pdf', ''::bytea)""",
				new NpgsqlParameter("id", id));
		var (service, provider) = RealService(cs);
		using (provider)
		{
			var receipt = service.EnqueueAsync(RepeatRequest(rows.Module, new byte[] { 1, 2, 3 })).GetAwaiter().GetResult();
			Check.That($"{name}: counted as requeued", receipt is { Requeued: 1, Created: 0, AlreadyPresent: 0 } && receipt.MessageIds.SequenceEqual(new[] { id }),
				$"{receipt.Created}/{receipt.Requeued}/{receipt.AlreadyPresent}");
			Check.Equal($"{name}: Queued, attempts reset, generation 1, the request's one attachment (3 bytes)", new RequeueState(0, 0, 1, 1, 3), StateOf(cs, id));
			var again = service.EnqueueAsync(RepeatRequest(rows.Module, new byte[] { 9 })).GetAwaiter().GetResult();
			Check.That($"{name}: a repeat of the now-Queued row is AlreadyPresent", again is { Requeued: 0, AlreadyPresent: 1 });
			Check.Equal($"{name}: the second repeat changes nothing", new RequeueState(0, 0, 1, 1, 3), StateOf(cs, id));
		}
	}

	/// <summary>
	/// The race: caller A has requeued the row and a lane has claimed it (generation 1, Sending) but A's transaction is not
	/// committed yet when caller B reads the row. B must not act on the Failed row it would have seen: once A commits, B
	/// counts the row AlreadyPresent and leaves it (and its attachments) alone, so the row is sent once.
	/// </summary>
	private static void Pg_Enqueue_StaleSecondRequeue_DoesNotResetRow(string cs)
	{
		const string name = "Pg_Enqueue_StaleSecondRequeue";
		using var rows = new Rows(cs);
		var id = InsertFailedKeyedRow(cs, rows);
		var (service, provider) = RealService(cs);
		using (provider)
		{
			using var a = new NpgsqlConnection(cs);
			a.Open();
			using var tx = a.BeginTransaction();
			using (var cmd = new NpgsqlCommand($"""
				UPDATE "NotificationMessages" SET "Status" = 1, "AttemptCount" = 1, "RequeueCount" = 1, "LockedUntil" = {Utc} + interval '5 minutes'
				WHERE "Id" = @id
				""", a, tx))
			{
				cmd.Parameters.AddWithValue("id", id);
				cmd.ExecuteNonQuery();
			}

			var b = Task.Run(() => service.EnqueueAsync(RepeatRequest(rows.Module, new byte[] { 7, 7 })));
			// Wait until B is blocked on A's row lock (it has read, or is reading, the row).
			var blocked = false;
			for (var i = 0; i < 100 && !blocked && !b.IsCompleted; i++)
			{
				Thread.Sleep(100);
				using var probe = new NpgsqlConnection(cs);
				probe.Open();
				using var w =new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid))", probe);
				w.Parameters.AddWithValue("pid", a.ProcessID);
				blocked = (long)w.ExecuteScalar()! > 0;
			}
			Check.That($"{name}: B waited on A's row lock (the race was really exercised)", blocked, b.IsCompleted ? "B finished without waiting" : "B never blocked");
			tx.Commit();

			NotificationReceipt? receipt = null;
			try { receipt = b.Wait(TimeSpan.FromSeconds(30)) ? b.Result : null; }
			catch (AggregateException ex) { Check.That($"{name}: B finished without error", false, ex.InnerExceptions[0].GetType().Name); }
			Check.That($"{name}: B counts the row AlreadyPresent, not requeued", receipt is { Requeued: 0, AlreadyPresent: 1, Created: 0 },
				receipt == null ? "no receipt" : $"{receipt.Created}/{receipt.Requeued}/{receipt.AlreadyPresent}");
			Check.Equal($"{name}: the claimed row is left Sending, attempt 1, generation 1, no attachment added", new RequeueState(1, 1, 1, 0, 0), StateOf(cs, id));
		}
	}

	// ---- per-kind claim (dispatcher lanes) --------------------------------------------------------

	private static List<NotificationClaim> ClaimKind(PostgresNotificationQueue q, NotificationChannelKind kind, int limit) =>
		q.ClaimKindAsync(kind, limit, Lock, default).GetAwaiter().GetResult().ToList();

	private static void Pg_ClaimKind_OnlyThatKindAndHonoursLimit(string cs)
	{
		using var rows = new Rows(cs);
		// Ten years overdue and High: ahead of any other row of the same kind in the database.
		var email = rows.Insert(5, NotificationChannelKind.Email, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0).ToHashSet();
		var sms = rows.Insert(5, NotificationChannelKind.Sms, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0).ToHashSet();

		InRolledBackTx(cs, (db, q) =>
		{
			Check.Equal("claim kind: a limit of 0 claims nothing", 0, ClaimKind(q, NotificationChannelKind.Email, 0).Count);
			var claims = ClaimKind(q, NotificationChannelKind.Email, 3);
			Check.Equal("claim kind: the limit (3) is honoured", 3, claims.Count);
			Check.That("claim kind: only Email rows of ours, each carrying its channel", claims.All(c => email.Contains(c.Id) && c.Channel == NotificationChannelKind.Email));
			var state = Read(db, rows.Module);
			Check.That("claim kind: claimed rows are Sending, attempt 1, locked", claims.All(c => state[c.Id] is { Status: 1, AttemptCount: 1, Locked: true } && c.AttemptCount == 1));
			Check.That("claim kind: no Sms row touched", sms.All(id => state[id] is { Status: 0, AttemptCount: 0, Locked: false }));
			Check.Equal("claim kind: the other two Email rows stay Queued", 2, email.Count(id => state[id].Status == 0));
			var rest = ClaimKind(q, NotificationChannelKind.Email, 10).Where(c => email.Contains(c.Id)).ToList();
			Check.That("claim kind: a second claim takes the other two, never a row already claimed",
				rest.Count == 2 && !rest.Any(c => claims.Any(x => x.Id == c.Id)), rest.Count.ToString());
			return 0;
		});
	}

	private static void Pg_ClaimKind_TwoConnectionsNeverShareARow(string cs)
	{
		using var rows = new Rows(cs);
		var ids = rows.Insert(200, NotificationChannelKind.Email, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0).ToHashSet();

		// Two connections (two replicas' Email lanes) claim the same kind in lock-step rounds, each inside its own
		// transaction that stays open to the end, so each must skip the rows the other has locked.
		var counts = new int[2];
		var done = false;
		using var rounds = new Barrier(2, _ => done = counts[0] + counts[1] == 0);
		List<Guid> Claimer(int me) => InRolledBackTx(cs, (db, q) =>
		{
			db.Database.ExecuteSqlRaw("SELECT 1"); // connect before the first round
			var mine = new List<Guid>();
			try
			{
				rounds.SignalAndWait(TimeSpan.FromSeconds(60));
				while (true)
				{
					var batch = ClaimKind(q, NotificationChannelKind.Email, 7);
					mine.AddRange(batch.Select(c => c.Id));
					counts[me] = batch.Count;
					if (!rounds.SignalAndWait(TimeSpan.FromSeconds(60)) || done) break;
				}
			}
			catch
			{
				rounds.RemoveParticipant();
				throw;
			}
			return mine;
		});

		var a = Task.Run(() => Claimer(0));
		var b = Task.Run(() => Claimer(1));
		try { Task.WaitAll(a, b); }
		catch (AggregateException ex)
		{
			Check.That("claim kind, two connections: both finish without error", false, ex.InnerExceptions.First().Message);
			return;
		}
		var mineA = a.Result.Where(ids.Contains).ToList();
		var mineB = b.Result.Where(ids.Contains).ToList();
		Check.That("claim kind, two connections: both got rows (they really competed)", mineA.Count > 0 && mineB.Count > 0, $"A {mineA.Count}, B {mineB.Count}");
		Check.That("claim kind, two connections: no connection saw a row twice", mineA.Distinct().Count() == mineA.Count && mineB.Distinct().Count() == mineB.Count);
		Check.Equal("claim kind, two connections: the id sets are disjoint", 0, mineA.Intersect(mineB).Count());
		Check.That("claim kind, two connections: together they claimed all 200", mineA.Union(mineB).ToHashSet().SetEquals(ids), $"A {mineA.Count}, B {mineB.Count}");
	}

	private static void Pg_DueKinds_OrderAndOnlyDue(string cs)
	{
		using var rows = new Rows(cs);
		// Windows: High, ten years overdue. Fcm: Normal, ten years overdue. WebPush: Normal, one minute overdue.
		// Apns: only a future Queued row and a Sent row, so not due. No other code creates rows of these kinds yet.
		rows.Insert(1, NotificationChannelKind.Windows, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0 + 60);
		rows.Insert(1, NotificationChannelKind.Fcm, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0);
		rows.Insert(1, NotificationChannelKind.WebPush, NotificationStatus.Queued, nextAttemptOffset: -60);
		rows.Insert(1, NotificationChannelKind.Apns, NotificationStatus.Queued, nextAttemptOffset: 3600);
		rows.Insert(1, NotificationChannelKind.Apns, NotificationStatus.Sent, nextAttemptOffset: -60);

		InRolledBackTx(cs, (db, q) =>
		{
			var others = db.Database.SqlQueryRaw<int>($"""
				SELECT count(*)::int AS "Value" FROM "NotificationMessages"
				WHERE "SourceModule" <> @module AND "Status" = 0 AND "Channel" IN (4, 5, 6, 7)
				""", new NpgsqlParameter("module", rows.Module)).AsEnumerable().Single();
			var kinds = q.DueKindsAsync(default).GetAwaiter().GetResult().ToList();
			var ours = kinds.Where(k => k is NotificationChannelKind.Windows or NotificationChannelKind.Fcm or NotificationChannelKind.WebPush or NotificationChannelKind.Apns).ToList();
			Check.That("due kinds: each kind once", kinds.Distinct().Count() == kinds.Count, string.Join(",", kinds));
			if (others == 0)
				Check.That("due kinds: High first, then the oldest; a kind with nothing due is left out",
					ours.SequenceEqual(new[] { NotificationChannelKind.Windows, NotificationChannelKind.Fcm, NotificationChannelKind.WebPush }), string.Join(",", ours));
			else
				Check.That("due kinds: our three due kinds are listed (other push rows in the database: order not checked)",
					new[] { NotificationChannelKind.Windows, NotificationChannelKind.Fcm, NotificationChannelKind.WebPush }.All(ours.Contains), string.Join(",", ours));
			var state = Read(db, rows.Module);
			Check.That("due kinds: reading changes no row", state.Values.All(r => r.AttemptCount == 0 && !r.Locked));
			return 0;
		});
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Rows : IDisposable
	{
		private readonly string _cs;
		public readonly string Module = "test-" + Guid.NewGuid().ToString("N");

		public Rows(string cs) => _cs = cs;

		/// <summary>Inserts committed rows. Offsets are seconds from the server's UTC now.</summary>
		public List<Guid> Insert(int count, NotificationChannelKind channel, NotificationStatus status, NotificationPriority priority = NotificationPriority.Normal,
			double nextAttemptOffset = -60, double? lockedOffset = null, bool sensitive = false, int attemptCount = 0, int requeueCount = 0)
		{
			var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var cmd = new NpgsqlCommand($"""
				INSERT INTO "NotificationMessages" ("Id", "Channel", "Recipient", "Title", "SourceModule", "Status", "Priority", "Sensitive",
				    "AttemptCount", "RequeueCount", "NextAttemptAt", "LockedUntil", "CreatedAt")
				SELECT id, @channel, 'test-recipient', 'test', @module, @status, @priority, @sensitive, @attempts, @requeued,
				    {Utc} + make_interval(secs => @next),
				    CASE WHEN @locked IS NULL THEN NULL ELSE {Utc} + make_interval(secs => @locked) END,
				    {Utc}
				FROM unnest(@ids) AS id
				""", conn);
			cmd.Parameters.AddWithValue("channel", (int)channel);
			cmd.Parameters.AddWithValue("module", Module);
			cmd.Parameters.AddWithValue("status", (int)status);
			cmd.Parameters.AddWithValue("priority", (int)priority);
			cmd.Parameters.AddWithValue("sensitive", sensitive);
			cmd.Parameters.AddWithValue("attempts", attemptCount);
			cmd.Parameters.AddWithValue("requeued", requeueCount);
			cmd.Parameters.AddWithValue("next", nextAttemptOffset);
			cmd.Parameters.Add(new NpgsqlParameter("locked", NpgsqlTypes.NpgsqlDbType.Double) { Value = (object?)lockedOffset ?? DBNull.Value });
			cmd.Parameters.AddWithValue("ids", ids.ToArray());
			cmd.ExecuteNonQuery();
			return ids;
		}

		public void Dispose()
		{
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var cmd = new NpgsqlCommand("""DELETE FROM "NotificationMessages" WHERE "SourceModule" = @module""", conn);
			cmd.Parameters.AddWithValue("module", Module);
			cmd.ExecuteNonQuery();
		}
	}

	private static AppDbContext NewDb(string cs) => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);

	/// <summary>Runs <paramref name="body"/> in a transaction that is always rolled back.</summary>
	private static T InRolledBackTx<T>(string cs, Func<AppDbContext, PostgresNotificationQueue, T> body)
	{
		using var db = NewDb(cs);
		using var tx = db.Database.BeginTransaction();
		try { return body(db, new PostgresNotificationQueue(db)); }
		finally { tx.Rollback(); }
	}

	private sealed record RowState(Guid Id, int Status, int AttemptCount, bool Locked, bool DueNow, string? ErrorMessage,
		string? ErrorCode, string? ProviderMessageId, bool HasSentAt, DateTime NextAttemptAt, double SecondsUntilNext);

	private static Dictionary<Guid, RowState> Read(AppDbContext db, string module) =>
		db.Database.SqlQueryRaw<RowState>($"""
			SELECT "Id", "Status", "AttemptCount", "LockedUntil" IS NOT NULL AS "Locked",
			       "NextAttemptAt" <= {Utc} + interval '1 second' AS "DueNow", "ErrorMessage",
			       "ErrorCode", "ProviderMessageId", "SentAt" IS NOT NULL AS "HasSentAt", "NextAttemptAt",
			       EXTRACT(EPOCH FROM ("NextAttemptAt" - {Utc}))::float8 AS "SecondsUntilNext"
			FROM "NotificationMessages" WHERE "SourceModule" = @module
			""", new NpgsqlParameter("module", module)).ToList().ToDictionary(r => r.Id);

	private static List<NotificationClaim> ClaimAll(PostgresNotificationQueue q, int batchSize, int perChannelLimit) =>
		q.ClaimBatchAsync(batchSize, perChannelLimit, Lock, default).GetAwaiter().GetResult().ToList();

	/// <summary>What another replica does after this one's lock was swept: the row is Queued again and claimed anew.</summary>
	private static NotificationClaim Reclaim(AppDbContext db, PostgresNotificationQueue q, Guid id)
	{
		db.Database.ExecuteSqlRaw("""UPDATE "NotificationMessages" SET "Status" = 0, "NextAttemptAt" = (now() AT TIME ZONE 'utc') - interval '3650 days' WHERE "Id" = @id""",
			new NpgsqlParameter("id", id));
		return ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
	}

	private static readonly TimeSpan Lock = TimeSpan.FromMinutes(2);

	// ---- tests ------------------------------------------------------------------------------------

	private static void ColumnTypes(string cs)
	{
		using var db = NewDb(cs);
		var types = db.Database.SqlQueryRaw<string>("""
			SELECT column_name || '=' || data_type AS "Value" FROM information_schema.columns
			WHERE table_name = 'NotificationMessages' AND column_name IN ('NextAttemptAt', 'LockedUntil') ORDER BY column_name
			""").ToList();
		Check.That("V44 timestamps are 'timestamp without time zone' (the queue compares with now() AT TIME ZONE 'utc')",
			types.SequenceEqual(new[] { "LockedUntil=timestamp without time zone", "NextAttemptAt=timestamp without time zone" }), string.Join(", ", types));
	}

	private static void Queue_ClaimsOnlyDueQueuedRows(string cs)
	{
		using var rows = new Rows(cs);
		var due = rows.Insert(3, NotificationChannelKind.Email, NotificationStatus.Queued);
		var future = rows.Insert(2, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: 3600);
		var sent = rows.Insert(2, NotificationChannelKind.Email, NotificationStatus.Sent);
		var failed = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Failed);

		InRolledBackTx(cs, (db, q) =>
		{
			var claimed = ClaimAll(q, 10_000, 10_000).Select(c => c.Id).ToHashSet();
			var ours = claimed.Where(id => due.Concat(future).Concat(sent).Concat(failed).Contains(id)).ToHashSet();
			Check.That("exactly the due Queued rows are claimed", ours.SetEquals(due), $"{ours.Count} of ours claimed");
			var state = Read(db, rows.Module);
			Check.That("claimed rows: Sending, AttemptCount 1, locked", due.All(id => state[id] is { Status: 1, AttemptCount: 1, Locked: true }));
			Check.That("unclaimed rows untouched", future.Concat(sent).Concat(failed).All(id => state[id].AttemptCount == 0 && !state[id].Locked));
			Check.That("a second claim finds none of ours", !ClaimAll(q, 10_000, 10_000).Any(c => due.Contains(c.Id)));
			return 0;
		});
	}

	private static void Queue_ClaimReturnsChannelAndAttemptCount(string cs)
	{
		using var rows = new Rows(cs);
		var email = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
		var sms = rows.Insert(1, NotificationChannelKind.Sms, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0, attemptCount: 2)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var claims = ClaimAll(q, 10_000, 10_000);
			Check.Equal("Email claim carries its channel and the counted attempt", new NotificationClaim(email, NotificationChannelKind.Email, 1), claims.Single(c => c.Id == email));
			Check.Equal("Sms claim (two earlier attempts) carries attempt 3", new NotificationClaim(sms, NotificationChannelKind.Sms, 3), claims.Single(c => c.Id == sms));
			return 0;
		});
	}

	private static void Queue_ClaimReturnsRequeueCount(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0, requeueCount: 3)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var claim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			Check.Equal("the claim carries the row's RequeueCount", 3, claim.RequeueCount);
			return 0;
		});
	}

	private static void Queue_ClaimsAtMostPerChannelLimit(string cs)
	{
		using var rows = new Rows(cs);
		var email = rows.Insert(10, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0).ToHashSet();
		var sms = rows.Insert(10, NotificationChannelKind.Sms, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0).ToHashSet();

		InRolledBackTx(cs, (db, q) =>
		{
			var claims = ClaimAll(q, 20, 4);
			Check.Equal("4 Email of ours", 4, claims.Count(c => email.Contains(c.Id)));
			Check.Equal("4 Sms of ours", 4, claims.Count(c => sms.Contains(c.Id)));
			Check.That("no channel over its limit", claims.GroupBy(c => c.Channel).All(g => g.Count() <= 4));
			Check.Equal("the rest stay Queued", 12, Read(db, rows.Module).Values.Count(r => r.Status == 0 && r.AttemptCount == 0));
			return 0;
		});
	}

	private static void Queue_ClaimRespectsTotalBatchSize(string cs)
	{
		using var rows = new Rows(cs);
		var ours = new HashSet<Guid>();
		foreach (var kind in new[] { NotificationChannelKind.Email, NotificationChannelKind.Sms, NotificationChannelKind.WhatsApp })
			ours.UnionWith(rows.Insert(3, kind, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0));

		InRolledBackTx(cs, (db, q) =>
		{
			var claims = ClaimAll(q, 5, 4);
			Check.Equal("batch size 5 caps the total over three kinds", 5, claims.Count);
			Check.That("all five are ours", claims.All(c => ours.Contains(c.Id)));
			Check.Equal("exactly five rows changed", 5, Read(db, rows.Module).Values.Count(r => r.Status == 1));
			return 0;
		});
	}

	/// <summary>
	/// The production path (no ambient transaction), stopped after the first kind's claim statement. Our Windows rows are
	/// High and ten years overdue, so Windows is claimed first; no other code creates Windows rows yet, so even a broken
	/// (non-atomic) claim could only commit rows of ours, which the fixture deletes.
	/// </summary>
	private static void ClaimStoppedMidway(string cs, string name, Func<CancellationTokenSource, Action<NotificationChannelKind>> hook)
	{
		using var rows = new Rows(cs);
		rows.Insert(3, NotificationChannelKind.Windows, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0);
		rows.Insert(3, NotificationChannelKind.WebPush, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0 + 60);

		using var db = NewDb(cs);
		using var cts = new CancellationTokenSource();
		var q = new PostgresNotificationQueue(db) { AfterKindClaimed = hook(cts) };
		var kindsSeen = 0;
		var inner = q.AfterKindClaimed;
		q.AfterKindClaimed = k => { kindsSeen++; inner(k); };
		Exception? thrown = null;
		try { q.ClaimBatchAsync(100, 100, Lock, cts.Token).GetAwaiter().GetResult(); } catch (Exception ex) { thrown = ex; }

		Check.That($"{name}: the first kind's statement ran before the stop", kindsSeen >= 1, kindsSeen.ToString());
		Check.That($"{name}: the claim reports the failure", thrown != null);
		var state = Read(db, rows.Module);
		Check.That($"{name}: every row still Queued with its original attempt count, unlocked",
			state.Count == 6 && state.Values.All(r => r is { Status: 0, AttemptCount: 0, Locked: false }),
			string.Join(",", state.Values.Select(r => $"{r.Status}/{r.AttemptCount}")));
	}

	private static void Queue_ClaimBatch_CancelledMidway_ClaimsNothing(string cs) =>
		ClaimStoppedMidway(cs, "cancelled midway", cts => _ => cts.Cancel());

	private static void Queue_ClaimBatch_FailureMidway_ClaimsNothing(string cs) =>
		ClaimStoppedMidway(cs, "failure midway", _ => _ => throw new InvalidOperationException("statement failed"));

	private static void Queue_HighPriorityFirst(string cs)
	{
		using var rows = new Rows(cs);
		// Ten years overdue: older than any real row, so High ones of ours sort first even if the database holds others.
		var normal = rows.Insert(3, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0);
		var high = rows.Insert(2, NotificationChannelKind.Email, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0 + 60);

		InRolledBackTx(cs, (db, q) =>
		{
			var claimed = ClaimAll(q, 2, 2).Select(c => c.Id).ToList();
			Check.That("a batch of 2 takes the two High rows, though the Normal ones are older", claimed.ToHashSet().SetEquals(high), string.Join(",", claimed));
			return 0;
		});
	}

	private static void Queue_TwoClaimersNeverShareARow(string cs)
	{
		using var rows = new Rows(cs);
		var ids = rows.Insert(200, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0).ToHashSet();

		// Lock-step rounds: in each round both claim one batch at the same moment, each inside its own transaction that
		// stays open to the end. So from the first round on, each must skip rows the other has locked and not committed.
		var counts = new int[2];
		var done = false;
		using var rounds = new Barrier(2, _ => done = counts[0] + counts[1] == 0);
		List<Guid> Claimer(int me) => InRolledBackTx(cs, (db, q) =>
		{
			db.Database.ExecuteSqlRaw("SELECT 1"); // connect before the first round
			var mine = new List<Guid>();
			try
			{
				rounds.SignalAndWait(TimeSpan.FromSeconds(60));
				while (true)
				{
					var batch = ClaimAll(q, 20, 20);
					mine.AddRange(batch.Select(c => c.Id));
					counts[me] = batch.Count;
					if (!rounds.SignalAndWait(TimeSpan.FromSeconds(60)) || done) break;
				}
			}
			catch
			{
				rounds.RemoveParticipant(); // let the other claimer finish
				throw;
			}
			return mine;
		});

		var a = Task.Run(() => Claimer(0));
		var b = Task.Run(() => Claimer(1));
		try { Task.WaitAll(a, b); }
		catch (AggregateException ex)
		{
			Check.That("both claimers finish without error", false, ex.InnerExceptions.First().Message);
			return;
		}
		var mineA = a.Result.Where(ids.Contains).ToList();
		var mineB = b.Result.Where(ids.Contains).ToList();
		Check.That("both claimers got rows (they really competed)", mineA.Count > 0 && mineB.Count > 0, $"A {mineA.Count}, B {mineB.Count}");
		Check.That("no claimer saw a row twice", mineA.Distinct().Count() == mineA.Count && mineB.Distinct().Count() == mineB.Count);
		Check.Equal("intersection is empty", 0, mineA.Intersect(mineB).Count());
		Check.That("union is all 200", mineA.Union(mineB).ToHashSet().SetEquals(ids), $"A {mineA.Count}, B {mineB.Count}");
	}

	private static bool Record(PostgresNotificationQueue q, NotificationClaim claim, ClaimOutcome outcome) =>
		q.RecordAsync(claim, outcome, default).GetAwaiter().GetResult();

	private static bool Release(PostgresNotificationQueue q, NotificationClaim claim) => q.ReleaseAsync(claim, default).GetAwaiter().GetResult();

	private static void Queue_RecordIsFenced_StaleClaimCannotOverwrite(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var first = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			var second = Reclaim(db, q, id);
			Check.Equal("the other replica's claim is attempt 2", 2, second.AttemptCount);

			Check.That("recording with the stale claim affects nothing", !Record(q, first, new ClaimOutcome(NotificationStatus.Queued, "E", "stale", RetryAfter: TimeSpan.FromMinutes(1))));
			var row = Read(db, rows.Module)[id];
			Check.That("row unchanged by the stale record", row is { Status: 1, AttemptCount: 2, Locked: true, ErrorMessage: null });

			Check.That("recording with the live claim succeeds", Record(q, second, new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "p2")));
			row = Read(db, rows.Module)[id];
			Check.That("row Sent by the live claim", row is { Status: 2, ProviderMessageId: "p2", HasSentAt: true, Locked: false });
			Check.That("a record after the outcome is written affects nothing", !Record(q, second, new ClaimOutcome(NotificationStatus.Failed)));
			return 0;
		});
	}

	private static void Queue_RecordWritesEachOutcome(string cs)
	{
		using var rows = new Rows(cs);
		var retry = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
		var sent = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
		var invalid = rows.Insert(1, NotificationChannelKind.Fcm, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];
		var unknown = rows.Insert(1, NotificationChannelKind.WhatsApp, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			// Inside the rolled-back transaction: an attachment for the Sent row, two devices for the invalid one.
			db.Database.ExecuteSqlRaw("""INSERT INTO "NotificationAttachments" ("MessageId", "FileName", "ContentType", "Content") VALUES (@id, 'a.pdf', 'application/pdf', '0203'::bytea)""",
				new NpgsqlParameter("id", sent));
			var deviceId = db.Database.SqlQueryRaw<int>($"""
				INSERT INTO "NotificationDevices" ("UserId", "Platform", "Token", "TokenHash", "IsActive", "CreatedAt", "LastSeenAt")
				VALUES ('test-user', 1, 't', @hash, true, {Utc}, {Utc}) RETURNING "Id" AS "Value"
				""", new NpgsqlParameter("hash", rows.Module)).AsEnumerable().Single();
			db.Database.ExecuteSqlRaw("""UPDATE "NotificationMessages" SET "DeviceId" = @dev WHERE "Id" = @id""", new NpgsqlParameter("dev", deviceId), new NpgsqlParameter("id", invalid));

			var claims = ClaimAll(q, 10_000, 10_000).Where(c => c.Id == retry || c.Id == sent || c.Id == invalid || c.Id == unknown).ToDictionary(c => c.Id);
			Check.Equal("four claims of ours", 4, claims.Count);
			Check.That("all four records apply",
				Record(q, claims[retry], new ClaimOutcome(NotificationStatus.Queued, "421", "try later", RetryAfter: TimeSpan.FromMinutes(5)))
				& Record(q, claims[sent], new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "mail-1"))
				& Record(q, claims[invalid], new ClaimOutcome(NotificationStatus.Failed, "UNREGISTERED", "gone", DeactivateDeviceId: deviceId, DeactivatedReason: "UNREGISTERED"))
				& Record(q, claims[unknown], new ClaimOutcome(NotificationStatus.Unknown, "timeout", "Send timed out; not resent automatically.")));

			var state = Read(db, rows.Module);
			Check.That("retry: Queued, unlocked, due in 5 minutes (server UTC)", state[retry] is { Status: 0, Locked: false, ErrorCode: "421", ErrorMessage: "try later" }
				&& Math.Abs(state[retry].SecondsUntilNext - 300) < 30, state[retry].SecondsUntilNext.ToString("0.0"));
			Check.That("sent: Sent, SentAt, provider id, errors cleared", state[sent] is { Status: 2, HasSentAt: true, ProviderMessageId: "mail-1", ErrorCode: null, Locked: false });
			var content = db.Database.SqlQueryRaw<int>("""SELECT length("Content") AS "Value" FROM "NotificationAttachments" WHERE "MessageId" = @id""", new NpgsqlParameter("id", sent)).AsEnumerable().Single();
			Check.Equal("sent: attachment content deleted", 0, content);
			Check.That("invalid: Failed", state[invalid] is { Status: 5, ErrorCode: "UNREGISTERED" });
			var device = db.Database.SqlQueryRaw<string>("""SELECT ("IsActive"::text || '|' || coalesce("DeactivatedReason", '') || '|' || ("DeactivatedAt" IS NOT NULL)::text) AS "Value" FROM "NotificationDevices" WHERE "Id" = @dev""",
				new NpgsqlParameter("dev", deviceId)).AsEnumerable().Single();
			Check.Equal("invalid: device deactivated with the reason", "false|UNREGISTERED|true", device);
			Check.That("unknown: Unknown with the reason", state[unknown] is { Status: 9, ErrorMessage: "Send timed out; not resent automatically.", Locked: false });
			return 0;
		});
	}

	private static void Queue_ReleaseUnstarted_ReturnsToQueuedAndRestoresAttemptCount(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Sms, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0, attemptCount: 2)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var before = Read(db, rows.Module)[id].NextAttemptAt;
			var claim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			Check.That("release succeeds", Release(q, claim));
			var row = Read(db, rows.Module)[id];
			Check.That("released: Queued, attempt given back, unlocked, same due time",
				row is { Status: 0, AttemptCount: 2, Locked: false } && row.NextAttemptAt == before, $"{row.Status} {row.AttemptCount} {row.NextAttemptAt:o} vs {before:o}");
			return 0;
		});
	}

	private static void Queue_ReleaseIsFenced(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var first = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			var second = Reclaim(db, q, id);
			Check.That("release with a stale claim changes nothing", !Release(q, first));
			Check.That("row still held by the live claim", Read(db, rows.Module)[id] is { Status: 1, AttemptCount: 2, Locked: true });

			Record(q, second, new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "p"));
			Check.That("release after the outcome is written changes nothing", !Release(q, second) && Read(db, rows.Module)[id].Status == 2);
			return 0;
		});
	}

	/// <summary>What an administrator's "resend" does to a row: Queued again, attempts reset, one more requeue generation.</summary>
	private static NotificationClaim AdminResendAndReclaim(AppDbContext db, PostgresNotificationQueue q, Guid id)
	{
		db.Database.ExecuteSqlRaw("""UPDATE "NotificationMessages" SET "Status" = 0, "AttemptCount" = 0, "RequeueCount" = "RequeueCount" + 1, "LockedUntil" = NULL, "NextAttemptAt" = (now() AT TIME ZONE 'utc') - interval '3650 days' WHERE "Id" = @id""",
			new NpgsqlParameter("id", id));
		return ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
	}

	private static void Queue_RecordFencedByRequeueCount(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var oldClaim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			Check.Equal("old claim: attempt 1, generation 0", (1, 0), (oldClaim.AttemptCount, oldClaim.RequeueCount));
			var newClaim = AdminResendAndReclaim(db, q, id);
			Check.Equal("new claim: attempt 1 again, generation 1", (1, 1), (newClaim.AttemptCount, newClaim.RequeueCount));

			Check.That("the late answer of the old send (same AttemptCount) writes nothing", !Record(q, oldClaim, new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "old")));
			Check.That("row still Sending for the new attempt", Read(db, rows.Module)[id] is { Status: 1, AttemptCount: 1, Locked: true, ProviderMessageId: null });
			Check.That("the new claim records", Record(q, newClaim, new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "new")));
			Check.That("row Sent by the new claim", Read(db, rows.Module)[id] is { Status: 2, ProviderMessageId: "new" });
			return 0;
		});
	}

	private static void Queue_ReleaseFencedByRequeueCount(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0)[0];

		InRolledBackTx(cs, (db, q) =>
		{
			var oldClaim = ClaimAll(q, 10_000, 10_000).Single(c => c.Id == id);
			var newClaim = AdminResendAndReclaim(db, q, id);
			Check.That("release with the old generation's claim changes nothing", !Release(q, oldClaim));
			Check.That("row still held by the new claim", Read(db, rows.Module)[id] is { Status: 1, AttemptCount: 1, Locked: true });
			Check.That("release with the new claim works", Release(q, newClaim));
			return 0;
		});
	}

	private static readonly IReadOnlySet<NotificationChannelKind> Resendable = new HashSet<NotificationChannelKind>
	{
		NotificationChannelKind.Email, NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows,
	};

	private static void Queue_StaleEmailIsRequeued(string cs)
	{
		using var rows = new Rows(cs);
		var stale = rows.Insert(2, NotificationChannelKind.Email, NotificationStatus.Sending, nextAttemptOffset: -600, lockedOffset: -30);
		var staleSensitive = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Sending, nextAttemptOffset: -600, lockedOffset: -30, sensitive: true);

		InRolledBackTx(cs, (db, q) =>
		{
			var n = q.RecoverStaleAsync(Resendable, default).GetAwaiter().GetResult();
			var state = Read(db, rows.Module);
			Check.That("stale Email => Queued, due now, unlocked", stale.All(id => state[id] is { Status: 0, Locked: false, DueNow: true }));
			Check.That("stale sensitive Email => Unknown (a send-now row is never resent)", state[staleSensitive[0]].Status == 9);
			Check.That("count includes our rows", n >= 3, n.ToString());
			return 0;
		});
	}

	private static void Queue_StaleWhatsAppBecomesUnknown(string cs)
	{
		using var rows = new Rows(cs);
		var wa = rows.Insert(1, NotificationChannelKind.WhatsApp, NotificationStatus.Sending, lockedOffset: -30);
		var sms = rows.Insert(1, NotificationChannelKind.Sms, NotificationStatus.Sending, lockedOffset: -30);

		InRolledBackTx(cs, (db, q) =>
		{
			q.RecoverStaleAsync(Resendable, default).GetAwaiter().GetResult();
			var state = Read(db, rows.Module);
			foreach (var (name, id) in new[] { ("WhatsApp", wa[0]), ("Sms", sms[0]) })
				Check.That($"stale {name} => Unknown with the reason, unlocked",
					state[id] is { Status: 9, Locked: false } && state[id].ErrorMessage == "Process stopped while sending; not resent automatically.");
			return 0;
		});
	}

	private static void Queue_FreshLockIsLeftAlone(string cs)
	{
		using var rows = new Rows(cs);
		var email = rows.Insert(1, NotificationChannelKind.Email, NotificationStatus.Sending, lockedOffset: 90);
		var wa = rows.Insert(1, NotificationChannelKind.WhatsApp, NotificationStatus.Sending, lockedOffset: 90);

		InRolledBackTx(cs, (db, q) =>
		{
			q.RecoverStaleAsync(Resendable, default).GetAwaiter().GetResult();
			var state = Read(db, rows.Module);
			Check.That("rows still inside their lock stay Sending", state[email[0]] is { Status: 1, Locked: true } && state[wa[0]] is { Status: 1, Locked: true });
			return 0;
		});
	}
}
