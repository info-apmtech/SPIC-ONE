using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The outbox loop: recover stale locks, claim a batch (at most <c>PerChannelConcurrency</c> rows per channel), send
/// every claimed row at once, then sleep until the poll interval or an in-process enqueue. Deliberately thin: the rules live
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

    /// <summary>
    /// One pass. The queue claims at most <c>PerChannelConcurrency</c> rows per channel, so every claimed row starts
    /// sending at once: none waits while its lock runs. Returns true when the batch was full (any channel hit its limit,
    /// or the total hit <c>BatchSize</c>), so the loop goes again without waiting.
    /// </summary>
    private async Task<bool> RunOnceAsync(NotificationOptions o, CancellationToken ct)
    {
        var batchSize = Math.Max(1, o.BatchSize);
        var perChannel = Math.Max(1, o.PerChannelConcurrency);
        IReadOnlyList<NotificationClaim> claims;
        using (var scope = _scopes.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<INotificationQueue>();
            var resendable = _channels.Where(c => c.ResendAfterCrash).Select(c => c.Kind).ToHashSet();
            var recovered = await queue.RecoverStaleAsync(resendable, ct);
            if (recovered > 0) _log.LogWarning("Notification dispatcher: {Count} row(s) were left Sending past their lock and have been recovered.", recovered);

            claims = await queue.ClaimBatchAsync(batchSize, perChannel, TimeSpan.FromSeconds(Math.Max(1, o.LockSeconds)), ct);
        }
        if (claims.Count == 0) return false;

        await Task.WhenAll(claims.Select(c => ProcessOneAsync(c, ct)));
        return claims.Count >= batchSize || claims.GroupBy(c => c.Channel).Any(g => g.Count() >= perChannel);
    }

    private async Task ProcessOneAsync(NotificationClaim claim, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<NotificationProcessor>().ProcessAsync(claim, ct);
        }
        catch (Exception ex)
        {
            // Only reachable if the processor could not even be created: give the claim back (best effort).
            _log.LogError(ex, "Notification {Id}: dispatcher could not process the row; releasing the claim.", claim.Id);
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<INotificationQueue>().ReleaseAsync(claim, CancellationToken.None);
            }
            catch (Exception releaseEx)
            {
                _log.LogWarning(releaseEx, "Notification {Id}: release failed; the stale-lock sweep will recover the row.", claim.Id);
            }
        }
    }
}
