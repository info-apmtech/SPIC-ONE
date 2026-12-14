using SPIC.Core.Entities;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// One claimed row. <paramref name="AttemptCount"/> is the row's count after the claim's increment: the fence. A later
/// claim of the same row (by any replica) has a higher count, so a write made with this claim no longer applies.
/// <paramref name="RequeueCount"/> is the row's requeue generation at claim time: a resend (administrator or repeat
/// enqueue) resets AttemptCount, so the pair is the fence and an old send can never write over a resent row.
/// </summary>
public sealed record NotificationClaim(Guid Id, NotificationChannelKind Channel, int AttemptCount, int RequeueCount = 0);

/// <summary>
/// What a finished send writes onto its row. Times are relative (<paramref name="RetryAfter"/>) so the queue stamps
/// them with the database's own UTC clock. <c>SentAt</c> is set, and attachment content deleted, when Status is Sent.
/// </summary>
public sealed record ClaimOutcome(
    NotificationStatus Status,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? ProviderMessageId = null,
    TimeSpan? RetryAfter = null,
    int? DeactivateDeviceId = null,
    string? DeactivatedReason = null);

public interface INotificationQueue
{
    /// <summary>
    /// Atomically claims due Queued rows, High priority first: at most <paramref name="perChannelLimit"/> per channel
    /// kind and <paramref name="batchSize"/> in total. Each becomes Sending, locked for <paramref name="lockFor"/>, with
    /// one more attempt counted. Two claimers never get the same row.
    /// </summary>
    Task<IReadOnlyList<NotificationClaim>> ClaimBatchAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct);

    /// <summary>
    /// The channel kinds that have due Queued rows, each once: the kind holding the highest priority row first, then the
    /// kind with the oldest due row. Reads only.
    /// </summary>
    Task<IReadOnlyList<NotificationChannelKind>> DueKindsAsync(CancellationToken ct);

    /// <summary>
    /// Atomically claims at most <paramref name="limit"/> due Queued rows of <paramref name="kind"/> only, High priority
    /// first, as <see cref="ClaimBatchAsync"/> does (Sending, locked for <paramref name="lockFor"/>, one more attempt).
    /// Two claimers never get the same row. Once the statement has started it is not cancelled, so a claim that the
    /// database made is always returned (never left Sending for the stale-lock sweep).
    /// </summary>
    Task<IReadOnlyList<NotificationClaim>> ClaimKindAsync(NotificationChannelKind kind, int limit, TimeSpan lockFor, CancellationToken ct);

    /// <summary>
    /// Rows left Sending past their lock: back to Queued when the channel is in <paramref name="resendableKinds"/>
    /// (and the row is not sensitive), otherwise Unknown. Returns the number of rows changed.
    /// </summary>
    Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct);

    /// <summary>
    /// Writes <paramref name="outcome"/> only if the row is still this claim's (same AttemptCount, Status Sending or
    /// Unknown). False: the claim was lost and nothing was written.
    /// </summary>
    Task<bool> RecordAsync(NotificationClaim claim, ClaimOutcome outcome, CancellationToken ct);

    /// <summary>
    /// Gives back a claim whose send never started: Queued, attempt count restored, unlocked, due time unchanged.
    /// Fenced like <see cref="RecordAsync"/> (Status must still be Sending). False: nothing changed.
    /// </summary>
    Task<bool> ReleaseAsync(NotificationClaim claim, CancellationToken ct);
}
