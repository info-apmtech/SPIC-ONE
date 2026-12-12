using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Recipients;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Dispatch;

/// <summary>
/// Sends one claimed row through its channel plug-in and records the outcome. Never throws: every failure is logged
/// and, where it concerns the row, written onto it. Reads and writes through its own DbContext scope, and tolerates the
/// row having been changed or deleted meanwhile. Logs carry the message id only, never a recipient or a secret.
/// </summary>
public sealed class NotificationProcessor
{
    private const int MaxErrorCodeLength = 50;
    private const int MaxErrorMessageLength = 1000;
    private const int MaxProviderIdLength = 200;
    private const int MaxDeactivatedReasonLength = 200;

    private static readonly NotificationChannelKind[] OnByDefault =
        { NotificationChannelKind.Email, NotificationChannelKind.Sms, NotificationChannelKind.WhatsApp };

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

    /// <summary>Loads a claimed (Sending) row, sends it and records the result. Anything else is left alone.</summary>
    public async Task ProcessAsync(Guid messageId, CancellationToken ct)
    {
        try
        {
            NotificationMessage? m;
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                m = await db.NotificationMessages.AsNoTracking().Include(x => x.Attachments).SingleOrDefaultAsync(x => x.Id == messageId, ct);
            }
            if (m == null) { _log.LogWarning("Notification {Id}: row not found; nothing sent.", messageId); return; }
            if (m.Status != NotificationStatus.Sending) { _log.LogWarning("Notification {Id}: status is {Status}, not Sending; nothing sent.", messageId, m.Status); return; }

            var delivery = new NotificationDelivery(m, m.Recipient, ReadPayload(m), m.Attachments, null);
            await SendAndRecordAsync(m, delivery, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.LogInformation("Notification {Id}: processing stopped by shutdown; the stale-lock sweep will pick it up.", messageId);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification {Id}: processing failed.", messageId);
        }
    }

    /// <summary>
    /// Sends <paramref name="delivery"/> (which may carry the real recipient, payload and secret of a sensitive row) and
    /// records the outcome on row <paramref name="m"/>. A retryable failure is rescheduled by <see cref="RetryPolicy"/>.
    /// </summary>
    public Task<ChannelSendResult> SendAndRecordAsync(NotificationMessage m, NotificationDelivery delivery, CancellationToken ct) =>
        SendAndRecordAsync(m, delivery, allowRetry: true, ct);

    /// <summary>For <c>SendNowAsync</c>: a failure is final (Failed), never handed back to the dispatcher.</summary>
    internal Task<ChannelSendResult> SendNowAndRecordAsync(NotificationMessage m, NotificationDelivery delivery, CancellationToken ct) =>
        SendAndRecordAsync(m, delivery, allowRetry: false, ct);

    private async Task<ChannelSendResult> SendAndRecordAsync(NotificationMessage m, NotificationDelivery delivery, bool allowRetry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(delivery);
        var o = _options.CurrentValue;

        var (result, expired) = await SendAsync(m, delivery, o, ct);
        // The outcome is recorded even when shutdown cancelled the send: the provider may already have the message.
        await RecordAsync(m.Id, result, expired, delivery, o, allowRetry && !m.Sensitive);
        return result;
    }

    /// <summary>The send half: decides Expired / Skipped up front, otherwise calls the plug-in. Never throws.</summary>
    private async Task<(ChannelSendResult Result, bool Expired)> SendAsync(NotificationMessage m, NotificationDelivery delivery, NotificationOptions o, CancellationToken ct)
    {
        if (m.ExpiresAt is { } expires && expires <= DateTime.UtcNow)
            return (new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "expired", ErrorMessage: "Expired before it could be sent."), true);

        if (!IsEnabled(o, m.Channel))
            return (Skip($"Channel {m.Channel} is switched off (Notifications:ChannelEnabled)."), false);

        var plugin = _channels.FirstOrDefault(c => c.Kind == m.Channel);
        if (plugin == null) return (Skip($"No plug-in is registered for channel {m.Channel}."), false);
        if (!plugin.IsConfigured) return (Skip($"Channel {m.Channel} is not configured."), false);

        try
        {
            var result = await plugin.SendAsync(delivery, ct);
            return (result ?? new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "no-result", ErrorMessage: "The channel returned no result."), false);
        }
        catch (Exception ex)
        {
            // The exception text may quote the recipient or the message, so the row and the log get its type only.
            _log.LogWarning("Notification {Id}: channel {Channel} threw {Exception}; treated as retryable.", m.Id, m.Channel, ex.GetType().Name);
            return (new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "exception", ErrorMessage: $"The channel threw {ex.GetType().Name}."), false);
        }
    }

    private static ChannelSendResult Skip(string reason) => new(ChannelOutcome.NotConfigured, ErrorCode: "skipped", ErrorMessage: reason);

    private async Task RecordAsync(Guid id, ChannelSendResult result, bool expired, NotificationDelivery delivery, NotificationOptions o, bool allowRetry)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationMessages.Include(x => x.Attachments).SingleOrDefaultAsync(x => x.Id == id);
            if (row == null) { _log.LogWarning("Notification {Id}: row was deleted while sending; outcome {Outcome} not recorded.", id, result.Outcome); return; }
            // Unknown: the stale-lock sweep gave up on this send while it was still running; the real answer is better.
            if (row.Status is not (NotificationStatus.Sending or NotificationStatus.Unknown))
            {
                _log.LogWarning("Notification {Id}: row changed to {Status} while sending; outcome {Outcome} not recorded.", id, row.Status, result.Outcome);
                return;
            }

            var now = DateTime.UtcNow;
            row.LockedUntil = null;
            row.ErrorCode = Clean(result.ErrorCode, MaxErrorCodeLength, delivery);
            row.ErrorMessage = Clean(result.ErrorMessage, MaxErrorMessageLength, delivery);

            switch (result.Outcome)
            {
                case var _ when expired:
                    row.Status = NotificationStatus.Expired;
                    break;

                case ChannelOutcome.Sent:
                    row.Status = NotificationStatus.Sent;
                    row.SentAt = now;
                    row.ProviderMessageId = Clean(result.ProviderMessageId, MaxProviderIdLength, delivery);
                    row.ErrorCode = null;
                    row.ErrorMessage = null;
                    foreach (var a in row.Attachments) a.Content = Array.Empty<byte>();
                    break;

                case ChannelOutcome.RetryableFailure:
                    var next = allowRetry ? RetryPolicy.NextAttempt(row.AttemptCount, o, now) : null;
                    if (next != null) { row.Status = NotificationStatus.Queued; row.NextAttemptAt = next.Value; }
                    else row.Status = allowRetry ? NotificationStatus.NotSent : NotificationStatus.Failed;
                    break;

                case ChannelOutcome.PermanentFailure:
                    row.Status = NotificationStatus.Failed;
                    break;

                case ChannelOutcome.InvalidRecipient:
                    row.Status = NotificationStatus.Failed;
                    if (row.DeviceId is { } deviceId)
                    {
                        var device = await db.NotificationDevices.SingleOrDefaultAsync(d => d.Id == deviceId);
                        if (device is { IsActive: true })
                        {
                            device.IsActive = false;
                            device.DeactivatedAt = now;
                            device.DeactivatedReason = Truncate(row.ErrorCode ?? "InvalidRecipient", MaxDeactivatedReasonLength);
                        }
                    }
                    break;

                default: // NotConfigured, switched off, no plug-in
                    row.Status = NotificationStatus.Skipped;
                    break;
            }

            await db.SaveChangesAsync();
            _log.LogInformation("Notification {Id}: {Channel} attempt {Attempt} => {Status}.", id, row.Channel, row.AttemptCount, row.Status);
        }
        catch (DbUpdateConcurrencyException)
        {
            _log.LogWarning("Notification {Id}: row changed or deleted while recording outcome {Outcome}; not recorded.", id, result.Outcome);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notification {Id}: could not record outcome {Outcome}.", id, result.Outcome);
        }
    }

    /// <summary>Missing key: on for Email, SMS and WhatsApp, off for the push channels.</summary>
    private static bool IsEnabled(NotificationOptions o, NotificationChannelKind kind)
    {
        foreach (var (key, value) in o.ChannelEnabled)
            if (string.Equals(key, kind.ToString(), StringComparison.OrdinalIgnoreCase)) return value;
        return OnByDefault.Contains(kind);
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
    /// Provider text is stored only after removing the secret and the real recipient (which, on a sensitive row, differs
    /// from the masked one stored), then truncated to the column.
    /// </summary>
    private static string? Clean(string? text, int max, NotificationDelivery delivery)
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
