using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;

namespace Spic.Infrastructure.Services.Sms;

/// <summary>
/// Sends the OTP through the MSG91 Flow API (POST https://control.msg91.com/api/v5/flow) with a
/// DLT-approved template whose variable is named "otp". The code travels in the JSON body, never in
/// the URL, so HttpClient's request logging cannot leak it; failures are logged with the masked
/// number and the provider's message only.
/// </summary>
public sealed class Msg91SmsSender : ISmsSender
{
    public const string HttpClientName = "Msg91";
    private const string Endpoint = "https://control.msg91.com/api/v5/flow";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Msg91Options _options;
    private readonly ILogger<Msg91SmsSender> _logger;

    public Msg91SmsSender(IHttpClientFactory httpClientFactory, IOptions<SmsOptions> options, ILogger<Msg91SmsSender> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value.Msg91;
        _logger = logger;
    }

    public string ProviderName => SmsOptions.Msg91Provider;

    public bool DeliversRealSms => true;

    public async Task<SmsSendResult> SendOtpAsync(string phone, string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AuthKey) || string.IsNullOrWhiteSpace(_options.TemplateId))
        {
            _logger.LogError("MSG91 is selected (Sms:Provider) but Sms:Msg91:AuthKey or Sms:Msg91:TemplateId is empty.");
            return SmsSendResult.Fail(SmsFailureKind.NotConfigured, "SMS is not set up yet.");
        }

        var payload = new Dictionary<string, object?>
        {
            ["template_id"] = _options.TemplateId,
            ["short_url"] = "0",
            ["recipients"] = new[] { new Dictionary<string, string> { ["mobiles"] = "91" + phone, ["otp"] = code } }
        };
        if (!string.IsNullOrWhiteSpace(_options.SenderId)) payload["sender"] = _options.SenderId;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("authkey", _options.AuthKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode && IsSuccessBody(body))
                return SmsSendResult.Ok;

            _logger.LogWarning("MSG91 OTP send to {Phone} failed with {Status}: {Message}",
                FarmerPhone.Mask(phone), (int)response.StatusCode, MessageOf(body));
            return SmsSendResult.Fail(Classify((int)response.StatusCode, body), "SMS could not be sent.");
        }
        catch (HttpRequestException ex) when (SmsConnectFailure.NothingWasSent(ex))
        {
            _logger.LogWarning("MSG91 OTP send to {Phone} failed: {Error}, {Kind}", FarmerPhone.Mask(phone), ex.GetType().Name, SmsFailureKind.NotAttempted);
            return SmsSendResult.Fail(SmsFailureKind.NotAttempted, "SMS could not be sent.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // TaskCanceledException (the 10 s timeout) derives from OperationCanceledException.
            _logger.LogWarning("MSG91 OTP send to {Phone} failed: {Error}", FarmerPhone.Mask(phone), ex.GetType().Name);
            return SmsSendResult.Fail(SmsFailureKind.Ambiguous, "SMS could not be sent.");
        }
    }

    /// <summary>
    /// General text through the same Flow API. <paramref name="templateId"/> is the DLT-approved template and is
    /// required (the configured OTP template is never borrowed for other text); <paramref name="variables"/> become
    /// the recipient's template fields. <paramref name="text"/> is not sent: MSG91 sends the template. The auth key
    /// travels only in the request header; a failure logs the last four digits, the HTTP status and the failure kind
    /// only (never provider text). The failure kind tells the caller whether the message may already have been sent.
    /// </summary>
    public async Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(templateId))
            return SmsSendResult.Fail(SmsFailureKind.Refused, SmsSendResult.NoTemplateError);

        if (string.IsNullOrWhiteSpace(_options.AuthKey))
        {
            _logger.LogError("MSG91 is selected (Sms:Provider) but Sms:Msg91:AuthKey is empty.");
            return SmsSendResult.Fail(SmsFailureKind.NotConfigured, "SMS is not set up yet.");
        }

        var recipient = new Dictionary<string, string>();
        if (variables is not null)
            foreach (var (key, value) in variables)
                if (!string.Equals(key, "smsTemplateId", StringComparison.Ordinal)) recipient[key] = value;
        recipient["mobiles"] = "91" + phone; // set last: a variable can never redirect the message

        var payload = new Dictionary<string, object?>
        {
            ["template_id"] = templateId,
            ["short_url"] = "0",
            ["recipients"] = new[] { recipient }
        };
        if (!string.IsNullOrWhiteSpace(_options.SenderId)) payload["sender"] = _options.SenderId;

        var shown = SmsPhoneMask.LastFour(phone);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("authkey", _options.AuthKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode && IsSuccessBody(body))
                return SmsSendResult.Ok;

            var kind = Classify((int)response.StatusCode, body);
            _logger.LogWarning("MSG91 text send to {Phone} failed: HTTP {Status}, {Kind}", shown, (int)response.StatusCode, kind);
            return SmsSendResult.Fail(kind, "SMS could not be sent.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller cancelled: not a provider answer
        }
        catch (HttpRequestException ex) when (SmsConnectFailure.NothingWasSent(ex))
        {
            // DNS, connect or TLS handshake failure: the request never reached MSG91, so it is safe to try again.
            _logger.LogWarning("MSG91 text send to {Phone} failed: {Error}, {Kind}", shown, ex.GetType().Name, SmsFailureKind.NotAttempted);
            return SmsSendResult.Fail(SmsFailureKind.NotAttempted, "SMS could not be sent.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // The HttpClient timeout (TaskCanceledException) or a connection error: MSG91 may already have accepted it.
            _logger.LogWarning("MSG91 text send to {Phone} failed: {Error}, {Kind}", shown, ex.GetType().Name, SmsFailureKind.Ambiguous);
            return SmsSendResult.Fail(SmsFailureKind.Ambiguous, "SMS could not be sent.");
        }
    }

    /// <summary>429 is rate limiting; a 2xx whose body says "error" and any other 4xx are a clear no; everything else
    /// (5xx, an unreadable or unexpected 2xx body) leaves it unknown whether MSG91 sent the message.</summary>
    private static SmsFailureKind Classify(int status, string body)
    {
        if (status == 429) return SmsFailureKind.RateLimited;
        if (status is >= 200 and < 300)
            return ReportsError(body) ? SmsFailureKind.Rejected : SmsFailureKind.Ambiguous;
        return status is >= 400 and < 500 ? SmsFailureKind.Rejected : SmsFailureKind.Ambiguous;
    }

    private static bool ReportsError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("type", out var type)
                   && string.Equals(type.GetString(), "error", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // MSG91 answers 200 with { "type": "success" | "error", "message": "..." }.
    private static bool IsSuccessBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("type", out var type)
                   && string.Equals(type.GetString(), "success", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string MessageOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return Trim(message.GetString());
        }
        catch (JsonException) { }
        return Trim(body);
    }

    private static string Trim(string? s) => s is null ? "" : s.Length <= 200 ? s : s[..200];
}
