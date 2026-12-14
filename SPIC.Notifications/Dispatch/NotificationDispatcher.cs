using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The outbox loop, with one lane per channel kind so a slow or failing channel never holds up the others.
/// <list type="bullet">
/// <item>The coordinator (this service's loop) recovers stale locks, asks which kinds have due rows, and makes sure each of
/// those kinds has a running lane; then it sleeps until the poll interval or an in-process enqueue. It never awaits a lane.
/// Every exception (the options read included) is logged and swallowed; after failed passes it backs off
/// (<see cref="BackoffDelay"/>, up to 5 minutes) until a pass succeeds.</item>
/// <item>A lane claims rows of its kind only, up to <c>PerChannelConcurrency</c> in progress (never more than
/// <c>BatchSize</c> in one claim), starts each send at once, and claims again whenever a send finishes or the coordinator
/// finds its kind due. It ends when nothing of its kind is due and nothing is in progress. A failing claim in one lane is
/// logged once per streak and touches no other lane.</item>
/// <item>Shutdown: the coordinator stops, lanes stop claiming, and the service returns only once every send in progress
/// has ended. <see cref="NotificationProcessor"/> decides how: Email and push sends are cut off, SMS, WhatsApp and
/// sensitive sends are let finish within the send timeout.</item>
/// </list>
/// The rules live in <see cref="RetryPolicy"/>, <see cref="INotificationQueue"/> and <see cref="NotificationProcessor"/>.
/// </summary>
public sealed class NotificationDispatcher : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly NotificationSignal _signal;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly IEnumerable<INotificationChannel> _channels;
    private readonly ILogger<NotificationDispatcher> _log;

    /// <summary>Guards <see cref="_lanes"/> and <see cref="_claimFailures"/>.</summary>
    private readonly object _gate = new();
    private readonly Dictionary<NotificationChannelKind, Lane> _lanes = new();
    /// <summary>Consecutive failed claims per kind, kept across lane restarts so a streak is logged once.</summary>
    private readonly Dictionary<NotificationChannelKind, int> _claimFailures = new();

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
            try
            {
                // Read inside the try: a malformed Notifications__* value must fail this pass, never the host.
                var o = _options.CurrentValue;
                pollSeconds = o.PollSeconds;
                if (o.DispatcherEnabled) await CoordinateAsync(stoppingToken);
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

        // Shutdown: no lane is started any more (only this loop starts them); wait for those still running, which stop
        // claiming at once and end when their sends in progress have ended.
        Task[] running;
        lock (_gate) running = _lanes.Values.Select(l => l.Task).ToArray();
        try
        {
            await Task.WhenAll(running);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification dispatcher: a channel lane failed during shutdown.");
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

    /// <summary>One coordinator pass: recover stale locks, then make sure every kind with due rows has a running lane.</summary>
    private async Task CoordinateAsync(CancellationToken ct)
    {
        IReadOnlyList<NotificationChannelKind> due;
        using (var scope = _scopes.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<INotificationQueue>();
            var resendable = _channels.Where(c => c.ResendAfterCrash).Select(c => c.Kind).ToHashSet();
            var recovered = await queue.RecoverStaleAsync(resendable, ct);
            if (recovered > 0) _log.LogWarning("Notification dispatcher: {Count} row(s) were left Sending past their lock and have been recovered.", recovered);

            due = await queue.DueKindsAsync(ct);
        }
        foreach (var kind in due) EnsureLane(kind, ct);
    }

    /// <summary>Wakes the kind's lane if it is running (it claims again if it has room), else starts one.</summary>
    private void EnsureLane(NotificationChannelKind kind, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_lanes.TryGetValue(kind, out var running))
            {
                running.Poke();
                return;
            }
            var lane = new Lane(kind);
            _lanes[kind] = lane;
            // Started under the lock, so the lane cannot remove itself before its Task is set. CancellationToken.None:
            // the lane must always run, so that it always removes itself; it watches ct on its own.
            lane.Task = Task.Run(() => RunLaneAsync(lane, ct), CancellationToken.None);
        }
    }

    /// <summary>
    /// A lane's loop. Never throws. Whatever happens, it waits for its sends in progress before it removes itself, so a
    /// later lane of the same kind can never exceed <c>PerChannelConcurrency</c> and shutdown always waits for them.
    /// </summary>
    private async Task RunLaneAsync(Lane lane, CancellationToken ct)
    {
        var inFlight = new List<Task>();
        try
        {
            using var onStop = ct.Register(lane.Poke);
            while (true)
            {
                // Reset before claiming: a poke from here on (new rows, shutdown) is seen by the wait below.
                lane.ResetWake();
                if (ct.IsCancellationRequested) break;

                await ClaimAsync(lane.Kind, inFlight, ct);
                if (ct.IsCancellationRequested) break;

                if (inFlight.Count == 0)
                {
                    // Nothing due (or the claim failed) and nothing in progress: end, unless poked since the reset.
                    if (TryEnd(lane)) return;
                    continue;
                }

                // A send finishing frees a slot; a poke means rows may be due (or shutdown). After a failed claim only a
                // finishing send or a poke tries again, so a broken queue never spins.
                await Task.WhenAny(inFlight.Append(lane.Wake));
                inFlight.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification dispatcher: the {Channel} lane failed; it is started again on the next pass.", lane.Kind);
        }
        finally
        {
            // ProcessOneAsync never throws, and each send is bounded by the send timeout.
            try { await Task.WhenAll(inFlight); }
            catch (Exception ex) { _log.LogError(ex, "Notification dispatcher: a {Channel} send failed unexpectedly.", lane.Kind); }
            lock (_gate)
            {
                if (_lanes.TryGetValue(lane.Kind, out var current) && ReferenceEquals(current, lane)) _lanes.Remove(lane.Kind);
            }
        }
    }

    /// <summary>Ends the lane unless it was poked since its last reset; under the lock, so a poke is never lost.</summary>
    private bool TryEnd(Lane lane)
    {
        lock (_gate)
        {
            if (lane.Wake.IsCompleted) return false;
            if (_lanes.TryGetValue(lane.Kind, out var current) && ReferenceEquals(current, lane)) _lanes.Remove(lane.Kind);
            return true;
        }
    }

    /// <summary>
    /// Claims as many rows of <paramref name="kind"/> as there are free slots and starts their sends. Never throws: a
    /// failed claim is logged (once per streak) and claims nothing.
    /// </summary>
    private async Task ClaimAsync(NotificationChannelKind kind, List<Task> inFlight, CancellationToken ct)
    {
        try
        {
            var o = _options.CurrentValue;
            if (!o.DispatcherEnabled) return;
            var free = Math.Min(Math.Max(1, o.PerChannelConcurrency) - inFlight.Count, Math.Max(1, o.BatchSize));
            if (free <= 0) return;

            IReadOnlyList<NotificationClaim> claims;
            using (var scope = _scopes.CreateScope())
                claims = await scope.ServiceProvider.GetRequiredService<INotificationQueue>().ClaimKindAsync(kind, free, TimeSpan.FromSeconds(o.EffectiveLockSeconds), ct);
            ClaimSucceeded(kind);

            // Every claimed row starts at once (none waits while its lock runs). Task.Run: a plug-in that blocks before
            // its first await holds up neither this lane nor the others. A claim made as shutdown began is released by
            // the processor, which sees ct cancelled before the send starts.
            foreach (var claim in claims)
                inFlight.Add(Task.Run(() => ProcessOneAsync(claim, ct), CancellationToken.None));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown before the claim: nothing claimed
        }
        catch (Exception ex)
        {
            ClaimFailed(kind, ex);
        }
    }

    private void ClaimFailed(NotificationChannelKind kind, Exception ex)
    {
        int failures;
        lock (_gate) _claimFailures[kind] = failures = _claimFailures.GetValueOrDefault(kind) + 1;
        if (failures == 1)
            _log.LogError(ex, "Notification dispatcher: claiming {Channel} rows failed; the other channels go on. Not logged again until a {Channel} claim succeeds.", kind, kind);
    }

    private void ClaimSucceeded(NotificationChannelKind kind)
    {
        int failures;
        lock (_gate)
        {
            if (!_claimFailures.Remove(kind, out failures)) return;
        }
        _log.LogInformation("Notification dispatcher: {Channel} claims work again after {Failures} failed claim(s).", kind, failures);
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

    /// <summary>One channel kind's lane: its task and its wake-up.</summary>
    private sealed class Lane(NotificationChannelKind kind)
    {
        private readonly object _sync = new();
        private TaskCompletionSource _wake = NewWake();

        public NotificationChannelKind Kind { get; } = kind;
        public Task Task { get; set; } = Task.CompletedTask;

        public Task Wake
        {
            get { lock (_sync) return _wake.Task; }
        }

        public void Poke()
        {
            lock (_sync) _wake.TrySetResult();
        }

        public void ResetWake()
        {
            lock (_sync)
                if (_wake.Task.IsCompleted) _wake = NewWake();
        }

        private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
