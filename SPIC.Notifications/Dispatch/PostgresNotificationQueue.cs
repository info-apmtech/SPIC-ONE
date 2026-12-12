using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The outbox queue on <c>NotificationMessages</c>, over the <see cref="AppDbContext"/>'s own connection (and its
/// transaction, if one is open). The timestamp columns are <c>timestamp without time zone</c> holding UTC, so every
/// comparison is against <c>now() AT TIME ZONE 'utc'</c>. Status and channel numbers are the enums' fixed values.
/// </summary>
public sealed class PostgresNotificationQueue : INotificationQueue
{
    public const string StaleReason = "Process stopped while sending; not resent automatically.";

    // Status: Queued = 0, Sending = 1, Unknown = 9.
    private const string ClaimSql = """
        UPDATE "NotificationMessages" m
        SET "Status" = 1, "LockedUntil" = (now() AT TIME ZONE 'utc') + @lock, "AttemptCount" = m."AttemptCount" + 1
        WHERE m."Id" IN (
            SELECT "Id" FROM "NotificationMessages"
            WHERE "Status" = 0 AND "NextAttemptAt" <= (now() AT TIME ZONE 'utc')
            ORDER BY "Priority" DESC, "NextAttemptAt"
            LIMIT @batch
            FOR UPDATE SKIP LOCKED)
        RETURNING m."Id";
        """;

    // One statement, so a row's lock cannot expire between a "requeue" pass and an "Unknown" pass. A sensitive row
    // came from SendNowAsync and holds no body, so it is never resent, whatever the channel.
    private const string RecoverSql = """
        UPDATE "NotificationMessages"
        SET "Status" = CASE WHEN "Channel" = ANY(@resendable) AND NOT "Sensitive" THEN 0 ELSE 9 END,
            "NextAttemptAt" = CASE WHEN "Channel" = ANY(@resendable) AND NOT "Sensitive" THEN (now() AT TIME ZONE 'utc') ELSE "NextAttemptAt" END,
            "ErrorMessage" = CASE WHEN "Channel" = ANY(@resendable) AND NOT "Sensitive" THEN "ErrorMessage" ELSE @reason END,
            "LockedUntil" = NULL
        WHERE "Status" = 1 AND "LockedUntil" < (now() AT TIME ZONE 'utc');
        """;

    private readonly AppDbContext _db;

    public PostgresNotificationQueue(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lockFor, CancellationToken ct)
    {
        if (batchSize <= 0) return Array.Empty<Guid>();

        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = _db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = ClaimSql;
            cmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.Parameters.Add(new NpgsqlParameter("lock", lockFor));
            cmd.Parameters.Add(new NpgsqlParameter("batch", batchSize));

            var ids = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
            return ids;
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    public async Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resendableKinds);
        var kinds = resendableKinds.Select(k => (int)k).ToArray();

        return await _db.Database.ExecuteSqlRawAsync(RecoverSql,
            new object[] { new NpgsqlParameter("resendable", kinds), new NpgsqlParameter("reason", StaleReason) }, ct);
    }
}
