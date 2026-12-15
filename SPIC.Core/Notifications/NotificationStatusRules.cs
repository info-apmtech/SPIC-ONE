using SPIC.Core.Entities;

namespace SPIC.Core.Notifications;

/// <summary>Which statuses end a message's delivery. One list for the queue, the admin service and the test fakes.</summary>
public static class NotificationStatusRules
{
    /// <summary>
    /// Statuses after which the row is not sent again by itself: attachment bytes are emptied (the attachment row, with its
    /// file name and type, stays). Queued and Sending are the only statuses that can still lead to a send.
    /// </summary>
    public static readonly IReadOnlyList<NotificationStatus> Final = new[]
    {
        NotificationStatus.Sent, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Failed,
        NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired, NotificationStatus.Unknown,
    };

    public static bool IsFinal(NotificationStatus status) => Final.Contains(status);
}
