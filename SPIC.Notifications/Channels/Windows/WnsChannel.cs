using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Windows;

/// <summary>Windows push through WNS: a toast posted to the device's channel URI with an Entra bearer token.</summary>
public sealed class WnsChannel(
    IPushDeviceStore devices,
    IOptionsMonitor<WindowsPushOptions> options,
    IOptionsMonitor<PushOptions> push,
    IPushTransport transport,
    IWnsAccessTokenSource tokens) : PushChannelBase(devices)
{
    private const int MaxPayloadBytes = 5000;
    private const int MaxTtlSeconds = 2_419_200;
    private static readonly TimeSpan ThrottleBackoff = TimeSpan.FromMinutes(5);

    public override NotificationChannelKind Kind => NotificationChannelKind.Windows;
    public override bool IsConfigured => options.CurrentValue.TryReadCredential(out _);
    protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } = new[] { NotificationDevicePlatform.Windows };

    protected override string? ValidateToken(PushDevice device) =>
        PushTokenRules.Validate(device.Platform, device.Token, PushTokenRules.DefaultWebPushHosts, options.CurrentValue.EffectiveAllowedHostSuffixes);

    protected override async Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.TryReadCredential(out _))
            return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured", ErrorMessage: "Windows is not configured.");

        // The checks are repeated here because the configuration may have changed since ValidateToken.
        if (!Uri.TryCreate(device.Token, UriKind.Absolute, out var channelUri) || !PushTokenRules.HostAllowed(channelUri, o.EffectiveAllowedHostSuffixes))
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "BadToken", ErrorMessage: "The WNS channel URI is not acceptable.");

        var m = delivery.Message;
        var body = BuildToast(delivery);
        if (body == null)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "PAYLOAD_TOO_LARGE", ErrorMessage: "The message is too large for WNS.");

        var ttl = PushContent.TtlSeconds(m.ExpiresAt, push.CurrentValue.DefaultTimeToLiveHours, DateTime.UtcNow, MaxTtlSeconds);
        for (var attempt = 0; ; attempt++)
        {
            string accessToken;
            try
            {
                accessToken = await tokens.GetTokenAsync(forceRefresh: attempt > 0, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                // Entra refused or could not be reached. Fixed text: no secret and no response body.
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "AUTH_TOKEN", ErrorMessage: "Could not get a WNS access token.");
            }
            var headers = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + accessToken,
                ["X-WNS-Type"] = "wns/toast",
                ["X-WNS-TTL"] = ttl.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["X-WNS-Tag"] = PushContent.ShortTag(m.Id),
            };
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.Wns, HttpMethod.Post, channelUri, headers, body, "text/xml"), ct);

            // An expired or revoked access token: refresh once and resend, then leave it to the retry policy.
            if (response.Status == 401 && attempt == 0) continue;
            if (response.Status == 401)
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "AUTH", ErrorMessage: "WNS rejected the access token.");
            return Map(response);
        }
    }

    // ---- request -----------------------------------------------------------------------------------

    private static byte[]? BuildToast(NotificationDelivery delivery)
    {
        var m = delivery.Message;
        var launch = new StringBuilder();
        if (!string.IsNullOrEmpty(delivery.Payload.Route)) launch.Append("route=").Append(Uri.EscapeDataString(delivery.Payload.Route)).Append('&');
        launch.Append("id=").Append(m.Id.ToString("D"));
        var launchText = XmlSafe(launch.ToString());

        byte[] Build(string title, string text)
        {
            var toast = new XElement("toast", new XAttribute("launch", launchText),
                new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                    new XElement("text", title), new XElement("text", text))));
            using var ms = new MemoryStream();
            using (var writer = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true, CheckCharacters = true }))
                toast.WriteTo(writer);
            return ms.ToArray();
        }

        // Fit title and body into what is left, then check the real encoded size: XML escaping can add bytes
        // (& is 5), so shrink the budget by the excess and try again until it fits.
        var budget = MaxPayloadBytes - Build("", "").Length;
        while (budget > 0)
        {
            var (title, text) = PushContent.Fit(XmlSafe(m.Title), XmlSafe(m.Body), budget);
            var bytes = Build(title, text);
            if (bytes.Length <= MaxPayloadBytes) return bytes;
            budget -= Math.Max(1, bytes.Length - MaxPayloadBytes);
        }
        var empty = Build("", "");
        return empty.Length <= MaxPayloadBytes ? empty : null;
    }

    /// <summary>Drops characters XML 1.0 cannot carry (control characters, lone surrogates).</summary>
    private static string XmlSafe(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(c).Append(s[++i]); }
            else if (XmlConvert.IsXmlChar(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    // ---- response ----------------------------------------------------------------------------------

    private static ChannelSendResult Map(PushHttpResponse response)
    {
        var status = response.Status;
        if (status == 200)
        {
            response.Headers.TryGetValue("X-WNS-Status", out var wnsStatus);
            var s = wnsStatus?.Trim().ToLowerInvariant();
            if (s is "dropped" or "channelthrottled")
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: s, ErrorMessage: $"WNS did not deliver the message ({s}).");
            response.Headers.TryGetValue("X-WNS-Msg-ID", out var id);
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: Clamp(id));
        }

        var code = "HTTP" + status;
        var text = $"WNS refused the message ({code}).";
        // 404 / 410: the channel is gone. Everything else, 403 (app or credential mismatch) included, is not the token's fault.
        if (status is 404 or 410)
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: code, ErrorMessage: text);
        if (status is 406 or 429)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: text,
                RetryAfter: PushContent.ParseRetryAfter(response, DateTime.UtcNow) ?? ThrottleBackoff);
        if (status >= 500)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: text,
                RetryAfter: PushContent.ParseRetryAfter(response, DateTime.UtcNow));
        return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: code, ErrorMessage: text);
    }

    private static string? Clamp(string? id) => string.IsNullOrWhiteSpace(id) ? null : (id.Length <= 100 ? id.Trim() : id[..100]);
}
