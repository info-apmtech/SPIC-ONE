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
            .Select(c => c.Id).ToListAsync(ct);
        var soonIds = await current.Where(c => c.DateOfExpiry >= todayStart && c.DateOfExpiry < tomorrow.AddDays(c.ReminderDays ?? 0)
                                               && c.ExpiringNotifiedAt == null)
            .Select(c => c.Id).ToListAsync(ct);

        var expired = 0;
        foreach (var id in expiredIds)
        {
            try
            {
                var claimed = await _db.ComplianceCertificates.Where(c => c.Id == id && c.ExpiredNotifiedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.ExpiredNotifiedAt, stamp)
                        .SetProperty(c => c.ExpiringNotifiedAt, c => c.ExpiringNotifiedAt ?? stamp), ct);
                if (claimed == 0) continue;
                await NotifyAsync(id, ComplianceNotificationType.Expired, ct);
                expired++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Compliance expiry notice failed for certificate {Id}.", id);
            }
        }

        var expiring = 0;
        foreach (var id in soonIds)
        {
            try
            {
                var claimed = await _db.ComplianceCertificates.Where(c => c.Id == id && c.ExpiringNotifiedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiringNotifiedAt, stamp), ct);
                if (claimed == 0) continue;
                await NotifyAsync(id, ComplianceNotificationType.ExpiringSoon, ct);
                expiring++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Compliance reminder notice failed for certificate {Id}.", id);
            }
        }

        _log.LogInformation("Compliance expiry scan for {Today}: {Expiring} expiring-soon and {Expired} expired notice(s) sent.", today, expiring, expired);
        return new ComplianceExpiryResult(expiring, expired);
    }

    private async Task NotifyAsync(int id, ComplianceNotificationType type, CancellationToken ct)
    {
        var cert = await _db.ComplianceCertificates.AsNoTracking().FirstAsync(c => c.Id == id, ct);
        await _notifier.OnEventAsync(cert, type, null, "System");
    }
}

/// <summary>Runs the expiry scan shortly after start-up and then every 24 hours (Compliance:ExpiryJobEnabled, default true).</summary>
public sealed class ComplianceExpiryService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);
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
        if (!(_config.GetValue<bool?>("Compliance:ExpiryJobEnabled") ?? true))
        {
            _log.LogInformation("Compliance expiry job is switched off (Compliance:ExpiryJobEnabled = false).");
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
