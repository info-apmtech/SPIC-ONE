namespace SPIC.Notifications.Dispatch;

/// <summary>
/// The owner's rule: the first try is attempt 1, then up to <see cref="NotificationOptions.MaxRetries"/> retries, then NotSent.
/// </summary>
public static class RetryPolicy
{
    /// <summary>
    /// <paramref name="attemptCount"/> = attempts already made (>= 1 after the first try). Returns when to try again, or
    /// null when no retry is left. Failed attempt n waits <c>EffectiveRetryDelaysMinutes[min(n-1, last)]</c>.
    /// </summary>
    public static DateTime? NextAttempt(int attemptCount, NotificationOptions o, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(o);
        var n = Math.Max(1, attemptCount);
        if (n > o.MaxRetries) return null;

        var delays = o.EffectiveRetryDelaysMinutes;
        var minutes = delays[Math.Min(n - 1, delays.Count - 1)];
        return utcNow.AddMinutes(Math.Max(0, minutes));
    }
}
