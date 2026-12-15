using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Apns;

/// <summary>iOS and Mac Catalyst push through APNs (HTTP/2, provider token authentication).</summary>
public sealed class ApnsChannel(
    IPushDeviceStore devices,
    IOptionsMonitor<ApnsOptions> options,
    IOptionsMonitor<PushOptions> push,
    IPushTransport transport,
    ApnsTokenSigner signer) : PushChannelBase(devices)
{
    private const int MaxPayloadBytes = 4096;
    private const int MaxTtlSeconds = 30 * 24 * 3600;
    private static readonly TimeSpan ThrottleBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ServerBackoff = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public override NotificationChannelKind Kind => NotificationChannelKind.Apns;
    public override bool IsConfigured => options.CurrentValue.TryReadCredential(out _);
    protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } =
        new[] { NotificationDevicePlatform.iOS, NotificationDevicePlatform.MacCatalyst };

    protected override string? ValidateToken(PushDevice device) =>
        PushTokenRules.Validate(device.Platform, device.Token, PushTokenRules.DefaultWebPushHosts, PushTokenRules.DefaultWnsHostSuffixes);

    protected override async Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.TryReadCredential(out var credential))
            return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured", ErrorMessage: "Apns is not configured.");

        var body = BuildBody(delivery);
        if (body == null)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "PayloadTooLarge", ErrorMessage: "The message data is too large for APNs.");

        var m = delivery.Message;
        var host = o.UseSandbox ? "api.sandbox.push.apple.com" : "api.push.apple.com";
        // The token passed ValidateToken (hex only), so it is safe in the path.
        var uri = new Uri($"https://{host}/3/device/{device.Token}");
        var topic = device.Platform == NotificationDevicePlatform.MacCatalyst ? credential.MacCatalystBundleId : credential.BundleId;
        var now = DateTime.UtcNow;
        var ttl = PushContent.TtlSeconds(m.ExpiresAt, push.CurrentValue.DefaultTimeToLiveHours, now, MaxTtlSeconds);
        var expiration = new DateTimeOffset(now).ToUnixTimeSeconds() + ttl;

        for (var attempt = 0; ; attempt++)
        {
            var jwt = signer.GetToken(o, DateTime.UtcNow, forceNew: attempt > 0);
            var headers = new Dictionary<string, string>
            {
                ["authorization"] = "bearer " + jwt,
                ["apns-push-type"] = "alert",
                ["apns-topic"] = topic,
                ["apns-priority"] = m.Priority == NotificationPriority.High ? "10" : "5",
                ["apns-expiration"] = expiration.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["apns-collapse-id"] = PushContent.CollapseId(m.Id),
                ["apns-id"] = m.Id.ToString("D"),
            };
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.Apns, HttpMethod.Post, uri, headers, body, "application/json", Http2: true), ct);

            // An expired or rejected provider token: sign again once and resend, then leave it to the retry policy.
            var reason = ReadReason(response.Body);
            if (response.Status == 403 && reason is "ExpiredProviderToken" or "InvalidProviderToken")
            {
                if (attempt == 0) continue;
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "AUTH", ErrorMessage: "APNs rejected the provider token.");
            }
            return Map(response, reason);
        }
    }

    // ---- request -----------------------------------------------------------------------------------

    private static byte[]? BuildBody(NotificationDelivery delivery)
    {
        var m = delivery.Message;
        byte[] Build(string title, string text)
        {
            var root = new Dictionary<string, object>
            {
                ["aps"] = new Dictionary<string, object>
                {
                    ["alert"] = new Dictionary<string, string> { ["title"] = title, ["body"] = text },
                    ["sound"] = "default",
                },
                ["notificationId"] = m.Id.ToString("D"),
            };
            if (!string.IsNullOrEmpty(delivery.Payload.Route)) root["route"] = delivery.Payload.Route;
            if (delivery.Payload.Data is { Count: > 0 } data) root["data"] = data;
            return JsonSerializer.SerializeToUtf8Bytes(root, Json);
        }

        // Everything except title and body is fixed; fit them into what is left, then check the real encoded size.
        // JSON escaping can add bytes, so shrink the budget by a third of any excess and try again until it fits.
        var budget = MaxPayloadBytes - Build("", "").Length;
        while (budget > 0)
        {
            var (title, text) = PushContent.Fit(m.Title, m.Body, budget);
            var bytes = Build(title, text);
            if (bytes.Length <= MaxPayloadBytes) return bytes;
            budget -= Math.Max(1, (bytes.Length - MaxPayloadBytes) / 3);
        }
        var empty = Build("", "");
        return empty.Length <= MaxPayloadBytes ? empty : null;
    }

    // ---- response ----------------------------------------------------------------------------------

    private static ChannelSendResult Map(PushHttpResponse response, string? reason)
    {
        if (response.Status == 200)
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: response.Headers.TryGetValue("apns-id", out var id) ? id : null);

        var code = reason ?? "HTTP" + response.Status;

        // 410 (any reason) and 400 BadDeviceToken: the token is dead. Everything else, including DeviceTokenNotForTopic and
        // Forbidden (a wrong topic or key, a configuration mistake), is not the token's fault.
        if (response.Status == 410 || (response.Status == 400 && reason == "BadDeviceToken"))
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: code, ErrorMessage: Text(code));

        if (response.Status == 429)
        {
            var wait = PushContent.ParseRetryAfter(response, DateTime.UtcNow);
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code),
                RetryAfter: wait is { } w && w > ThrottleBackoff ? w : ThrottleBackoff);
        }
        if (response.Status >= 500)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code), RetryAfter: ServerBackoff);

        return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: code, ErrorMessage: Text(code));
    }

    private static string Text(string code) => $"APNs refused the message ({code}).";

    /// <summary>The body's <c>reason</c>, only if it is a plain identifier (letters and digits, at most 40), so no body text or token can leak.</summary>
    private static string? ReadReason(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("reason", out var r) || r.ValueKind != JsonValueKind.String) return null;
            var s = r.GetString();
            return !string.IsNullOrEmpty(s) && s.Length <= 40 && s.All(char.IsAsciiLetterOrDigit) ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
