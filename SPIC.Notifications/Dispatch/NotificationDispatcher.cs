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
/// Every exception (the options read included) is logged and swallowed; the loop ends only on shutdown. After failed
/// passes it backs off (<see cref="BackoffDelay"/>, up to 5 minutes) until a pass succeeds.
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

    /// <summary>Longest wait between passes while passes keep failing.</summary>
    public const int MaxBackoffSeconds = 300;

    /// <summary>Test hook only: the wait between failed passes (default <see cref="Task.Delay(TimeSpan, CancellationToken)"/>).</summary>
    internal Func<TimeSpan, CancellationToken, Task> BackoffWait { get; set; } = Task.Delay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var streak = new FailureStreak();
        var pollSeconds = new NotificationOptions().PollSeconds; // until the options have been read once
        while (!stoppingToken.IsCancellationRequested)
        {
            var batchWasFull = false;
            try
            {
                // Read inside the try: a malformed Notifications__* value must fail this pass, never the host.
                var o = _options.CurrentValue;
                pollSeconds = o.PollSeconds;
                if (o.DispatcherEnabled) batchWasFull = await RunOnceAsync(o, stoppingToken);
                streak.Succeed();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // One line per failed pass: the first of a streak in full, the rest by exception type only.
                var first = streak.Fail();
                var wait = streak.Delay(pollSeconds);
                if (first)
                    _log.LogError(ex, "Notification dispatcher pass failed; next pass in {Seconds} s.", (int)wait.TotalSeconds);
                else
                    _log.LogWarning("Notification dispatcher pass failed again ({Failures} in a row, {Exception}); next pass in {Seconds} s.",
                        streak.Count, ex.GetType().Name, (int)wait.TotalSeconds);
            }

            if (batchWasFull) continue;
            try
            {
                if (streak.Count > 0)
                    await BackoffWait(streak.Delay(pollSeconds), stoppingToken); // backing off: an enqueue signal does not cut it short
                else
                    await _signal.WaitAsync(streak.Delay(pollSeconds), stoppingToken);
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
    /// The wait before the next pass: the poll interval (at least 1 s) after a good pass; after
    /// <paramref name="consecutiveFailures"/> failed passes, poll x 2^failures, at most <see cref="MaxBackoffSeconds"/>.
    /// </summary>
    internal static TimeSpan BackoffDelay(int pollSeconds, int consecutiveFailures)
    {
        var poll = Math.Max(1, pollSeconds);
        if (consecutiveFailures <= 0) return TimeSpan.FromSeconds(poll);
        var seconds = poll * Math.Pow(2, Math.Min(consecutiveFailures, 30));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoffSeconds));
    }

    /// <summary>Consecutive failed passes; a good pass resets it.</summary>
    internal sealed class FailureStreak
    {
        public int Count { get; private set; }

        /// <summary>Counts a failed pass; true when it is the first of its streak.</summary>
        public bool Fail() => ++Count == 1;

        public void Succeed() => Count = 0;

        public TimeSpan Delay(int pollSeconds) => BackoffDelay(pollSeconds, Count);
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

            claims = await queue.ClaimBatchAsync(batchSize, perChannel, TimeSpan.FromSeconds(o.EffectiveLockSeconds), ct);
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
