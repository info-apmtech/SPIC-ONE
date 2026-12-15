using SPIC.Core.Entities;

namespace SpicAPI.Notifications;

/// <summary>Maps the stored <see cref="NotificationChannelFlags"/> of an API client to the channel kinds the admin screen shows, and back.</summary>
public static class NotificationChannelMap
{
    public static NotificationChannelFlags ToFlag(NotificationChannelKind kind) => kind switch
    {
        NotificationChannelKind.Email => NotificationChannelFlags.Email,
        NotificationChannelKind.Sms => NotificationChannelFlags.Sms,
        NotificationChannelKind.WhatsApp => NotificationChannelFlags.WhatsApp,
        NotificationChannelKind.Fcm => NotificationChannelFlags.Fcm,
        NotificationChannelKind.Apns => NotificationChannelFlags.Apns,
        NotificationChannelKind.WebPush => NotificationChannelFlags.WebPush,
        NotificationChannelKind.Windows => NotificationChannelFlags.Windows,
        _ => NotificationChannelFlags.None,
    };

    public static NotificationChannelFlags ToFlags(IEnumerable<NotificationChannelKind> kinds)
    {
        var flags = NotificationChannelFlags.None;
        foreach (var k in kinds) flags |= ToFlag(k);
        return flags;
    }

    /// <summary>The kinds whose flag is set, in kind order.</summary>
    public static NotificationChannelKind[] ToKinds(NotificationChannelFlags flags) =>
        Enum.GetValues<NotificationChannelKind>().Where(k => ToFlag(k) != NotificationChannelFlags.None && (flags & ToFlag(k)) != 0).ToArray();
}
