namespace SPIC.Notifications.Channels.Push;

/// <summary>Settings shared by every push channel (<c>Notifications:Push</c>).</summary>
public sealed class PushOptions
{
    public const string SectionName = "Notifications:Push";

    /// <summary>How long a provider may hold an undelivered push when the message has no expiry of its own.</summary>
    public int DefaultTimeToLiveHours { get; set; } = 72;
}
