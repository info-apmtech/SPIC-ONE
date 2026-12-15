using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SpicAPI.Notifications.Modules;

/// <summary>
/// The cross-check between a module's old WhatsApp sender and the notification outbox, so that switching a module on and
/// off again never sends the same message twice (Guest House, Welfare).
///
/// The old path asks <see cref="OutboxHasAsync"/> before it claims its own row: when the outbox already owns the message the
/// old path does not send it. This is the only new code on the old path, so it is fail-open: if the outbox cannot be read
/// (table missing, database briefly failing) the answer is false and the old path sends exactly as it does today.
/// </summary>
public static class WhatsAppMoveGuard
{
    // The outbox owns the message: it is waiting, being sent, was sent, or the provider's answer was unclear (never resent).
    // Failed, NotSent, Skipped and Expired do not own it: a repeat event may send it again, as the old path does after a failure.
    private static readonly NotificationStatus[] Owned =
    {
        NotificationStatus.Queued, NotificationStatus.Sending, NotificationStatus.Sent,
        NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Unknown,
    };

    /// <summary>
    /// True when a WhatsApp outbox row for this module and key (and recipient, when given) is in a status that owns the
    /// message: Queued, Sending, Sent, Delivered, Read or Unknown. Fail-open: any exception is logged once (type name only)
    /// and the answer is false.
    /// </summary>
    public static async Task<bool> OutboxHasAsync(AppDbContext db, string sourceModule, string sourceKey, string? recipient, ILogger log, CancellationToken ct)
    {
        try
        {
            var query = db.NotificationMessages.AsNoTracking()
                .Where(m => m.SourceModule == sourceModule && m.SourceKey == sourceKey
                            && m.Channel == NotificationChannelKind.WhatsApp && Owned.Contains(m.Status));
            if (recipient != null) query = query.Where(m => m.Recipient == recipient);
            return await query.AnyAsync(ct);
        }
        catch (Exception ex)
        {
            log.LogWarning("The notification outbox could not be checked for {Module} {Key} ({ExceptionType}); the old WhatsApp path carries on.",
                sourceModule, sourceKey, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>"booking:{id}:{type}"</summary>
    public static string GuestHouseKey(int bookingId, string notificationType) =>
        string.Create(CultureInfo.InvariantCulture, $"booking:{bookingId}:{notificationType}");

    /// <summary>"app:{id}:{type}:c{cycle}"</summary>
    public static string WelfareKey(int applicationId, string notificationType, int cycleNo) =>
        string.Create(CultureInfo.InvariantCulture, $"app:{applicationId}:{notificationType}:c{cycleNo}");
}
