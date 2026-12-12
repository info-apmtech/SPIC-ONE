using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SPIC.Core.Entities;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>
/// <see cref="WhatsAppReceiptHandler"/> against a real PostgreSQL named by env var <c>SPIC_TEST_PG</c> (local dev database
/// only): receipts are applied by one conditional UPDATE, so an out-of-order receipt can never move a row backwards.
/// Test rows carry a unique <c>SourceModule</c> and are deleted in a finally.
/// </summary>
internal static class NotificationReceiptPostgresTests
{
	public static void Run()
	{
		Console.WriteLine("Notification receipts (PostgreSQL)");
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  notification receipt Postgres tests (SPIC_TEST_PG not set)");
			return;
		}

		Receipt_Pg_DeliveredThenRead_EndsRead(cs);
		Receipt_Pg_ReadThenDelivered_StaysRead_KeepsReadAt(cs);
		Receipt_Pg_FailedAfterRead_Ignored(cs);
		Receipt_Pg_FailedOnSent_SetsFailedWithCode(cs);
		Receipt_Pg_UnknownRowAcceptsDelivered(cs);
	}

	private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

	// Npgsql's legacy timestamp behaviour (the API sets it) reads timestamptz back as Local; compare instants in UTC.
	private static AppDbContext NewDb(string cs) => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);

	private sealed class Fx : IDisposable
	{
		private readonly string _cs;
		public readonly string Module = "test-" + Guid.NewGuid().ToString("N");
		public readonly string Wamid = "wamid.test." + Guid.NewGuid().ToString("N");
		public readonly WhatsAppReceiptHandler Handler;

		public Fx(string cs, NotificationStatus status, string? errorCode = null, string? errorMessage = null)
		{
			_cs = cs;
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
			Handler = new WhatsAppReceiptHandler(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<WhatsAppReceiptHandler>.Instance);
			using var conn = new NpgsqlConnection(cs);
			conn.Open();
			using var cmd = new NpgsqlCommand("""
				INSERT INTO "NotificationMessages" ("Id", "Channel", "Recipient", "Title", "SourceModule", "Status", "Priority", "Sensitive",
				    "AttemptCount", "RequeueCount", "NextAttemptAt", "CreatedAt", "ProviderMessageId", "ErrorCode", "ErrorMessage")
				VALUES (@id, 3, 'test-recipient', 'test', @module, @status, 0, false, 1, 0,
				    now() AT TIME ZONE 'utc', now() AT TIME ZONE 'utc', @wamid, @code, @msg)
				""", conn);
			cmd.Parameters.AddWithValue("id", Guid.NewGuid());
			cmd.Parameters.AddWithValue("module", Module);
			cmd.Parameters.AddWithValue("status", (int)status);
			cmd.Parameters.AddWithValue("wamid", Wamid);
			cmd.Parameters.Add(new NpgsqlParameter("code", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)errorCode ?? DBNull.Value });
			cmd.Parameters.Add(new NpgsqlParameter("msg", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)errorMessage ?? DBNull.Value });
			cmd.ExecuteNonQuery();
		}

		public void Apply(WhatsAppDeliveryState s, DateTimeOffset? at, int? code = null, string? msg = null) =>
			Handler.OnStatusUpdatedAsync(new WhatsAppStatusUpdate(Wamid, "919876543210", s, at, code, msg), CancellationToken.None).GetAwaiter().GetResult();

		public NotificationMessage Row()
		{
			using var db = NewDb(_cs);
			return db.NotificationMessages.AsNoTracking().Single(m => m.SourceModule == Module);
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

	private static void Receipt_Pg_DeliveredThenRead_EndsRead(string cs)
	{
		using var fx = new Fx(cs, NotificationStatus.Sent);
		fx.Apply(WhatsAppDeliveryState.Delivered, T0);
		fx.Apply(WhatsAppDeliveryState.Read, T0.AddMinutes(2));
		var r = fx.Row();
		Check.That("Pg receipt: Delivered then Read ends Read with both times",
			r.Status == NotificationStatus.Read && r.DeliveredAt?.ToUniversalTime() == T0.UtcDateTime && r.ReadAt?.ToUniversalTime() == T0.AddMinutes(2).UtcDateTime, Dump(r));
	}

	private static void Receipt_Pg_ReadThenDelivered_StaysRead_KeepsReadAt(string cs)
	{
		using var fx = new Fx(cs, NotificationStatus.Sent);
		fx.Apply(WhatsAppDeliveryState.Read, T0);
		var before = fx.Row();
		Check.That("Pg receipt: Read straight from Sent sets ReadAt and DeliveredAt",
			before.Status == NotificationStatus.Read && before.ReadAt?.ToUniversalTime() == T0.UtcDateTime && before.DeliveredAt?.ToUniversalTime() == T0.UtcDateTime, Dump(before));
		fx.Apply(WhatsAppDeliveryState.Delivered, T0.AddMinutes(5));
		var after = fx.Row();
		Check.That("Pg receipt: late Delivered stays Read and keeps ReadAt",
			after.Status == NotificationStatus.Read && after.ReadAt?.ToUniversalTime() == before.ReadAt?.ToUniversalTime() && after.DeliveredAt?.ToUniversalTime() == before.DeliveredAt?.ToUniversalTime());
	}

	private static void Receipt_Pg_FailedAfterRead_Ignored(string cs)
	{
		using var fx = new Fx(cs, NotificationStatus.Sent);
		fx.Apply(WhatsAppDeliveryState.Read, T0);
		fx.Apply(WhatsAppDeliveryState.Failed, T0, 131026, "late");
		var r = fx.Row();
		Check.That("Pg receipt: Failed after Read is ignored", r.Status == NotificationStatus.Read && r.ErrorCode == null && r.ErrorMessage == null);
	}

	private static void Receipt_Pg_FailedOnSent_SetsFailedWithCode(string cs)
	{
		using var fx = new Fx(cs, NotificationStatus.Sent);
		fx.Apply(WhatsAppDeliveryState.Failed, T0, 131026, "Message undeliverable");
		var r = fx.Row();
		Check.That("Pg receipt: Failed on Sent sets Failed with code and message",
			r.Status == NotificationStatus.Failed && r.ErrorCode == "131026" && r.ErrorMessage == "Message undeliverable");
	}

	private static void Receipt_Pg_UnknownRowAcceptsDelivered(string cs)
	{
		using var fx = new Fx(cs, NotificationStatus.Unknown, "Exception", "no clear answer");
		fx.Apply(WhatsAppDeliveryState.Delivered, T0);
		var r = fx.Row();
		Check.That("Pg receipt: Unknown row accepts Delivered and clears the error",
			r.Status == NotificationStatus.Delivered && r.DeliveredAt?.ToUniversalTime() == T0.UtcDateTime && r.ErrorCode == null && r.ErrorMessage == null, Dump(r));
	}

	private static string Dump(NotificationMessage r) =>
		$"status={r.Status} delivered={r.DeliveredAt:o} read={r.ReadAt:o} code={r.ErrorCode} msg={r.ErrorMessage}";
}
