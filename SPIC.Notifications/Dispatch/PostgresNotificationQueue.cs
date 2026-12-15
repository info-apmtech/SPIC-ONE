using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using SPIC.Core.Entities;
using SPIC.Core.Notifications;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The outbox queue on <c>NotificationMessages</c>, over the <see cref="AppDbContext"/>'s own connection (and its
/// transaction, if one is open). The timestamp columns are <c>timestamp without time zone</c> holding UTC, so every
/// time is the database's <c>now() AT TIME ZONE 'utc'</c>, never a client clock. Status and channel numbers are the
/// enums' fixed values: Queued 0, Sending 1, Sent 2, Unknown 9.
/// </summary>
public sealed class PostgresNotificationQueue : INotificationQueue
{
    public const string StaleReason = "Process stopped while sending; not resent automatically.";

    // Kinds with due rows, the kind holding the highest priority (then the oldest) row first, so a total cap that cuts
    // the batch short still takes High rows first.
    private const string DueKindsSql = """
        SELECT "Channel" FROM "NotificationMessages"
        WHERE "Status" = 0 AND "NextAttemptAt" <= (now() AT TIME ZONE 'utc')
        GROUP BY "Channel"
        ORDER BY max("Priority") DESC, min("NextAttemptAt");
        """;

    // One claim statement per channel kind. RETURNING carries the fence (AttemptCount after the increment).
    private const string ClaimSql = """
        UPDATE "NotificationMessages" m
        SET "Status" = 1, "LockedUntil" = (now() AT TIME ZONE 'utc') + @lock, "AttemptCount" = m."AttemptCount" + 1
        WHERE m."Id" IN (
            SELECT "Id" FROM "NotificationMessages"
            WHERE "Status" = 0 AND "NextAttemptAt" <= (now() AT TIME ZONE 'utc') AND "Channel" = @channel
            ORDER BY "Priority" DESC, "NextAttemptAt"
            LIMIT @limit
            FOR UPDATE SKIP LOCKED)
        RETURNING m."Id", m."Channel", m."AttemptCount", m."RequeueCount";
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

    // The fence: only the claim that still owns the row (same AttemptCount and RequeueCount, Sending, or Unknown after a sweep) writes.
    private const string RecordSql = """
        UPDATE "NotificationMessages"
        SET "Status" = @status,
            "LockedUntil" = NULL,
            "ErrorCode" = @errorCode,
            "ErrorMessage" = @errorMessage,
            "SentAt" = CASE WHEN @status = 2 THEN (now() AT TIME ZONE 'utc') ELSE "SentAt" END,
            "ProviderMessageId" = CASE WHEN @status = 2 THEN @providerId ELSE "ProviderMessageId" END,
            "NextAttemptAt" = CASE WHEN @retryAfter IS NULL THEN "NextAttemptAt" ELSE (now() AT TIME ZONE 'utc') + @retryAfter END
        WHERE "Id" = @id AND "AttemptCount" = @claimed AND "RequeueCount" = @requeued AND "Status" IN (1, 9);
        """;

    private const string ClearAttachmentsSql = """
        UPDATE "NotificationAttachments" SET "Content" = ''::bytea WHERE "MessageId" = @id;
        """;

    private const string DeactivateDeviceSql = """
        UPDATE "NotificationDevices"
        SET "IsActive" = false, "DeactivatedAt" = (now() AT TIME ZONE 'utc'), "DeactivatedReason" = @reason
        WHERE "Id" = @device AND "IsActive";
        """;

    private const string ReleaseSql = """
        UPDATE "NotificationMessages"
        SET "Status" = 0, "AttemptCount" = "AttemptCount" - 1, "LockedUntil" = NULL
        WHERE "Id" = @id AND "AttemptCount" = @claimed AND "RequeueCount" = @requeued AND "Status" = 1;
        """;

    private readonly AppDbContext _db;

    public PostgresNotificationQueue(AppDbContext db) => _db = db;

    /// <summary>Test hook only: called after each channel kind's claim statement, inside the claim transaction.</summary>
    internal Action<NotificationChannelKind>? AfterKindClaimed { get; set; }

    /// <summary>
    /// All or nothing: the due-kinds query and every per-kind claim run in one transaction (a savepoint inside the
    /// caller's transaction, if one is open), committed at the end with <see cref="CancellationToken.None"/>. Any failure
    /// or cancellation before the commit rolls back and rethrows, so no row is left claimed by a batch that never ran.
    /// The row locks of <c>FOR UPDATE SKIP LOCKED</c> are held until the commit; other claimers skip them meanwhile.
    /// </summary>
    public async Task<IReadOnlyList<NotificationClaim>> ClaimBatchAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct)
    {
        if (batchSize <= 0 || perChannelLimit <= 0) return Array.Empty<NotificationClaim>();

        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            var ambient = _db.Database.CurrentTransaction;
            var own = ambient == null ? await _db.Database.BeginTransactionAsync(ct) : null;
            if (ambient != null) await ambient.CreateSavepointAsync(ClaimSavepoint, ct);
            try
            {
                var claims = await ClaimInTransactionAsync(batchSize, perChannelLimit, lockFor, ct);
                if (own != null) await own.CommitAsync(CancellationToken.None);
                else await ambient!.ReleaseSavepointAsync(ClaimSavepoint, CancellationToken.None);
                return claims;
            }
            catch
            {
                try
                {
                    if (own != null) await own.RollbackAsync(CancellationToken.None);
                    else await ambient!.RollbackToSavepointAsync(ClaimSavepoint, CancellationToken.None);
                }
                catch
                {
                    // The connection is gone: the server rolls the transaction back itself. If a commit failed
                    // ambiguously and did land, the stale-lock sweep recovers the rows.
                }
                throw;
            }
            finally
            {
                if (own != null) await own.DisposeAsync();
            }
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private const string ClaimSavepoint = "notification_claim_batch";

    private async Task<List<NotificationClaim>> ClaimInTransactionAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct)
    {
        var kinds = await ReadDueKindsAsync(ct);

        var claims = new List<NotificationClaim>();
        foreach (var kind in kinds)
        {
            var limit = Math.Min(perChannelLimit, batchSize - claims.Count);
            if (limit <= 0) break;

            claims.AddRange(await ClaimStatementAsync(kind, limit, lockFor, ct));
            AfterKindClaimed?.Invoke(kind);
        }
        return claims;
    }

    public async Task<IReadOnlyList<NotificationChannelKind>> DueKindsAsync(CancellationToken ct)
    {
        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            return await ReadDueKindsAsync(ct);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// One <c>ClaimSql</c> statement: atomic on its own (inside the caller's transaction, if one is open). It runs and its
    /// rows are read with <see cref="CancellationToken.None"/>: cancelling it midway could leave rows the database already
    /// claimed with no claim in hand, Sending until the stale-lock sweep, which makes an unsent SMS or WhatsApp Unknown.
    /// A shutdown is honoured before the statement, and the caller releases claims it cannot start.
    /// </summary>
    public async Task<IReadOnlyList<NotificationClaim>> ClaimKindAsync(NotificationChannelKind kind, int limit, TimeSpan lockFor, CancellationToken ct)
    {
        if (limit <= 0) return Array.Empty<NotificationClaim>();

        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await ClaimStatementAsync(kind, limit, lockFor, CancellationToken.None);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private async Task<List<NotificationChannelKind>> ReadDueKindsAsync(CancellationToken ct)
    {
        var kinds = new List<NotificationChannelKind>();
        await using var cmd = NewCommand(DueKindsSql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) kinds.Add((NotificationChannelKind)reader.GetInt32(0));
        return kinds;
    }

    private async Task<List<NotificationClaim>> ClaimStatementAsync(NotificationChannelKind kind, int limit, TimeSpan lockFor, CancellationToken ct)
    {
        var claims = new List<NotificationClaim>();
        await using var cmd = NewCommand(ClaimSql);
        cmd.Parameters.Add(new NpgsqlParameter("lock", lockFor));
        cmd.Parameters.Add(new NpgsqlParameter("channel", (int)kind));
        cmd.Parameters.Add(new NpgsqlParameter("limit", limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            claims.Add(new NotificationClaim(reader.GetGuid(0), (NotificationChannelKind)reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        return claims;
    }

    public async Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resendableKinds);
        var kinds = resendableKinds.Select(k => (int)k).ToArray();

        return await _db.Database.ExecuteSqlRawAsync(RecoverSql,
            new object[] { new NpgsqlParameter("resendable", kinds), new NpgsqlParameter("reason", StaleReason) }, ct);
    }

    public async Task<bool> RecordAsync(NotificationClaim claim, ClaimOutcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(outcome);

        // The row and its side effects (attachments, device) commit together, inside the caller's transaction if any.
        var own = _db.Database.CurrentTransaction == null ? await _db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            var written = await _db.Database.ExecuteSqlRawAsync(RecordSql, new object[]
            {
                new NpgsqlParameter("id", claim.Id),
                new NpgsqlParameter("claimed", claim.AttemptCount),
                new NpgsqlParameter("requeued", claim.RequeueCount),
                new NpgsqlParameter("status", (int)outcome.Status),
                Text("errorCode", outcome.ErrorCode),
                Text("errorMessage", outcome.ErrorMessage),
                Text("providerId", outcome.ProviderMessageId),
                new NpgsqlParameter("retryAfter", NpgsqlDbType.Interval) { Value = (object?)outcome.RetryAfter ?? DBNull.Value },
            }, ct);

            if (written == 1)
            {
                if (NotificationStatusRules.IsFinal(outcome.Status))
                    await _db.Database.ExecuteSqlRawAsync(ClearAttachmentsSql, new object[] { new NpgsqlParameter("id", claim.Id) }, ct);
                if (outcome.DeactivateDeviceId is { } device)
                    await _db.Database.ExecuteSqlRawAsync(DeactivateDeviceSql, new object[]
                    {
                        new NpgsqlParameter("device", device), Text("reason", outcome.DeactivatedReason),
                    }, ct);
            }

            if (own != null) await own.CommitAsync(ct);
            return written == 1;
        }
        finally
        {
            if (own != null) await own.DisposeAsync();
        }
    }

    public async Task<bool> ReleaseAsync(NotificationClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var released = await _db.Database.ExecuteSqlRawAsync(ReleaseSql, new object[]
        {
            new NpgsqlParameter("id", claim.Id), new NpgsqlParameter("claimed", claim.AttemptCount),
            new NpgsqlParameter("requeued", claim.RequeueCount),
        }, ct);
        return released == 1;
    }

    private DbCommand NewCommand(string sql)
    {
        var cmd = _db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
        return cmd;
    }

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
}
