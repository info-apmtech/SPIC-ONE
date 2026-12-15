using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Retention;

/// <summary>
/// Daily clean-up of the notification log (spec 5.4): a message in a final state is deleted once it is older than
/// <c>Notifications:RetentionDays</c> (default 180), and a <c>Sensitive</c> message (OTP log rows) once it is older than
/// <c>Notifications:SensitiveRetentionDays</c> (default 7). Age is <c>CreatedAt</c>. A row still in flight (Queued or Sending)
/// is never deleted, whatever its age, with one exception: a sensitive row left Sending (its process died mid-send) whose
/// lock expired more than <c>SensitiveRetentionDays</c> ago. Attachments go with their message (cascade). 0 or less
/// switches that rule off. Nothing is deleted while <c>Notifications:DispatcherEnabled</c> is false (any Development host),
/// so a local API pointed at another environment's database never deletes there.
/// Same shape as <c>TrackingRetentionCleanupService</c>: first pass one minute after start, then every 24 hours; a failed
/// pass is logged and never stops the host.
/// </summary>
public sealed class NotificationRetentionService : BackgroundService
{
    private const int BatchSize = 1000;
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>Every status after which nothing more happens to a row automatically. Not Queued or Sending.</summary>
    private static readonly NotificationStatus[] FinalStatuses =
    {
        NotificationStatus.Sent, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Failed,
        NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired, NotificationStatus.Unknown,
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly ILogger<NotificationRetentionService> _log;

    public NotificationRetentionService(IServiceScopeFactory scopes, IOptionsMonitor<NotificationOptions> options, ILogger<NotificationRetentionService> log)
    {
        _scopes = scopes;
        _options = options;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var o = _options.CurrentValue;
                var deleted = await PurgeAsync(db, o, DateTime.UtcNow, stoppingToken);
                if (deleted > 0)
                    _log.LogInformation("Notification retention: removed {Count} message(s) (RetentionDays {Days}, SensitiveRetentionDays {SensitiveDays}).",
                        deleted, o.RetentionDays, o.SensitiveRetentionDays);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _log.LogError(ex, "Notification retention clean-up failed; trying again at the next run.");
            }
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// Deletes final-state messages created before <paramref name="utcNow"/> minus <c>RetentionDays</c>, and final-state
    /// sensitive messages created before <paramref name="utcNow"/> minus <c>SensitiveRetentionDays</c>, plus sensitive messages
    /// still Sending whose lock expired before that cutoff. Does nothing when <c>DispatcherEnabled</c> is false. Returns the number deleted.
    /// </summary>
    public static async Task<int> PurgeAsync(AppDbContext db, NotificationOptions o, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(o);
        if (!o.DispatcherEnabled) return 0;
        var deleted = 0;

        if (o.SensitiveRetentionDays > 0)
        {
            var cutoff = utcNow.AddDays(-o.SensitiveRetentionDays);
            deleted += await DeleteAsync(db, db.NotificationMessages.Where(m => m.Sensitive && m.CreatedAt < cutoff && FinalStatuses.Contains(m.Status)), ct);
            // A sensitive row stuck in Sending: never resent, and its lock expired long ago.
            deleted += await DeleteAsync(db, db.NotificationMessages.Where(m => m.Sensitive && m.Status == NotificationStatus.Sending
                && m.LockedUntil != null && m.LockedUntil < cutoff), ct);
        }

        if (o.RetentionDays > 0)
        {
            var cutoff = utcNow.AddDays(-o.RetentionDays);
            deleted += await DeleteAsync(db, db.NotificationMessages.Where(m => m.CreatedAt < cutoff && FinalStatuses.Contains(m.Status)), ct);
        }

        return deleted;
    }

    /// <summary>
    /// In batches, so a large first purge never holds one long lock. Relational: one DELETE per batch (attachments by the
    /// database's cascade). The in-memory test provider has no bulk delete: tracked removal, attachments included.
    /// </summary>
    private static async Task<int> DeleteAsync(AppDbContext db, IQueryable<NotificationMessage> rows, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var ids = await rows.OrderBy(m => m.CreatedAt).Select(m => m.Id).Take(BatchSize).ToListAsync(ct);
            if (ids.Count == 0) return total;

            if (db.Database.IsRelational())
            {
                // The filter is applied again: a row requeued since the read (a repeat enqueue) is no longer final and stays.
                total += await rows.Where(m => ids.Contains(m.Id)).ExecuteDeleteAsync(ct);
            }
            else
            {
                var batch = await rows.Include(m => m.Attachments).Where(m => ids.Contains(m.Id)).ToListAsync(ct);
                db.NotificationMessages.RemoveRange(batch);
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                total += batch.Count;
            }

            if (ids.Count < BatchSize) return total;
        }
    }
}
