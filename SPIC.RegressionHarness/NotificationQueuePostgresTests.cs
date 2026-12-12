using Microsoft.EntityFrameworkCore;
using Npgsql;
using SPIC.Core.Entities;
using SPIC.Notifications.Dispatch;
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
		Queue_HighPriorityFirst(cs);
		Queue_TwoClaimersNeverShareARow(cs);
		Queue_StaleEmailIsRequeued(cs);
		Queue_StaleWhatsAppBecomesUnknown(cs);
		Queue_FreshLockIsLeftAlone(cs);
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Rows : IDisposable
	{
		private readonly string _cs;
		public readonly string Module = "test-" + Guid.NewGuid().ToString("N");

		public Rows(string cs) => _cs = cs;

		/// <summary>Inserts committed rows. Offsets are seconds from the server's UTC now.</summary>
		public List<Guid> Insert(int count, NotificationChannelKind channel, NotificationStatus status, NotificationPriority priority = NotificationPriority.Normal,
			double nextAttemptOffset = -60, double? lockedOffset = null, bool sensitive = false)
		{
			var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var cmd = new NpgsqlCommand($"""
				INSERT INTO "NotificationMessages" ("Id", "Channel", "Recipient", "Title", "SourceModule", "Status", "Priority", "Sensitive",
				    "AttemptCount", "RequeueCount", "NextAttemptAt", "LockedUntil", "CreatedAt")
				SELECT id, @channel, 'test-recipient', 'test', @module, @status, @priority, @sensitive, 0, 0,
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

	private sealed record RowState(Guid Id, int Status, int AttemptCount, bool Locked, bool DueNow, string? ErrorMessage);

	private static Dictionary<Guid, RowState> Read(AppDbContext db, string module) =>
		db.Database.SqlQueryRaw<RowState>($"""
			SELECT "Id", "Status", "AttemptCount", "LockedUntil" IS NOT NULL AS "Locked",
			       "NextAttemptAt" <= {Utc} + interval '1 second' AS "DueNow", "ErrorMessage"
			FROM "NotificationMessages" WHERE "SourceModule" = @module
			""", new NpgsqlParameter("module", module)).ToList().ToDictionary(r => r.Id);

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
			var claimed = q.ClaimBatchAsync(10_000, Lock, default).GetAwaiter().GetResult().ToHashSet();
			var ours = claimed.Where(id => due.Concat(future).Concat(sent).Concat(failed).Contains(id)).ToHashSet();
			Check.That("exactly the due Queued rows are claimed", ours.SetEquals(due), $"{ours.Count} of ours claimed");
			var state = Read(db, rows.Module);
			Check.That("claimed rows: Sending, AttemptCount 1, locked", due.All(id => state[id] is { Status: 1, AttemptCount: 1, Locked: true }));
			Check.That("unclaimed rows untouched", future.Concat(sent).Concat(failed).All(id => state[id].AttemptCount == 0 && !state[id].Locked));
			Check.That("a second claim finds none of ours", !q.ClaimBatchAsync(10_000, Lock, default).GetAwaiter().GetResult().Any(due.Contains));
			return 0;
		});
	}

	private static void Queue_HighPriorityFirst(string cs)
	{
		using var rows = new Rows(cs);
		// Ten years overdue: older than any real row, so High ones of ours sort first even if the database holds others.
		var normal = rows.Insert(3, NotificationChannelKind.Email, NotificationStatus.Queued, nextAttemptOffset: -3650 * 86400.0);
		var high = rows.Insert(2, NotificationChannelKind.Email, NotificationStatus.Queued, NotificationPriority.High, nextAttemptOffset: -3650 * 86400.0 + 60);

		InRolledBackTx(cs, (db, q) =>
		{
			var claimed = q.ClaimBatchAsync(2, Lock, default).GetAwaiter().GetResult();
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
					var batch = q.ClaimBatchAsync(20, Lock, default).GetAwaiter().GetResult();
					mine.AddRange(batch);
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
