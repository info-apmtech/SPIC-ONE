namespace SPIC.Notifications;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    public bool DispatcherEnabled { get; set; } = true;
    public int MaxRetries { get; set; } = 5;
    /// <summary>
    /// Waits between retries, from <c>Notifications:RetryDelaysMinutes</c>. Empty by default on purpose: configuration binding
    /// appends to a collection that already has items, so a non-empty default would be extended instead of replaced.
    /// Read <see cref="EffectiveRetryDelaysMinutes"/>.
    /// </summary>
    public List<int> RetryDelaysMinutes { get; set; } = new();

    private static readonly int[] DefaultRetryDelaysMinutes = { 1, 5, 30, 120, 360 };

    /// <summary>The configured delays, or 1, 5, 30, 120, 360 when none are configured.</summary>
    public IReadOnlyList<int> EffectiveRetryDelaysMinutes => RetryDelaysMinutes.Count > 0 ? RetryDelaysMinutes : DefaultRetryDelaysMinutes;
    public int PollSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 20;
    public int LockSeconds { get; set; } = 120;

    /// <summary>
    /// The lock actually used (claims and send-now): <see cref="LockSeconds"/>, at least 30, so the send timeout
    /// (this minus 20 seconds) is at least 10 seconds and always shorter than the lock.
    /// </summary>
    public int EffectiveLockSeconds => Math.Max(30, LockSeconds);
    public int PerChannelConcurrency { get; set; } = 4;
    public int RetentionDays { get; set; } = 180;
    public int SensitiveRetentionDays { get; set; } = 7;
    public int MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Key = NotificationChannelKind name; missing = true for Email/Sms/WhatsApp, false for the rest.</summary>
    public Dictionary<string, bool> ChannelEnabled { get; set; } = new();

    /// <summary>Per-module switch, <c>Notifications:Modules:&lt;Name&gt;</c>: true sends that module through this library. Read through <c>INotificationModuleSwitch</c>.</summary>
    public Dictionary<string, bool> Modules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="kind"/> is switched on: the configured value (key matched ignoring case), else on for Email, SMS and WhatsApp and off for the push channels.</summary>
    public bool IsChannelEnabled(SPIC.Core.Entities.NotificationChannelKind kind)
    {
        foreach (var (key, value) in ChannelEnabled)
            if (string.Equals(key, kind.ToString(), StringComparison.OrdinalIgnoreCase)) return value;
        return kind is SPIC.Core.Entities.NotificationChannelKind.Email or SPIC.Core.Entities.NotificationChannelKind.Sms or SPIC.Core.Entities.NotificationChannelKind.WhatsApp;
    }
}
