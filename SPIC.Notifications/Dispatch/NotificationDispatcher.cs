using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The outbox loop: recover stale locks, claim a batch, process it with at most <c>PerChannelConcurrency</c> sends in
/// flight per channel, then sleep until the poll interval or an in-process enqueue. Deliberately thin: the rules live
/// in <see cref="RetryPolicy"/>, <see cref="INotificationQueue"/> and <see cref="NotificationProcessor"/>.
/// Every exception is logged and swallowed; the loop ends only on shutdown.
/// </summary>
public sealed class NotificationDispatcher : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly NotificationSignal _signal;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly IEnumerable<INotificationChannel> _channels;
    private readonly ILogger<NotificationDispatcher> _log;

    public NotificationDispatcher(IServiceScopeFactory scopes, NotificationSignal signal, IOptionsMonitor<NotificationOptions> options,
        IEnumerable<INotificationChannel> channels, ILogger<NotificationDispatcher> log)
    {
        _scopes = scopes;
        _signal = signal;
        _options = options;
        _channels = channels;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var o = _options.CurrentValue;
            var batchWasFull = false;
            try
            {
                if (o.DispatcherEnabled) batchWasFull = await RunOnceAsync(o, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Notification dispatcher pass failed; retrying after the poll interval.");
            }

            if (batchWasFull) continue;
            try
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, o.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Notification dispatcher wait failed.");
            }
        }
    }

    /// <summary>One pass. Returns true when the batch was full, so the loop goes again without waiting.</summary>
    private async Task<bool> RunOnceAsync(NotificationOptions o, CancellationToken ct)
    {
        var batchSize = Math.Max(1, o.BatchSize);
        List<(Guid Id, NotificationChannelKind Channel)> claimed;
        int claimedCount;
        using (var scope = _scopes.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<INotificationQueue>();
            var resendable = _channels.Where(c => c.ResendAfterCrash).Select(c => c.Kind).ToHashSet();
            var recovered = await queue.RecoverStaleAsync(resendable, ct);
            if (recovered > 0) _log.LogWarning("Notification dispatcher: {Count} row(s) were left Sending past their lock and have been recovered.", recovered);

            var ids = await queue.ClaimBatchAsync(batchSize, TimeSpan.FromSeconds(Math.Max(1, o.LockSeconds)), ct);
            claimedCount = ids.Count;
            if (claimedCount == 0) return false;

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            claimed = (await db.NotificationMessages.AsNoTracking().Where(m => ids.Contains(m.Id))
                .Select(m => new { m.Id, m.Channel }).ToListAsync(ct))
                .Select(m => (m.Id, m.Channel)).ToList();
        }

        var perChannel = Math.Max(1, o.PerChannelConcurrency);
        var gates = claimed.Select(c => c.Channel).Distinct().ToDictionary(k => k, _ => new SemaphoreSlim(perChannel, perChannel));
        try
        {
            await Task.WhenAll(claimed.Select(c => ProcessOneAsync(c.Id, gates[c.Channel], ct)));
        }
        finally
        {
            foreach (var g in gates.Values) g.Dispose();
        }
        return claimedCount >= batchSize;
    }

    private async Task ProcessOneAsync(Guid id, SemaphoreSlim gate, CancellationToken ct)
    {
        try
        {
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return; // shutdown before this row's turn: it stays Sending and the stale-lock sweep recovers it
        }

        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<NotificationProcessor>().ProcessAsync(id, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification {Id}: dispatcher could not process the row.", id);
        }
        finally
        {
            gate.Release();
        }
    }
}
