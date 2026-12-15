using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;

namespace Spic.Infrastructure.Services.Sms;

/// <summary>
/// Sends the OTP through the shared APM SMS gateway (sms.apmtechnologies.in), the same relay already
/// used in production by other APM products (iLocate, Drone/GreenStar) - each with its own distinct
/// ApiKey. Confirmed from those products' own source (iLocate's NotificationClientService, Drone's
/// HomeController.SendOtp): the contract is `POST {BaseUrl}/api/Home/Registration?ApiKey=..&amp;PhoneNumber=..`
/// with no body; the gateway GENERATES the code itself and returns it as a bare JSON string in the
/// response. There is no parameter anywhere in that contract for supplying our own code - so unlike
/// Msg91SmsSender, this sender does not send the <paramref name="code"/> it is given; it reports back
/// whatever code the gateway actually used via SmsSendResult.ProviderGeneratedCode, and
/// FarmerAuthController re-hashes the already-created challenge row to match it.
///
/// The response body IS the OTP: it must never be logged, and this class never logs it. Only HTTP
/// status / exception type are logged, exactly like Msg91SmsSender's own discipline.
/// </summary>
public sealed class ApmGatewaySmsSender : ISmsSender
{
    public const string HttpClientName = "ApmGateway";
    private const string RegistrationPath = "/api/Home/Registration";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ApmGatewayOptions _options;
    private readonly ILogger<ApmGatewaySmsSender> _logger;

    public ApmGatewaySmsSender(IHttpClientFactory httpClientFactory, IOptions<SmsOptions> options, ILogger<ApmGatewaySmsSender> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value.ApmGateway;
        _logger = logger;
    }

    public string ProviderName => SmsOptions.ApmGatewayProvider;

    public bool DeliversRealSms => true;

    /// <summary>The gateway's registration endpoint cannot send free text.</summary>
    public Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default) =>
        Task.FromResult(SmsSendResult.Fail(SmsFailureKind.Refused, SmsSendResult.OtpOnlyError));

    /// <summary>The farmer's own code (<paramref name="code"/>) is ignored on purpose - the gateway
    /// does not accept one; see this class's doc comment. Kept as a parameter only to satisfy the
    /// shared ISmsSender contract every other provider actually uses it for.</summary>
    public async Task<SmsSendResult> SendOtpAsync(string phone, string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl) || string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _logger.LogError("ApmGateway is selected (Sms:Provider) but Sms:ApmGateway:BaseUrl or Sms:ApmGateway:ApiKey is empty.");
            return SmsSendResult.Fail(SmsFailureKind.NotConfigured, "SMS is not set up yet.");
        }

        var url = $"{_options.BaseUrl.TrimEnd('/')}{RegistrationPath}?ApiKey={Uri.EscapeDataString(_options.ApiKey)}&PhoneNumber={Uri.EscapeDataString(phone)}";

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.PostAsync(url, null, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                // Never log `body`: for this gateway the body IS the OTP.
                _logger.LogWarning("ApmGateway OTP send to {Phone} failed with HTTP {Status}", FarmerPhone.Mask(phone), (int)response.StatusCode);
                var status = (int)response.StatusCode;
                return SmsSendResult.Fail(status == 429 ? SmsFailureKind.RateLimited : status is >= 400 and < 500 ? SmsFailureKind.Rejected : SmsFailureKind.Ambiguous, "SMS could not be sent.");
            }

            var returnedCode = ParseCode(body);
            if (returnedCode is null)
            {
                _logger.LogWarning("ApmGateway OTP send to {Phone}: response was not a well-formed code.", FarmerPhone.Mask(phone));
                return SmsSendResult.Fail(SmsFailureKind.Ambiguous, "SMS could not be sent.");
            }

            return SmsSendResult.WithProviderCode(returnedCode);
        }
        catch (HttpRequestException ex) when (SmsConnectFailure.NothingWasSent(ex))
        {
            _logger.LogWarning("ApmGateway OTP send to {Phone} failed: {Error}, {Kind}", FarmerPhone.Mask(phone), ex.GetType().Name, SmsFailureKind.NotAttempted);
            return SmsSendResult.Fail(SmsFailureKind.NotAttempted, "SMS could not be sent.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _logger.LogWarning("ApmGateway OTP send to {Phone} failed: {Error}", FarmerPhone.Mask(phone), ex.GetType().Name);
            return SmsSendResult.Fail(SmsFailureKind.Ambiguous, "SMS could not be sent.");
        }
    }

    /// <summary>The gateway returns the OTP as a bare JSON-encoded string (e.g. "123456"); a plain,
    /// unquoted numeric body is accepted too, in case a given deployment skips JSON-encoding it.
    /// Only ever returns a value that passes the same well-formed-code check every other OTP in
    /// this module is validated against (FarmerOtpRules.IsWellFormedCode) - never a free-form string.</summary>
    private static string? ParseCode(string body)
    {
        var candidate = body;
        try
        {
            var parsed = JsonSerializer.Deserialize<string>(body);
            if (parsed is not null) candidate = parsed;
        }
        catch (JsonException)
        {
            // Not JSON - fall through and validate the raw body as-is below.
        }

        candidate = candidate?.Trim() ?? "";
        return FarmerOtpRules.IsWellFormedCode(candidate) ? candidate : null;
    }
}
