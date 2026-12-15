using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Fcm;

/// <summary>Android push through Firebase Cloud Messaging HTTP v1.</summary>
public sealed class FcmChannel(
    IPushDeviceStore devices,
    IOptionsMonitor<FcmOptions> options,
    IOptionsMonitor<PushOptions> push,
    IPushTransport transport,
    IFcmAccessTokenSource tokens) : PushChannelBase(devices)
{
    private const int MaxPayloadBytes = 4096;
    private const int MaxTtlSeconds = 2_419_200;
    private static readonly TimeSpan MinQuotaBackoff = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public override NotificationChannelKind Kind => NotificationChannelKind.Fcm;
    public override bool IsConfigured => options.CurrentValue.TryReadCredential(out _);
    protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } = new[] { NotificationDevicePlatform.Android };

    protected override string? ValidateToken(PushDevice device) =>
        PushTokenRules.Validate(device.Platform, device.Token, PushTokenRules.DefaultWebPushHosts, PushTokenRules.DefaultWnsHostSuffixes);

    protected override async Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)
    {
        if (!options.CurrentValue.TryReadCredential(out var credential))
            return new ChannelSendResult(ChannelOutcome.NotConfigured, ErrorCode: "NotConfigured", ErrorMessage: "Fcm is not configured.");

        var body = BuildBody(delivery, device);
        if (body == null)
            return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: "PAYLOAD_TOO_LARGE", ErrorMessage: "The message data is too large for FCM.");

        var uri = new Uri($"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(credential.ProjectId)}/messages:send");
        for (var attempt = 0; ; attempt++)
        {
            string accessToken;
            try
            {
                accessToken = await tokens.GetTokenAsync(forceRefresh: attempt > 0, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                // The token endpoint refused or could not be reached. Fixed text: no secret and no response body.
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "AUTH_TOKEN", ErrorMessage: "Could not get an FCM access token.");
            }
            var response = await transport.SendAsync(new PushHttpRequest(PushHttpClients.Fcm, HttpMethod.Post, uri,
                new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken }, body, "application/json"), ct);

            // An expired or revoked access token: refresh once and resend, then leave it to the retry policy.
            if (response.Status == 401 && attempt == 0) continue;
            if (response.Status == 401)
                return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "AUTH", ErrorMessage: "FCM rejected the access token.");
            return Map(response);
        }
    }

    // ---- request -----------------------------------------------------------------------------------

    private byte[]? BuildBody(NotificationDelivery delivery, PushDevice device)
    {
        var m = delivery.Message;
        var data = new Dictionary<string, string>();
        foreach (var (k, v) in PushContent.DataWithRoute(delivery))
            if (!IsReservedKey(k)) data[k] = v ?? "";

        var ttl = PushContent.TtlSeconds(m.ExpiresAt, push.CurrentValue.DefaultTimeToLiveHours, DateTime.UtcNow, MaxTtlSeconds);
        var priority = m.Priority == NotificationPriority.High ? "HIGH" : "NORMAL";
        var tag = PushContent.CollapseId(m.Id);

        byte[] Build(string title, string text) => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["message"] = new Dictionary<string, object>
            {
                ["token"] = device.Token,
                ["notification"] = new Dictionary<string, string> { ["title"] = title, ["body"] = text },
                ["data"] = data,
                ["android"] = new Dictionary<string, object>
                {
                    ["priority"] = priority,
                    ["ttl"] = $"{ttl}s",
                    ["notification"] = new Dictionary<string, string> { ["tag"] = tag },
                },
            },
        }, Json);

        // Everything except title and body is fixed; fit them into what is left, then check the real encoded size.
        // JSON escaping can add bytes (an emoji becomes a 12-byte surrogate escape), so shrink the budget by a third of
        // any excess (an escape costs at most three times the raw bytes) and try again until it fits.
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

    private static bool IsReservedKey(string key) =>
        key.Equals("from", StringComparison.OrdinalIgnoreCase)
        || key.Equals("message_type", StringComparison.OrdinalIgnoreCase)
        || key.Equals("notification", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("gcm", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("google", StringComparison.OrdinalIgnoreCase);

    // ---- response ----------------------------------------------------------------------------------

    private static ChannelSendResult Map(PushHttpResponse response)
    {
        if (response.Status == 200)
            return new ChannelSendResult(ChannelOutcome.Sent, ProviderMessageId: ReadName(response.Body));

        var (status, errorCode, tokenFieldBad) = ParseError(response.Body);
        var code = errorCode ?? status ?? "HTTP" + response.Status;

        if (errorCode == "UNREGISTERED")
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "UNREGISTERED", ErrorMessage: Text("UNREGISTERED"));
        if (response.Status == 400 && tokenFieldBad)
            return new ChannelSendResult(ChannelOutcome.InvalidRecipient, ErrorCode: "INVALID_TOKEN", ErrorMessage: Text("INVALID_TOKEN"));

        if (response.Status == 429)
        {
            var wait = PushContent.ParseRetryAfter(response, DateTime.UtcNow);
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code),
                RetryAfter: wait is { } w && w > MinQuotaBackoff ? w : MinQuotaBackoff);
        }
        if (response.Status >= 500)
            return new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: code, ErrorMessage: Text(code),
                RetryAfter: PushContent.ParseRetryAfter(response, DateTime.UtcNow));

        // A bare 404 (NOT_FOUND without UNREGISTERED, e.g. a wrong project id) is a configuration mistake, not a dead token.
        // Other 4xx (including 403 SENDER_ID_MISMATCH, a configuration mistake) and anything unexpected: not the token's fault.
        return new ChannelSendResult(ChannelOutcome.PermanentFailure, ErrorCode: code, ErrorMessage: Text(code));
    }

    private static string Text(string code) => $"FCM refused the message ({code}).";

    private static string? ReadName(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The error's status and FcmError code (both limited to A-Z, 0-9 and underscore, so no body text or token can leak) and whether a BadRequest violation names the token.</summary>
    private static (string? Status, string? ErrorCode, bool TokenField) ParseError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return (null, null, false);
            var status = error.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? Safe(s.GetString()) : null;
            string? errorCode = null;
            var tokenField = false;
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in details.EnumerateArray())
                {
                    if (d.ValueKind != JsonValueKind.Object) continue;
                    if (d.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String) errorCode ??= Safe(ec.GetString());
                    if (d.TryGetProperty("fieldViolations", out var fv) && fv.ValueKind == JsonValueKind.Array)
                        foreach (var v in fv.EnumerateArray())
                            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.String
                                && string.Equals(f.GetString(), "message.token", StringComparison.Ordinal))
                                tokenField = true;
                }
            }
            return (status, errorCode, tokenField);
        }
        catch (JsonException)
        {
            return (null, null, false);
        }
    }

    private static string? Safe(string? code) =>
        !string.IsNullOrEmpty(code) && code.Length <= 40 && code.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_') ? code : null;
}
