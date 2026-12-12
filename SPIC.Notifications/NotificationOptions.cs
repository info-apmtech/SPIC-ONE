namespace SPIC.Notifications;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    public bool DispatcherEnabled { get; set; } = true;
    public int MaxRetries { get; set; } = 5;
    public int[] RetryDelaysMinutes { get; set; } = { 1, 5, 30, 120, 360 };
    public int PollSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 20;
    public int LockSeconds { get; set; } = 120;
    public int PerChannelConcurrency { get; set; } = 4;
    public int RetentionDays { get; set; } = 180;
    public int SensitiveRetentionDays { get; set; } = 7;
    public int MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Key = NotificationChannelKind name; missing = true for Email/Sms/WhatsApp, false for the rest.</summary>
    public Dictionary<string, bool> ChannelEnabled { get; set; } = new();
}
