using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;

namespace SpicAPI.Services.Compliance;

/// <summary>What one expiry pass did.</summary>
public sealed record ComplianceExpiryResult(int ExpiringNotified, int ExpiredNotified);

/// <summary>
/// One pass of the daily expiry job. For every current Approved certificate it notifies creator + watchers once when
/// the certificate enters its reminder window and once when it expires. Each notice is claimed with a conditional
/// UPDATE of ExpiringNotifiedAt / ExpiredNotifiedAt (only while still null), so a second pass, or a second app
/// instance, never repeats it. A certificate found already expired never gets a late "expiring soon" notice.
/// Public so a harness or console can call it; the hosted service below is the only scheduled caller.
/// </summary>
public sealed class ComplianceExpiryScanner
{
    private readonly AppDbContext _db;
    private readonly IComplianceNotifier _notifier;
    private readonly ILogger<ComplianceExpiryScanner> _log;

    public ComplianceExpiryScanner(AppDbContext db, IComplianceNotifier notifier, ILogger<ComplianceExpiryScanner> log)
    {
        _db = db;
        _notifier = notifier;
        _log = log;
    }

    public async Task<ComplianceExpiryResult> RunOnceAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var today = ComplianceWorkflow.IndiaToday(utcNow);
        var todayStart = today.ToDateTime(TimeOnly.MinValue);
        var tomorrow = todayStart.AddDays(1);
        var stamp = DateTime.Now;

        var current = _db.ComplianceCertificates.Where(c => c.Status == ComplianceStatus.Approved && c.IsCurrent && c.DateOfExpiry != null);
        var expiredIds = await current.Where(c => c.DateOfExpiry < todayStart && c.ExpiredNotifiedAt == null)
            .Select(c => new { c.Id, c.ExpiringNotifiedAt }).ToListAsync(ct);
        var soonIds = await current.Where(c => c.DateOfExpiry >= todayStart && c.DateOfExpiry < tomorrow.AddDays(c.ReminderDays ?? 0)
                                               && c.ExpiringNotifiedAt == null)
            .Select(c => c.Id).ToListAsync(ct);

        // A claim is released in the finally block whenever its notice was not sent: a notifier error, and also a
        // cancelled pass (host shutting down) between the claim and the notice, so the next pass retries it.
        var expired = 0;
        foreach (var item in expiredIds)
        {
            var id = item.Id;
            var claimed = 0;
            var sent = false;
            try
            {
                claimed = await _db.ComplianceCertificates.Where(c => c.Id == id && c.ExpiredNotifiedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.ExpiredNotifiedAt, stamp)
                        .SetProperty(c => c.ExpiringNotifiedAt, c => c.ExpiringNotifiedAt ?? stamp), ct);
                if (claimed == 0) continue;
                await NotifyAsync(id, ComplianceNotificationType.Expired, ct);
                sent = true;
                expired++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Compliance expiry notice failed for certificate {Id}; releasing the claim so the next pass retries.", id);
            }
            finally
            {
                if (claimed > 0 && !sent)
                    await ReleaseAsync(() => _db.ComplianceCertificates.Where(c => c.Id == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiredNotifiedAt, (DateTime?)null)
                                                  .SetProperty(c => c.ExpiringNotifiedAt, item.ExpiringNotifiedAt), CancellationToken.None));
            }
        }

        var expiring = 0;
        foreach (var id in soonIds)
        {
            var claimed = 0;
            var sent = false;
            try
            {
                claimed = await _db.ComplianceCertificates.Where(c => c.Id == id && c.ExpiringNotifiedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiringNotifiedAt, stamp), ct);
                if (claimed == 0) continue;
                await NotifyAsync(id, ComplianceNotificationType.ExpiringSoon, ct);
                sent = true;
                expiring++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Compliance reminder notice failed for certificate {Id}; releasing the claim so the next pass retries.", id);
            }
            finally
            {
                if (claimed > 0 && !sent)
                    await ReleaseAsync(() => _db.ComplianceCertificates.Where(c => c.Id == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiringNotifiedAt, (DateTime?)null), CancellationToken.None));
            }
        }

        _log.LogInformation("Compliance expiry scan for {Today}: {Expiring} expiring-soon and {Expired} expired notice(s) sent.", today, expiring, expired);
        return new ComplianceExpiryResult(expiring, expired);
    }

    private async Task ReleaseAsync(Func<Task<int>> release)
    {
        try { await release(); }
        catch (Exception ex) { _log.LogError(ex, "Could not release a Compliance expiry claim."); }
    }

    private async Task NotifyAsync(int id, ComplianceNotificationType type, CancellationToken ct)
    {
        var cert = await _db.ComplianceCertificates.AsNoTracking().FirstAsync(c => c.Id == id, ct);
        await _notifier.OnEventAsync(cert, type, null, "System");
    }
}

/// <summary>Runs the expiry scan shortly after start-up and then every 24 hours (only when Compliance:ExpiryJobEnabled is true; default off).</summary>
public sealed class ComplianceExpiryService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<ComplianceExpiryService> _log;

    public ComplianceExpiryService(IServiceScopeFactory scopeFactory, IConfiguration config, ILogger<ComplianceExpiryService> log)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Safety switch: the job does nothing unless Compliance:ExpiryJobEnabled is explicitly true.
        if (!ComplianceSwitches.IsOn(_config, "Compliance:ExpiryJobEnabled", _log))
        {
            _log.LogInformation("Compliance expiry job is off (set Compliance:ExpiryJobEnabled=true to run it).");
            return;
        }

        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (TaskCanceledException) { return; }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var scanner = scope.ServiceProvider.GetRequiredService<ComplianceExpiryScanner>();
                await scanner.RunOnceAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // One bad pass must not stop the host; the next tick tries again.
                _log.LogError(ex, "Compliance expiry job failed.");
            }
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
