using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;

namespace SPIC.Notifications.Channels.Push;

/// <summary>
/// Shared checks for the push channels. The queued row carries only <c>device:&lt;id&gt;</c>; this loads the device at send
/// time, refuses a device that is gone, moved to another user, or of the wrong platform, validates the token, then hands the
/// real token to the provider-specific <see cref="SendToDeviceAsync"/>. Every string in the result is scrubbed of the token.
/// A throw from <see cref="SendToDeviceAsync"/> is not caught: the processor retries it (push may be repeated).
/// <c>InvalidRecipient</c> is returned only for a dead token, because the processor deactivates the device on it.
/// </summary>
public abstract class PushChannelBase(IPushDeviceStore devices) : INotificationChannel
{
    public abstract NotificationChannelKind Kind { get; }
    public abstract bool IsConfigured { get; }
    public bool ResendAfterCrash => true;

    protected abstract IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; }

    /// <summary>Null when the token is acceptable, otherwise a short reason (never the token).</summary>
    protected abstract string? ValidateToken(PushDevice device);

    protected abstract Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct);

    /// <summary>Strings that must never reach a stored result. Default: the token.</summary>
    protected virtual IEnumerable<string> SecretsOf(PushDevice device) => new[] { device.Token };

    public async Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        if (!IsConfigured) return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured", ErrorMessage: $"{Kind} is not configured.");

        var m = delivery.Message;
        if (m.DeviceId is not { } deviceId)
            return Fail("NoDevice", "The message has no device.");

        var device = await devices.FindAsync(deviceId, ct);
        if (device == null || !device.IsActive)
            return Fail("DeviceInactive", "The device is gone or switched off.");

        // The token may have been re-registered by another user since the message was queued.
        if (m.TargetUserId != null && !string.Equals(device.UserId, m.TargetUserId, StringComparison.Ordinal))
            return Fail("DeviceMoved", "The device now belongs to another user.");

        if (!Platforms.Contains(device.Platform))
            return Fail("WrongPlatform", "The device is not a platform this channel serves.");

        if (ValidateToken(device) is { } reason)
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "BadToken", ErrorMessage: reason);

        var result = await SendToDeviceAsync(delivery, device, ct);
        return Scrub(result, SecretsOf(device));
    }

    private static ChannelSendResult Fail(string code, string message) => new(ChannelOutcome.PermanentFailure, ErrorCode: code, ErrorMessage: message);

    private static ChannelSendResult Scrub(ChannelSendResult r, IEnumerable<string> secrets)
    {
        var list = secrets.Where(s => !string.IsNullOrEmpty(s)).OrderByDescending(s => s.Length).ToList();
        if (list.Count == 0) return r;
        return r with
        {
            ErrorCode = Clean(r.ErrorCode, list),
            ErrorMessage = Clean(r.ErrorMessage, list),
            ProviderMessageId = Clean(r.ProviderMessageId, list),
        };
    }

    private static string? Clean(string? text, List<string> secrets)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var s in secrets) text = text.Replace(s, "[token]", StringComparison.OrdinalIgnoreCase);
        return text;
    }
}
