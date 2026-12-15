namespace SPIC.Notifications.Dispatch;

/// <summary>
/// Wakes the dispatcher when something is enqueued in this process, so it does not wait for the next poll.
/// Several signals before a wait collapse into one wake-up.
/// </summary>
public sealed class NotificationSignal
{
    private readonly SemaphoreSlim _gate = new(0, 1);

    public void Notify()
    {
        try { if (_gate.CurrentCount == 0) _gate.Release(); }
        catch (SemaphoreFullException) { /* another caller signalled first: already awake */ }
    }

    /// <summary>Returns when signalled or after <paramref name="max"/>; throws only when <paramref name="ct"/> is cancelled.</summary>
    public Task WaitAsync(TimeSpan max, CancellationToken ct) => _gate.WaitAsync(max < TimeSpan.Zero ? TimeSpan.Zero : max, ct);
}
