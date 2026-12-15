using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// Sends one claimed row through its channel plug-in and records the outcome. Never throws: every failure is logged
/// and, where it concerns the row, written onto it.
/// <list type="bullet">
/// <item>Fenced: it sends only while the row is still the claim's (Sending, same AttemptCount and RequeueCount), and records through
/// <see cref="INotificationQueue.RecordAsync"/>, which writes nothing once another claim owns the row.</item>
/// <item>Bounded: every send is cut off after <c>EffectiveLockSeconds - 20</c> seconds (at least 10), so it cannot
/// outlive its lock. Shutdown cuts off only a send on a channel that may resend (and is not sensitive); any other send
/// in flight is let finish within that timeout. A cut-off send, or one where the channel threw, is retryable on a channel
/// that may resend, otherwise Unknown. A channel that returns RetryableFailure is retried on every channel.</item>
/// <item>A claim whose send never started is released back to Queued.</item>
/// </list>
/// Logs carry the message id only, never a recipient or a secret.
/// </summary>
public sealed class NotificationProcessor
{
    public const string TimedOutReason = "Send timed out; not resent automatically.";
    public const string AmbiguousReason = "Send failed without a clear provider answer; not resent automatically.";

    private const int MaxErrorCodeLength = 50;
    private const int MaxErrorMessageLength = 1000;
    private const int MaxProviderIdLength = 200;
    private const int MaxDeactivatedReasonLength = 200;

    /// <summary>A provider's Retry-After is honoured up to this long.</summary>
    private static readonly TimeSpan MaxProviderRetryAfter = TimeSpan.FromHours(24);

    private enum Forced { None, Expired, Unknown }

    private readonly IServiceScopeFactory _scopes;
    private readonly IEnumerable<INotificationChannel> _channels;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly ILogger<NotificationProcessor> _log;

    public NotificationProcessor(IServiceScopeFactory scopes, IEnumerable<INotificationChannel> channels,
        IOptionsMonitor<NotificationOptions> options, ILogger<NotificationProcessor> log)
    {
        _scopes = scopes;
        _channels = channels;
        _options = options;
        _log = log;
    }

    /// <summary>Test hook only: replaces the <c>EffectiveLockSeconds - 20</c> send timeout. Not configuration.</summary>
    internal TimeSpan? SendTimeout { get; set; }

    /// <summary>
    /// Sends a claimed row and records the result. A row that is no longer this claim's is left alone (claim lost);
    /// a claim that cannot be started (shutdown, or a failure before the send) is released.
    /// </summary>
    public async Task ProcessAsync(NotificationClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        NotificationMessage? m;
        NotificationDelivery delivery;
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                m = await db.NotificationMessages.AsNoTracking().Include(x => x.Attachments).SingleOrDefaultAsync(x => x.Id == claim.Id, ct);
            }
            if (m == null || m.Status != NotificationStatus.Sending || m.AttemptCount != claim.AttemptCount || m.RequeueCount != claim.RequeueCount)
            {
                _log.LogWarning("Notification {Id}: claim lost (attempt {Claimed}; row is {State}); nothing sent.",
                    claim.Id, claim.AttemptCount, m == null ? "gone" : $"{m.Status}, attempt {m.AttemptCount}");
                return;
            }

            delivery = new NotificationDelivery(m, m.Recipient, ReadPayload(m), m.Attachments, null);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                _log.LogInformation("Notification {Id}: shutdown before the send started; releasing the claim.", claim.Id);
            else
                _log.LogError(ex, "Notification {Id}: could not prepare the send; releasing the claim.", claim.Id);
            await ReleaseAsync(claim);
            return;
        }

        await SendAndRecordAsync(claim, m, delivery, allowRetry: true, ct);
    }

    /// <summary>
    /// Sends <paramref name="delivery"/> (which may carry the real recipient, payload and secret of a sensitive row) and
    /// records the outcome on row <paramref name="m"/>, fenced by <c>m.AttemptCount</c>. A retryable failure is
    /// rescheduled by <see cref="RetryPolicy"/>.
    /// </summary>
    public Task<ChannelSendResult> SendAndRecordAsync(NotificationMessage m, NotificationDelivery delivery, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(m);
        return SendAndRecordAsync(new NotificationClaim(m.Id, m.Channel, m.AttemptCount, m.RequeueCount), m, delivery, allowRetry: true, ct);
    }

    /// <summary>For <c>SendNowAsync</c>: a failure is final (Failed), never handed back to the dispatcher.</summary>
    internal Task<ChannelSendResult> SendNowAndRecordAsync(NotificationMessage m, NotificationDelivery delivery, CancellationToken ct) =>
        SendAndRecordAsync(new NotificationClaim(m.Id, m.Channel, m.AttemptCount, m.RequeueCount), m, delivery, allowRetry: false, ct);

    private async Task<ChannelSendResult> SendAndRecordAsync(NotificationClaim claim, NotificationMessage m, NotificationDelivery delivery, bool allowRetry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var o = _options.CurrentValue;
        var (result, forced) = await SendAsync(m, delivery, o, ct);
        // Recorded even when shutdown cut the send short: the provider may already have the message.
        await RecordAsync(claim, m, result, forced, delivery, o, allowRetry && !m.Sensitive);
        return result;
    }

    /// <summary>The send half: decides Expired / Skipped up front, otherwise calls the plug-in under the timeout. Never throws.</summary>
    private async Task<(ChannelSendResult Result, Forced Forced)> SendAsync(NotificationMessage m, NotificationDelivery delivery, NotificationOptions o, CancellationToken ct)
    {
        if (m.ExpiresAt is { } expires && expires <= DateTime.UtcNow)
            return (new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "expired", ErrorMessage: "Expired before it could be sent."), Forced.Expired);

        if (!o.IsChannelEnabled(m.Channel))
            return (Skip($"Channel {m.Channel} is switched off (Notifications:ChannelEnabled)."), Forced.None);

        var plugin = _channels.FirstOrDefault(c => c.Kind == m.Channel);
        if (plugin == null) return (Skip($"No plug-in is registered for channel {m.Channel}."), Forced.None);
        if (!plugin.IsConfigured) return (Skip($"Channel {m.Channel} is not configured."), Forced.None);

        // A sensitive row is never resent either, so an ambiguous end makes it Unknown on any channel.
        var mayRepeat = plugin.ResendAfterCrash && !m.Sensitive;
        // Shutdown (ct) cuts off only a send that may be repeated. A send that is never resent (SMS, WhatsApp, any
        // sensitive row) is let finish so its real outcome is recorded instead of Unknown; the timeout alone bounds it.
        // If the process is killed first, the row stays Sending and the stale-lock sweep makes it Unknown.
        using var cut = mayRepeat ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        // EffectiveLockSeconds >= 30, so this is >= 10 s and always shorter than the lock.
        cut.CancelAfter(SendTimeout ?? TimeSpan.FromSeconds(o.EffectiveLockSeconds - 20));
        try
        {
            // WaitAsync: the cut-off holds even for a plug-in that ignores its token.
            var result = await plugin.SendAsync(delivery, cut.Token).WaitAsync(cut.Token);
            return (result ?? new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "no-result", ErrorMessage: "The channel returned no result."), Forced.None);
        }
        catch (OperationCanceledException) when (cut.IsCancellationRequested)
        {
            var why = mayRepeat && ct.IsCancellationRequested ? "shutdown" : "timeout";
            if (mayRepeat)
            {
                _log.LogWarning("Notification {Id}: {Channel} send cut off ({Why}); treated as retryable.", m.Id, m.Channel, why);
                return (new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "timeout", ErrorMessage: $"The send did not finish ({why})."), Forced.None);
            }
            _log.LogWarning("Notification {Id}: {Channel} send cut off ({Why}); marked Unknown, not resent.", m.Id, m.Channel, why);
            return (new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "timeout", ErrorMessage: TimedOutReason), Forced.Unknown);
        }
        catch (Exception ex)
        {
            // The exception text may quote the recipient or the message, so the row and the log get its type only.
            // A throw (unlike a returned RetryableFailure) is not a clear "nothing was sent": an HTTP timeout or a reset
            // after the request went out. So a channel that must not repeat (SMS, WhatsApp) marks it Unknown.
            if (mayRepeat)
            {
                _log.LogWarning("Notification {Id}: channel {Channel} threw {Exception}; treated as retryable.", m.Id, m.Channel, ex.GetType().Name);
                return (new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "exception", ErrorMessage: $"The channel threw {ex.GetType().Name}."), Forced.None);
            }
            _log.LogWarning("Notification {Id}: channel {Channel} threw {Exception}; marked Unknown, not resent.", m.Id, m.Channel, ex.GetType().Name);
            return (new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "exception", ErrorMessage: $"{AmbiguousReason} ({ex.GetType().Name})"), Forced.Unknown);
        }
    }

    private static ChannelSendResult Skip(string reason) => new(ChannelOutcome.NotConfigured, ErrorCode: "skipped", ErrorMessage: reason);

    private async Task RecordAsync(NotificationClaim claim, NotificationMessage m, ChannelSendResult result, Forced forced,
        NotificationDelivery delivery, NotificationOptions o, bool allowRetry)
    {
        try
        {
            var code = Clean(result.ErrorCode, MaxErrorCodeLength, delivery);
            var message = Clean(result.ErrorMessage, MaxErrorMessageLength, delivery);
            var outcome = forced switch
            {
                Forced.Expired => new ClaimOutcome(NotificationStatus.Expired, code, message),
                Forced.Unknown => new ClaimOutcome(NotificationStatus.Unknown, code, message),
                _ => result.Outcome switch
                {
                    ChannelOutcome.Sent => new ClaimOutcome(NotificationStatus.Sent, ProviderMessageId: Clean(result.ProviderMessageId, MaxProviderIdLength, delivery)),
                    ChannelOutcome.RetryableFailure => Retry(claim, code, message, result.RetryAfter, o, allowRetry),
                    ChannelOutcome.PermanentFailure => new ClaimOutcome(NotificationStatus.Failed, code, message),
                    ChannelOutcome.InvalidRecipient => new ClaimOutcome(NotificationStatus.Failed, code, message,
                        DeactivateDeviceId: m.DeviceId, DeactivatedReason: m.DeviceId == null ? null : Truncate(code ?? "InvalidRecipient", MaxDeactivatedReasonLength)),
                    _ => new ClaimOutcome(NotificationStatus.Skipped, code, message), // NotConfigured, switched off, no plug-in
                },
            };

            using var scope = _scopes.CreateScope();
            var written = await scope.ServiceProvider.GetRequiredService<INotificationQueue>().RecordAsync(claim, outcome, CancellationToken.None);
            if (written)
                _log.LogInformation("Notification {Id}: {Channel} attempt {Attempt} => {Status}.", claim.Id, claim.Channel, claim.AttemptCount, outcome.Status);
            else
                _log.LogWarning("Notification {Id}: claim lost while sending (attempt {Attempt}); outcome {Status} dropped.", claim.Id, claim.AttemptCount, outcome.Status);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification {Id}: could not record outcome {Outcome}.", claim.Id, result.Outcome);
        }
    }

    private static ClaimOutcome Retry(NotificationClaim claim, string? code, string? message, TimeSpan? providerRetryAfter, NotificationOptions o, bool allowRetry)
    {
        var now = DateTime.UtcNow;
        var next = allowRetry ? RetryPolicy.NextAttempt(claim.AttemptCount, o, now) : null;
        // The provider asked for a longer wait than the policy: honour it (capped), never shorten the policy's.
        if (next != null && providerRetryAfter is { } asked && asked > TimeSpan.Zero)
        {
            var wanted = now + (asked < MaxProviderRetryAfter ? asked : MaxProviderRetryAfter);
            if (wanted > next) next = wanted;
        }
        if (next != null) return new ClaimOutcome(NotificationStatus.Queued, code, message, RetryAfter: next.Value - now);
        return new ClaimOutcome(allowRetry ? NotificationStatus.NotSent : NotificationStatus.Failed, code, message);
    }

    private async Task ReleaseAsync(NotificationClaim claim)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            if (!await scope.ServiceProvider.GetRequiredService<INotificationQueue>().ReleaseAsync(claim, CancellationToken.None))
                _log.LogWarning("Notification {Id}: claim already lost; nothing to release.", claim.Id);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Notification {Id}: release failed; the stale-lock sweep will recover the row.", claim.Id);
        }
    }

    private NotificationPayload ReadPayload(NotificationMessage m)
    {
        if (string.IsNullOrWhiteSpace(m.PayloadJson)) return new NotificationPayload();
        try { return JsonSerializer.Deserialize<NotificationPayload>(m.PayloadJson) ?? new NotificationPayload(); }
        catch (JsonException)
        {
            _log.LogWarning("Notification {Id}: PayloadJson could not be read; sending without it.", m.Id);
            return new NotificationPayload();
        }
    }

    /// <summary>
    /// Provider text with the secret and the real recipient removed (on a sensitive row the real recipient differs from
    /// the masked one stored, which replaces it), then truncated to <paramref name="max"/>.
    /// </summary>
    internal static string? Clean(string? text, int max, NotificationDelivery delivery)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!string.IsNullOrEmpty(delivery.SecretText)) text = text.Replace(delivery.SecretText, "***", StringComparison.Ordinal);
        var real = delivery.Recipient;
        var stored = delivery.Message.Recipient;
        if (real.Length > 0 && real != stored)
        {
            text = text.Replace(real, stored, StringComparison.OrdinalIgnoreCase);
            // A provider may quote a phone without its country code.
            if (real.Length > 10 && real.All(char.IsAsciiDigit)) text = text.Replace(real[^10..], stored, StringComparison.Ordinal);
        }
        return Truncate(text, max);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
