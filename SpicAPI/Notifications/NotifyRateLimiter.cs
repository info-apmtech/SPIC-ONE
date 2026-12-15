namespace SpicAPI.Notifications;

/// <summary>
/// Fixed one-minute window per API client, in memory. It is per replica: with two API replicas the effective ceiling is up to
/// double the client's RateLimitPerMinute. Accepted; the limit protects the queue, it is not a billing meter.
/// Register as a singleton.
/// </summary>
public sealed class NotifyRateLimiter
{
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<int, (long Window, int Count)> _windows = new();

    public NotifyRateLimiter() : this(TimeProvider.System) { }

    public NotifyRateLimiter(TimeProvider time) => _time = time;

    /// <summary>Counts one call; false when the client has already used its limit in the current minute.</summary>
    public bool TryAcquire(int clientId, int limitPerMinute)
    {
        var window = _time.GetUtcNow().ToUnixTimeSeconds() / 60;
        lock (_gate)
        {
            if (!_windows.TryGetValue(clientId, out var w) || w.Window != window) w = (window, 0);
            if (w.Count >= limitPerMinute)
            {
                _windows[clientId] = w;
                return false;
            }
            _windows[clientId] = (window, w.Count + 1);
            return true;
        }
    }
}
