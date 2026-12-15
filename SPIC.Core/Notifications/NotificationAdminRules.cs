using SPIC.Core.Entities;

namespace SPIC.Core.Notifications;

/// <summary>What an administrator may do to one message of the notification outbox.</summary>
public enum NotificationAdminMessageAction { Resend, ResendUnknown, MarkSent, Cancel }

/// <summary>Which actions each status allows. Pure: the service and the web page both read it.</summary>
public static class NotificationAdminRules
{
    public const string CancelledCode = "CANCELLED";
    public const string CancelledMessage = "Cancelled by an administrator.";
    public const string MarkedSentCode = "MARKED_SENT";
    public const string MarkedSentMessage = "Marked as sent by an administrator.";
    /// <summary>Why Resend is refused for a row whose attachment bytes were emptied at a final status.</summary>
    public const string AttachmentGoneMessage = "The attachment is no longer stored. Send it again from the module.";

    private static readonly IReadOnlyList<NotificationAdminMessageAction> None = Array.Empty<NotificationAdminMessageAction>();
    private static readonly IReadOnlyList<NotificationAdminMessageAction> ResendOnly = new[] { NotificationAdminMessageAction.Resend };
    private static readonly IReadOnlyList<NotificationAdminMessageAction> UnknownActions =
        new[] { NotificationAdminMessageAction.MarkSent, NotificationAdminMessageAction.ResendUnknown };
    private static readonly IReadOnlyList<NotificationAdminMessageAction> CancelOnly = new[] { NotificationAdminMessageAction.Cancel };

    /// <summary>Sensitive (OTP) rows: none. Failed / NotSent / Expired / Skipped: Resend. Unknown: MarkSent, ResendUnknown. Queued: Cancel. The rest: none.</summary>
    public static IReadOnlyList<NotificationAdminMessageAction> ActionsFor(NotificationStatus status, bool sensitive)
    {
        if (sensitive) return None;
        return status switch
        {
            NotificationStatus.Failed or NotificationStatus.NotSent or NotificationStatus.Expired or NotificationStatus.Skipped => ResendOnly,
            NotificationStatus.Unknown => UnknownActions,
            NotificationStatus.Queued => CancelOnly,
            _ => None,
        };
    }

    public static bool IsAllowed(NotificationAdminMessageAction action, NotificationStatus status, bool sensitive) =>
        ActionsFor(status, sensitive).Contains(action);
}

/// <summary>Values of <c>NotificationAdminAction.Action</c>.</summary>
public static class NotificationAdminActionNames
{
    public const string Resend = "Resend";
    public const string ResendUnknown = "ResendUnknown";
    public const string MarkSent = "MarkSent";
    public const string Cancel = "Cancel";
    public const string ClientCreate = "ClientCreate";
    public const string ClientUpdate = "ClientUpdate";
    public const string ClientEnable = "ClientEnable";
    public const string ClientDisable = "ClientDisable";
    public const string ClientRotateKey = "ClientRotateKey";
    public const string ClientDelete = "ClientDelete";
    public const string DeviceDeactivate = "DeviceDeactivate";
}
