using SPIC.Core.Entities;

namespace SPIC.Notifications.Dispatch;

public interface INotificationQueue
{
    /// <summary>
    /// Atomically claims up to <paramref name="batchSize"/> due Queued rows (High priority first): sets them Sending,
    /// locks them for <paramref name="lockFor"/> and counts the attempt. Two claimers never get the same row.
    /// </summary>
    Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lockFor, CancellationToken ct);

    /// <summary>
    /// Rows left Sending past their lock: back to Queued when the channel is in <paramref name="resendableKinds"/>
    /// (and the row is not sensitive), otherwise Unknown. Returns the number of rows changed.
    /// </summary>
    Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct);
}
