using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.WebPush;

/// <summary>Browser push through the subscription's own push service: VAPID authentication, RFC 8291 encrypted body.</summary>
public class WebPushChannel(
    IPushDeviceStore devices,
    IOptionsMonitor<WebPushOptions> options,
    IOptionsMonitor<PushOptions> push,
    IPushTransport transport,
    VapidSigner signer) : PushChannelBase(devices)
{
    private const int MaxTtlSeconds = 2_419_200;
    private static readonly TimeSpan ThrottleBackoff = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public override NotificationChannelKind Kind => NotificationChannelKind.WebPush;
    public override bool IsConfigured => options.CurrentValue.TryReadCredential(out _);
    protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } = new[] { NotificationDevicePlatform.Web };

    protected override string? ValidateToken(PushDevice device) =>
        PushTokenRules.Validate(device.Platform, device.Token, options.CurrentValue.EffectiveAllowedEndpointHosts, PushTokenRules.DefaultWnsHostSuffixes);

    /// <summary>The token, the endpoint URL (it identifies the browser) and the two subscription keys.</summary>
    protected override IEnumerable<string> SecretsOf(PushDevice device)
    {
        var list = new List<string> { device.Token };
        try
        {
            using var doc = JsonDocument.Parse(device.Token);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                Add(list, root, "endpoint");
                if (root.TryGetProperty("keys", out var keys) && keys.ValueKind == JsonValueKind.Object)
                {
                    Add(list, keys, "p256dh");
                    Add(list, keys, "auth");
                }
            }
        }
        catch (JsonException)
        {
            // not JSON: the whole token is already listed
        }
        if (PushTokenRules.ParseSubscription(device.Token) is { } sub)
        {
            list.Add(sub.Endpoint.ToString());
            list.Add(sub.Endpoint.AbsoluteUri);
        }
        return list;
    }

    private static void Add(List<string> list, JsonElement o, string name)
    {
        if (o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) list.Add(s);
    }

    protected override async Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.TryReadCredential(out _))
            return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured", ErrorMessage: "WebPush is not configured.");

        var sub = PushTokenRules.ParseSubscription(device.Token);
        if (sub == null || !PushTokenRules.HostAllowed(sub.Endpoint, o.EffectiveAllowedEndpointHosts))
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "BadToken", ErrorMessage: "The web push subscription is not acceptable.");

        var m = delivery.Message;
        var plaintext = BuildPlaintext(delivery);
        var body = WebPushEncryptor.Encrypt(plaintext, sub.P256dh, sub.Auth);

        var now = DateTime.UtcNow;
        var ttl = PushContent.TtlSeconds(m.ExpiresAt, push.CurrentValue.DefaultTimeToLiveHours, now, MaxTtlSeconds);
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = signer.GetAuthorization(sub.Endpoint, o, now),
            ["TTL"] = ttl.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Urgency"] = m.Priority == NotificationPriority.High ? "high" : "normal",
            ["Topic"] = PushContent.CollapseId(m.Id),
            ["Content-Encoding"] = "aes128gcm",
        };
        var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.WebPush, HttpMethod.Post, sub.Endpoint, headers, body, "application/octet-stream"), ct);
        return Map(response);
    }

    // ---- request -----------------------------------------------------------------------------------

    private static byte[] BuildPlaintext(NotificationDelivery delivery)
    {
        var m = delivery.Message;
        byte[] Build(string title, string text)
        {
            var root = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["body"] = text,
                ["route"] = string.IsNullOrEmpty(delivery.Payload.Route) ? null : delivery.Payload.Route,
                ["data"] = delivery.Payload.Data is { Count: > 0 } d ? d : null,
                ["id"] = m.Id.ToString("D"),
                ["tag"] = PushContent.CollapseId(m.Id),
            };
            return JsonSerializer.SerializeToUtf8Bytes(root, Json);
        }

        // Fit title and body into what the record leaves, then check the real encoded size (JSON escaping can add bytes).
        var max = WebPushEncryptor.MaxPlaintextBytes;
        var budget = max - Build("", "").Length;
        while (budget > 0)
        {
            var (title, text) = PushContent.Fit(m.Title, m.Body, budget);
            var bytes = Build(title, text);
            if (bytes.Length <= max) return bytes;
            budget -= Math.Max(1, (bytes.Length - max) / 3);
        }
        // Route and data alone fill the record: send the notification without them rather than not at all.
        var bare = new Dictionary<string, object?> { ["title"] = "", ["body"] = "", ["id"] = m.Id.ToString("D"), ["tag"] = PushContent.CollapseId(m.Id) };
        return JsonSerializer.SerializeToUtf8Bytes(bare, Json);
    }

    // ---- response ----------------------------------------------------------------------------------

    private static ChannelSendResult Map(PushHttpResponse response)
    {
        var status = response.Status;
        // The Location header (a status resource) is not stored: it identifies the subscription.
        if (status is 200 or 201 or 202) return new ChannelSendResult(ChannelOutcome.Sent);

        var code = "HTTP" + status;
        if (status is 404 or 410)
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: code, ErrorMessage: "The push service says the subscription is gone.");

        // 401/403: the push service rejected our VAPID identity (wrong key, expired token, wrong audience). That is a
        // configuration problem, never a dead subscription.
        if (status is 401 or 403)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "VAPID", ErrorMessage: "The push service rejected the VAPID credentials.");

        if (status == 429)
        {
            var wait = PushContent.ParseRetryAfter(response, DateTime.UtcNow);
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code),
                RetryAfter: wait is { } w && w > ThrottleBackoff ? w : ThrottleBackoff);
        }
        if (status >= 500 || status == 408)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code),
                RetryAfter: PushContent.ParseRetryAfter(response, DateTime.UtcNow));

        return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: code, ErrorMessage: Text(code));
    }

    private static string Text(string code) => $"The push service refused the message ({code}).";
}
