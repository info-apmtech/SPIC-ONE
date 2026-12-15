using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Notifications;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Dispatch;
using Spic.Infrastructure.Data;
using SpicAPI.Notifications;

namespace SPIC.RegressionHarness;

/// <summary>
/// The administrator's message actions against the dispatcher and against each other, on a real PostgreSQL named by env var
/// <c>SPIC_TEST_PG</c> (the local dev database only). The races need several connections, so rows are inserted committed with a
/// unique <c>SourceModule</c>; <c>Dispose</c> deletes the messages and their audit rows (the audit table has no foreign key, so
/// it is deleted by TargetId) even when a check fails. Every caller gets its OWN <see cref="AppDbContext"/> and service, as two
/// API replicas would. The service's contexts use EnableRetryOnFailure, as the API's pool does, so the execution-strategy path runs.
/// </summary>
internal static class NotificationAdminPostgresTests
{
	private const string Utc = "(now() AT TIME ZONE 'utc')";
	private static readonly TimeSpan Lock = TimeSpan.FromMinutes(2);

	public static void Run()
	{
		Console.WriteLine("Notification admin actions (PostgreSQL)");
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  notification admin actions (SPIC_TEST_PG not set)");
			return;
		}

		AdminPg_CancelWaitsForClaimAndRefusesSending(cs);
		AdminPg_CancelBeforeClaimWins(cs);
		AdminPg_ConcurrentResendsApplyOnce(cs);
		AdminPg_LateOldClaimCannotOverwriteResend(cs);
		AdminPg_MarkSentStopsLateWrite(cs);
		AdminPg_ClientDeleteKeepsMessagesAndDeviceDeactivate(cs);
		Pg_AdminCancel_EmptiesAttachment(cs);
		Pg_AdminResend_RefusedWhenAttachmentEmptied(cs);
	}

	private static void AddAttachment(string cs, Guid id, string hex) =>
		ExecSql(cs, $"""INSERT INTO "NotificationAttachments" ("MessageId", "FileName", "ContentType", "Content") VALUES (@id, 'a.pdf', 'application/pdf', '\x{hex}'::bytea)""", ("id", id));

	private static long AttachmentBytes(string cs, Guid id) =>
		ScalarLong(cs, """SELECT coalesce(sum(length("Content")), -1) FROM "NotificationAttachments" WHERE "MessageId" = @id""", ("id", id));

	private static void Pg_AdminCancel_EmptiesAttachment(string cs)
	{
		using var rows = new Rows(cs);
		var id = rows.Insert(NotificationChannelKind.Email, NotificationStatus.Queued);
		AddAttachment(cs, id, "0203");
		Check.Equal("Pg_AdminCancel: bytes present before", 2L, AttachmentBytes(cs, id));
		var result = Apply(cs, id, NotificationAdminMessageAction.Cancel);
		Check.That("Pg_AdminCancel: succeeds", result.Success, result.Message);
		Check.That("Pg_AdminCancel: row is Skipped / CANCELLED", State(cs, id) is { Status: 7, ErrorCode: "CANCELLED" });
		Check.Equal("Pg_AdminCancel: content emptied, attachment row kept", 0L, AttachmentBytes(cs, id));
	}

	private static void Pg_AdminResend_RefusedWhenAttachmentEmptied(string cs)
	{
		foreach (var (status, action, confirm) in new[]
		{
			(NotificationStatus.Failed, NotificationAdminMessageAction.Resend, false),
			(NotificationStatus.Unknown, NotificationAdminMessageAction.ResendUnknown, true),
		})
		{
			var name = $"Pg_AdminResend_Refused {action}";
			using var rows = new Rows(cs);
			var id = rows.Insert(NotificationChannelKind.Email, status, attemptCount: 3);
			AddAttachment(cs, id, "");
			var before = State(cs, id);
			var result = Apply(cs, id, action, confirm);
			Check.That($"{name}: refused with 400 and the message", !result.Success && result.Outcome == NotificationAdminOutcome.BadRequest
				&& result.Message == "The attachment is no longer stored. Send it again from the module.", result.Message);
			Check.Equal($"{name}: row unchanged (status, RequeueCount, attempts)", before, State(cs, id));
			Check.Equal($"{name}: no audit row", 0, AuditCount(cs, id));

			// Control: with the bytes present the same resend goes through.
			var ok = rows.Insert(NotificationChannelKind.Email, status, attemptCount: 3);
			AddAttachment(cs, ok, "0203");
			var done = Apply(cs, ok, action, confirm);
			Check.That($"{name}: control with bytes present succeeds", done.Success, done.Message);
			Check.Equal($"{name}: control bytes kept", 2L, AttachmentBytes(cs, ok));
		}
	}

	private static long ScalarLong(string cs, string sql, params (string, object)[] ps)
	{
		using var conn = new NpgsqlConnection(cs);
		conn.Open();
		using var cmd = new NpgsqlCommand(sql, conn);
		foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
		return Convert.ToInt64(cmd.ExecuteScalar());
	}

	private static void ExecSql(string cs, string sql, params (string, object)[] ps)
	{
		using var conn = new NpgsqlConnection(cs);
		conn.Open();
		using var cmd = new NpgsqlCommand(sql, conn);
		foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
		cmd.ExecuteNonQuery();
	}

	/// <summary>
	/// Deleting a client keeps its messages (the real ON DELETE SET NULL; SourceModule untouched) and audits once; a device is
	/// deactivated once through the FOR UPDATE path and a second call is a Conflict. Cleans its own rows, audit by TargetId.
	/// </summary>
	private static void AdminPg_ClientDeleteKeepsMessagesAndDeviceDeactivate(string cs)
	{
		var tag = Guid.NewGuid().ToString("N");
		var tokenHash = "hash-" + tag;
		var rows = new Rows(cs);
		int clientId = 0, deviceId = 0;
		Guid msgId = Guid.Empty;
		try
		{
			var edit = new NotificationAdminClientEditDto
			{
				Name = "pgtest-" + tag[..8], AllowedChannels = new[] { NotificationChannelKind.Email }, RateLimitPerMinute = 10,
			};
			NotificationAdminResult<NotificationAdminClientKeyDto> created;
			using (var db = NewServiceDb(cs)) created = Await(NewService(db).CreateClientAsync(edit, "u1", "Admin u1", CancellationToken.None));
			Check.Equal("AdminPg_ClientDelete: create is Ok", NotificationAdminOutcome.Ok, created.Outcome);
			clientId = created.Value!.Client.Id;

			msgId = rows.Insert(NotificationChannelKind.Email, NotificationStatus.Sent);
			ExecSql(cs, "UPDATE \"NotificationMessages\" SET \"ClientId\" = @c, \"SourceModule\" = @m WHERE \"Id\" = @id",
				("c", clientId), ("m", $"ext:id:{clientId}"), ("id", msgId));

			NotificationAdminResult<object> deleted;
			using (var db = NewServiceDb(cs)) deleted = Await(NewService(db).DeleteClientAsync(clientId, "u1", "Admin u1", CancellationToken.None));
			Check.Equal("AdminPg_ClientDelete: delete is Ok", NotificationAdminOutcome.Ok, deleted.Outcome);
			Check.Equal("AdminPg_ClientDelete: client row gone", 0L, ScalarLong(cs, "SELECT count(*) FROM \"NotificationApiClients\" WHERE \"Id\" = @id", ("id", clientId)));
			Check.Equal("AdminPg_ClientDelete: message kept", 1L, ScalarLong(cs, "SELECT count(*) FROM \"NotificationMessages\" WHERE \"Id\" = @id", ("id", msgId)));
			Check.Equal("AdminPg_ClientDelete: ClientId set to null by the foreign key", 1L,
				ScalarLong(cs, "SELECT count(*) FROM \"NotificationMessages\" WHERE \"Id\" = @id AND \"ClientId\" IS NULL", ("id", msgId)));
			Check.Equal("AdminPg_ClientDelete: SourceModule unchanged", 1L,
				ScalarLong(cs, "SELECT count(*) FROM \"NotificationMessages\" WHERE \"Id\" = @id AND \"SourceModule\" = @m", ("id", msgId), ("m", $"ext:id:{clientId}")));
			Check.Equal("AdminPg_ClientDelete: one ClientDelete audit row", 1L,
				ScalarLong(cs, "SELECT count(*) FROM \"NotificationAdminActions\" WHERE \"Action\" = 'ClientDelete' AND \"TargetType\" = 'Client' AND \"TargetId\" = @t", ("t", clientId.ToString())));

			using (var conn = new NpgsqlConnection(cs))
			{
				conn.Open();
				using var cmd = new NpgsqlCommand($"""
					INSERT INTO "NotificationDevices" ("UserId", "Platform", "Token", "TokenHash", "IsActive", "CreatedAt", "LastSeenAt")
					VALUES (@u, 1, @tok, @hash, true, {Utc}, {Utc}) RETURNING "Id"
					""", conn);
				cmd.Parameters.AddWithValue("u", "pgtest-user-" + tag);
				cmd.Parameters.AddWithValue("tok", "tok-" + tag);
				cmd.Parameters.AddWithValue("hash", tokenHash);
				deviceId = Convert.ToInt32(cmd.ExecuteScalar());
			}

			NotificationAdminResult<object> first, second;
			using (var db = NewServiceDb(cs)) first = Await(NewService(db).DeactivateDeviceAsync(deviceId, "u1", "Admin u1", CancellationToken.None));
			using (var db = NewServiceDb(cs)) second = Await(NewService(db).DeactivateDeviceAsync(deviceId, "u1", "Admin u1", CancellationToken.None));
			Check.Equal("AdminPg_DeviceDeactivate: first call is Ok", NotificationAdminOutcome.Ok, first.Outcome);
			Check.Equal("AdminPg_DeviceDeactivate: second call is Conflict", NotificationAdminOutcome.Conflict, second.Outcome);
			Check.Equal("AdminPg_DeviceDeactivate: inactive with reason admin", 1L,
				ScalarLong(cs, "SELECT count(*) FROM \"NotificationDevices\" WHERE \"Id\" = @id AND NOT \"IsActive\" AND \"DeactivatedReason\" = 'admin' AND \"DeactivatedAt\" IS NOT NULL", ("id", deviceId)));
			Check.Equal("AdminPg_DeviceDeactivate: exactly one audit row", 1L,
				ScalarLong(cs, "SELECT count(*) FROM \"NotificationAdminActions\" WHERE \"Action\" = 'DeviceDeactivate' AND \"TargetType\" = 'Device' AND \"TargetId\" = @t", ("t", deviceId.ToString())));
		}
		finally
		{
			if (msgId != Guid.Empty) ExecSql(cs, "DELETE FROM \"NotificationMessages\" WHERE \"Id\" = @id", ("id", msgId));
			rows.Dispose();
			if (clientId != 0)
			{
				ExecSql(cs, "DELETE FROM \"NotificationApiClients\" WHERE \"Id\" = @id", ("id", clientId));
				ExecSql(cs, "DELETE FROM \"NotificationAdminActions\" WHERE \"TargetType\" = 'Client' AND \"TargetId\" = @t", ("t", clientId.ToString()));
			}
			ExecSql(cs, "DELETE FROM \"NotificationDevices\" WHERE \"TokenHash\" = @h", ("h", tokenHash));
			if (deviceId != 0) ExecSql(cs, "DELETE FROM \"NotificationAdminActions\" WHERE \"TargetType\" = 'Device' AND \"TargetId\" = @t", ("t", deviceId.ToString()));
		}
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Rows : IDisposable
	{
		private readonly string _cs;
		public readonly string Module = "test-" + Guid.NewGuid().ToString("N");

		public Rows(string cs) => _cs = cs;

		public Guid Insert(NotificationChannelKind channel, NotificationStatus status, double nextAttemptOffset = -3650 * 86400.0, int attemptCount = 0)
		{
			var id = Guid.NewGuid();
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var cmd = new NpgsqlCommand($"""
				INSERT INTO "NotificationMessages" ("Id", "Channel", "Recipient", "Title", "SourceModule", "Status", "Priority", "Sensitive",
				    "AttemptCount", "RequeueCount", "NextAttemptAt", "CreatedAt")
				VALUES (@id, @channel, 'test-recipient', 'test', @module, @status, 1, false, @attempts, 0,
				    {Utc} + make_interval(secs => @next), {Utc})
				""", conn);
			cmd.Parameters.AddWithValue("id", id);
			cmd.Parameters.AddWithValue("channel", (int)channel);
			cmd.Parameters.AddWithValue("module", Module);
			cmd.Parameters.AddWithValue("status", (int)status);
			cmd.Parameters.AddWithValue("attempts", attemptCount);
			cmd.Parameters.AddWithValue("next", nextAttemptOffset);
			cmd.ExecuteNonQuery();
			return id;
		}

		public void Exec(string sql, Guid id)
		{
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var cmd = new NpgsqlCommand(sql, conn);
			cmd.Parameters.AddWithValue("id", id);
			cmd.ExecuteNonQuery();
		}

		public void Dispose()
		{
			using var conn = new NpgsqlConnection(_cs);
			conn.Open();
			using var audit = new NpgsqlCommand("""
				DELETE FROM "NotificationAdminActions" WHERE "TargetType" = 'Message'
				  AND "TargetId" IN (SELECT "Id"::text FROM "NotificationMessages" WHERE "SourceModule" = @module)
				""", conn);
			audit.Parameters.AddWithValue("module", Module);
			audit.ExecuteNonQuery();
			using var cmd = new NpgsqlCommand("""DELETE FROM "NotificationMessages" WHERE "SourceModule" = @module""", conn);
			cmd.Parameters.AddWithValue("module", Module);
			cmd.ExecuteNonQuery();
		}
	}

	private sealed record RowState(int Status, int AttemptCount, int RequeueCount, string? ErrorCode, string? ErrorMessage, bool Locked);

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	/// <summary>A context for the admin service, as the API builds it (retry on failure).</summary>
	private static AppDbContext NewServiceDb(string cs) =>
		new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs, o => o.EnableRetryOnFailure()).Options);

	private static AppDbContext NewDb(string cs) => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);

	private static NotificationAdminService NewService(AppDbContext db) =>
		new(db, new Monitor<NotificationOptions>(new NotificationOptions()), Array.Empty<INotificationChannel>(), NullLogger<NotificationAdminService>.Instance);

	/// <summary>One admin call on its own context and service instance.</summary>
	private static Task<NotificationAdminActionResult> ApplyOwn(string cs, Guid id, NotificationAdminMessageAction action, bool confirm = false, string user = "u1") =>
		Task.Run(async () =>
		{
			await using var db = NewServiceDb(cs);
			return await NewService(db).ApplyAsync(id, action, confirm, user, "Admin " + user, CancellationToken.None);
		});

	private static NotificationAdminActionResult Apply(string cs, Guid id, NotificationAdminMessageAction action, bool confirm = false) =>
		Await(ApplyOwn(cs, id, action, confirm));

	private static T Await<T>(Task<T> task, string what = "task")
	{
		if (!task.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException($"{what} did not finish in 60 s");
		return task.Result;
	}

	private static RowState State(string cs, Guid id)
	{
		using var db = NewDb(cs);
		return db.Database.SqlQueryRaw<RowState>("""
			SELECT "Status", "AttemptCount", "RequeueCount", "ErrorCode", "ErrorMessage", "LockedUntil" IS NOT NULL AS "Locked"
			FROM "NotificationMessages" WHERE "Id" = @id
			""", new NpgsqlParameter("id", id)).ToList().Single();
	}

	private static int AuditCount(string cs, Guid id)
	{
		using var db = NewDb(cs);
		return db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "NotificationAdminActions" WHERE "TargetType" = 'Message' AND "TargetId" = @id""",
			new NpgsqlParameter("id", id.ToString("D"))).AsEnumerable().Single();
	}

	private static NotificationClaim Claim(string cs, Guid id, Action<NotificationChannelKind>? hook = null)
	{
		using var db = NewDb(cs);
		var q = new PostgresNotificationQueue(db) { AfterKindClaimed = hook };
		return q.ClaimBatchAsync(10_000, 10_000, Lock, default).GetAwaiter().GetResult().Single(c => c.Id == id);
	}

	private static List<NotificationClaim> ClaimAll(string cs)
	{
		using var db = NewDb(cs);
		return new PostgresNotificationQueue(db).ClaimBatchAsync(10_000, 10_000, Lock, default).GetAwaiter().GetResult().ToList();
	}

	private static bool Record(string cs, NotificationClaim claim, ClaimOutcome outcome)
	{
		using var db = NewDb(cs);
		return new PostgresNotificationQueue(db).RecordAsync(claim, outcome, default).GetAwaiter().GetResult();
	}

	private static int Sweep(string cs)
	{
		using var db = NewDb(cs);
		return new PostgresNotificationQueue(db).RecoverStaleAsync(Resendable, default).GetAwaiter().GetResult();
	}

	private static readonly IReadOnlySet<NotificationChannelKind> Resendable = new HashSet<NotificationChannelKind>
	{
		NotificationChannelKind.Email, NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows,
	};

	private const string LockInThePast = """UPDATE "NotificationMessages" SET "LockedUntil" = (now() AT TIME ZONE 'utc') - interval '1 minute' WHERE "Id" = @id""";
	private const string DueLongAgo = """UPDATE "NotificationMessages" SET "NextAttemptAt" = (now() AT TIME ZONE 'utc') - interval '3650 days' WHERE "Id" = @id""";

	/// <summary>A WhatsApp row claimed (claim A), its lock forced into the past and swept: Unknown.</summary>
	private static NotificationClaim ClaimThenSweepToUnknown(string cs, Rows rows, string name, out Guid id)
	{
		id = rows.Insert(NotificationChannelKind.WhatsApp, NotificationStatus.Queued);
		var a = Claim(cs, id);
		Check.Equal($"{name}: claim A is attempt 1, generation 0", (1, 0), (a.AttemptCount, a.RequeueCount));
		rows.Exec(LockInThePast, id);
		Sweep(cs);
		Check.Equal($"{name}: the sweep leaves the row Unknown", (int)NotificationStatus.Unknown, State(cs, id).Status);
		return a;
	}

	// ---- tests ------------------------------------------------------------------------------------

	private static void AdminPg_CancelWaitsForClaimAndRefusesSending(string cs)
	{
		const string name = "cancel vs claim";
		using var rows = new Rows(cs);
		var id = rows.Insert(NotificationChannelKind.Email, NotificationStatus.Queued);

		Task<NotificationAdminActionResult>? cancel = null;
		var sawLockWait = false;
		var blocked = false;
		// Runs inside the claim transaction, after the UPDATE took the row lock and before the commit.
		void Hook(NotificationChannelKind kind)
		{
			if (cancel != null) return;
			cancel = ApplyOwn(cs, id, NotificationAdminMessageAction.Cancel);
			// Poll until PostgreSQL itself reports a session waiting on a lock (the cancel's FOR UPDATE), up to 10 s.
			using var conn = new NpgsqlConnection(cs);
			conn.Open();
			using var cmd = new NpgsqlCommand("""SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()""", conn);
			var until = DateTime.UtcNow.AddSeconds(10);
			while (DateTime.UtcNow < until && !(sawLockWait = Convert.ToInt64(cmd.ExecuteScalar()) >= 1)) Thread.Sleep(50);
			blocked = !cancel.IsCompleted;
		}

		var claim = Claim(cs, id, Hook);
		Check.Equal($"{name}: the claim won (attempt 1)", 1, claim.AttemptCount);
		Check.That($"{name}: the cancel was started inside the claim transaction", cancel != null);
		Check.That($"{name}: PostgreSQL showed a session waiting on a lock while the claim was open", sawLockWait);
		Check.That($"{name}: the cancel had not completed while the claim was open (blocked on the row lock)", blocked);

		var result = Await(cancel!, "cancel");
		Check.Equal($"{name}: the cancel is refused as a conflict", NotificationAdminOutcome.Conflict, result.Outcome);
		Check.That($"{name}: the message says it is being sent", !result.Success && result.Message.Contains("being sent right now"), result.Message);
		var row = State(cs, id);
		Check.That($"{name}: the row is Sending, untouched by the cancel", row is { Status: 1, ErrorCode: null, Locked: true });
		Check.Equal($"{name}: no audit row", 0, AuditCount(cs, id));
	}

	private static void AdminPg_CancelBeforeClaimWins(string cs)
	{
		const string name = "cancel before claim";
		using var rows = new Rows(cs);
		var id = rows.Insert(NotificationChannelKind.Email, NotificationStatus.Queued);

		var result = Apply(cs, id, NotificationAdminMessageAction.Cancel);
		Check.That($"{name}: the cancel succeeds", result.Success && result.Outcome == NotificationAdminOutcome.Ok, result.Message);
		Check.That($"{name}: the dispatcher claims nothing of ours", !ClaimAll(cs).Any(c => c.Id == id));
		var row = State(cs, id);
		Check.That($"{name}: the row is Skipped with CANCELLED", row is { Status: 7, ErrorCode: "CANCELLED", AttemptCount: 0 }, $"{row.Status}/{row.ErrorCode}");
		Check.Equal($"{name}: one audit row", 1, AuditCount(cs, id));
	}

	private static void AdminPg_ConcurrentResendsApplyOnce(string cs)
	{
		const string name = "concurrent resends";
		const int callers = 8;
		using var rows = new Rows(cs);
		var id = rows.Insert(NotificationChannelKind.Email, NotificationStatus.Failed, nextAttemptOffset: -60, attemptCount: 3);

		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var tasks = Enumerable.Range(0, callers).Select(i => Task.Run(async () =>
		{
			await using var db = NewServiceDb(cs);
			var service = NewService(db);
			await gate.Task;
			return await service.ApplyAsync(id, NotificationAdminMessageAction.Resend, false, "u" + i, "Admin " + i, CancellationToken.None);
		})).ToArray();
		Thread.Sleep(300); // let every caller build its context and reach the gate
		gate.SetResult();
		var results = tasks.Select(t => Await(t, "resend")).ToList();

		Check.Equal($"{name}: exactly one resend is Ok", 1, results.Count(r => r.Success && r.Outcome == NotificationAdminOutcome.Ok));
		var losers = results.Where(r => !r.Success).ToList();
		Check.That($"{name}: the other seven are Conflict, 'not available for a Queued message'",
			losers.Count == callers - 1 && losers.All(r => r.Outcome == NotificationAdminOutcome.Conflict && r.Message.Contains("not available for a Queued message")),
			string.Join(" | ", losers.Select(r => $"{r.Outcome}: {r.Message}")));
		var row = State(cs, id);
		Check.That($"{name}: Queued, RequeueCount 1, attempts reset", row is { Status: 0, RequeueCount: 1, AttemptCount: 0 }, $"{row.Status}/{row.RequeueCount}/{row.AttemptCount}");
		Check.Equal($"{name}: one audit row", 1, AuditCount(cs, id));
	}

	private static void AdminPg_LateOldClaimCannotOverwriteResend(string cs)
	{
		const string name = "late old claim";
		using var rows = new Rows(cs);
		var a = ClaimThenSweepToUnknown(cs, rows, name, out var id);

		var resend = Apply(cs, id, NotificationAdminMessageAction.ResendUnknown, confirm: true);
		Check.That($"{name}: the confirmed resend of the Unknown row succeeds", resend.Success, resend.Message);
		Check.That($"{name}: row Queued, generation 1", State(cs, id) is { Status: 0, RequeueCount: 1, AttemptCount: 0 });

		rows.Exec(DueLongAgo, id); // the service sets NextAttemptAt to the client's now; make it due regardless of clock skew
		var b = Claim(cs, id);
		Check.Equal($"{name}: claim B is attempt 1, generation 1", (1, 1), (b.AttemptCount, b.RequeueCount));

		Check.That($"{name}: the hung old send's late 'Sent' writes nothing", !Record(cs, a, new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: "old")));
		Check.That($"{name}: row still Sending for the new attempt", State(cs, id) is { Status: 1, Locked: true });
		Check.That($"{name}: the new attempt records its own outcome", Record(cs, b, new ClaimOutcome(NotificationStatus.Failed, "E", "new failed")));
		Check.Equal($"{name}: row is Failed", (int)NotificationStatus.Failed, State(cs, id).Status);
	}

	private static void AdminPg_MarkSentStopsLateWrite(string cs)
	{
		const string name = "mark sent";
		using var rows = new Rows(cs);
		var a = ClaimThenSweepToUnknown(cs, rows, name, out var id);

		var marked = Apply(cs, id, NotificationAdminMessageAction.MarkSent);
		Check.That($"{name}: MarkSent succeeds", marked.Success, marked.Message);
		Check.That($"{name}: the old send's late 'Failed' writes nothing", !Record(cs, a, new ClaimOutcome(NotificationStatus.Failed, "late", "late failure")));
		var row = State(cs, id);
		Check.That($"{name}: row stays Sent with MARKED_SENT, unlocked", row is { Status: 2, ErrorCode: "MARKED_SENT", Locked: false }, $"{row.Status}/{row.ErrorCode}");
		Check.Equal($"{name}: one audit row", 1, AuditCount(cs, id));
	}
}
