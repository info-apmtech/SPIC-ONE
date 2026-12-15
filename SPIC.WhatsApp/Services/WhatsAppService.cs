using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;

namespace SPIC.WhatsApp.Services;

/// <summary>
/// Sends text and template messages through the WhatsApp Cloud API
/// (POST {BaseUrl}/{ApiVersion}/{PhoneNumberId}/messages). The access token is only ever put in
/// the Authorization header of the outgoing request and is never logged.
/// </summary>
public sealed class WhatsAppService : IWhatsAppService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<WhatsAppOptions> _options;
    private readonly ILogger<WhatsAppService> _logger;

    public WhatsAppService(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<WhatsAppOptions> options,
        ILogger<WhatsAppService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Body))
            return Task.FromResult(WhatsAppMessageResponse.Fail("Message body is required."));

        var options = _options.CurrentValue;
        var to = NormalizePhoneNumber(request.To, options.DefaultCountryCode);
        if (to == null)
            return Task.FromResult(WhatsAppMessageResponse.Fail("Recipient phone number is invalid."));

        var guardError = ValidateOutboundEnvironmentAndRecipient(options, to);
        if (guardError != null)
            return Task.FromResult(WhatsAppMessageResponse.Fail(guardError));

        var payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = to,
            ["type"] = "text",
            ["text"] = new Dictionary<string, object?> { ["preview_url"] = request.PreviewUrl, ["body"] = request.Body }
        };
        return PostAsync(payload, "text", cancellationToken);
    }

    public Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.TemplateName))
            return Task.FromResult(WhatsAppMessageResponse.Fail("Template name is required."));

        var options = _options.CurrentValue;
        var to = NormalizePhoneNumber(request.To, options.DefaultCountryCode);
        if (to == null)
            return Task.FromResult(WhatsAppMessageResponse.Fail("Recipient phone number is invalid."));

        var guardError = ValidateOutboundEnvironmentAndRecipient(options, to);
        if (guardError != null)
            return Task.FromResult(WhatsAppMessageResponse.Fail(guardError));

        var template = new Dictionary<string, object?>
        {
            ["name"] = request.TemplateName,
            ["language"] = new Dictionary<string, object?> { ["code"] = string.IsNullOrWhiteSpace(request.LanguageCode) ? "en" : request.LanguageCode }
        };
        if (request.BodyParameters is { Count: > 0 })
        {
            template["components"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "body",
                    ["parameters"] = request.BodyParameters
                        .Select(p => new Dictionary<string, object?> { ["type"] = "text", ["text"] = p ?? "" })
                        .ToList()
                }
            };
        }

        var payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["to"] = to,
            ["type"] = "template",
            ["template"] = template
        };
        return PostAsync(payload, "template", cancellationToken);
    }

    /// <summary>
    /// Digits only, international format without "+": strips spaces, dashes and a leading 00;
    /// a 10 digit national number gets the default country code. Returns null when not 8-15 digits.
    /// </summary>
    public static string? NormalizePhoneNumber(string? raw, string? defaultCountryCode)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00")) digits = digits.Substring(2);
        var cc = new string((defaultCountryCode ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length == 10 && cc.Length > 0) digits = cc + digits;
        return digits.Length is >= 8 and <= 15 ? digits : null;
    }

    private string? ValidateOutboundEnvironmentAndRecipient(WhatsAppOptions options, string normalizedTo)
    {
        if (string.IsNullOrWhiteSpace(options.EnvironmentName))
            return null;

        if (string.Equals(options.EnvironmentName, "Production", StringComparison.OrdinalIgnoreCase))
        {
            if (options.AllowSendingInNonProduction)
                _logger.LogWarning("WhatsApp:AllowSendingInNonProduction is ignored in Production.");
            return null;
        }

        if (!options.AllowSendingInNonProduction)
        {
            _logger.LogWarning("WhatsApp outbound send blocked in {Environment}: AllowSendingInNonProduction is false.", options.EnvironmentName);
            return $"Outbound WhatsApp sending is disabled in {options.EnvironmentName}.";
        }

        var allowed = options.AllowedTestRecipients
            .Select(r => NormalizePhoneNumber(r, options.DefaultCountryCode))
            .Where(r => r != null)
            .ToHashSet(StringComparer.Ordinal);

        if (allowed.Count == 0 || !allowed.Contains(normalizedTo))
        {
            _logger.LogWarning("WhatsApp outbound send blocked in {Environment}: recipient is not in AllowedTestRecipients.", options.EnvironmentName);
            return $"Recipient is not in AllowedTestRecipients for {options.EnvironmentName}.";
        }

        return null;
    }

    private async Task<WhatsAppMessageResponse> PostAsync(object payload, string kind, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (!options.CanSend)
        {
            _logger.LogError("WhatsApp send skipped: AccessToken, PhoneNumberId or ApiVersion is not configured.");
            return WhatsAppMessageResponse.Fail("WhatsApp is not configured (AccessToken, PhoneNumberId and ApiVersion are required).");
        }

        var url = $"{options.BaseUrl.TrimEnd('/')}/{options.ApiVersion.Trim('/')}/{options.PhoneNumberId}/messages";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);

            var client = _httpClientFactory.CreateClient(WhatsAppOptions.HttpClientName);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                var id = TryReadMessageId(body);
                _logger.LogInformation("WhatsApp {Kind} message accepted by Meta (HTTP {Status}, id {MessageId}).", kind, status, id);
                return WhatsAppMessageResponse.Ok(id, status);
            }

            var (message, code, trace) = TryReadError(body);
            _logger.LogWarning(
                "WhatsApp {Kind} message rejected by Meta (HTTP {Status}, code {ErrorCode}, trace {TraceId}): {ErrorMessage}",
                kind, status, code, trace, message);
            return WhatsAppMessageResponse.Fail(message ?? $"WhatsApp API returned HTTP {status}.", status, code, trace);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient timeout (not a caller cancellation).
            _logger.LogError("WhatsApp {Kind} request timed out.", kind);
            return WhatsAppMessageResponse.Fail("The WhatsApp API request timed out.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "WhatsApp {Kind} request failed to reach the WhatsApp API.", kind);
            // Same rule as Spic.Infrastructure/Services/Sms/SmsConnectFailure.cs: keep the two in step.
            // Only a refused connection proves nothing was sent; any other ConnectionError may have failed after bytes were written.
            return new WhatsAppMessageResponse { Success = false, ErrorMessage = "Could not reach the WhatsApp API.", NotAttempted = NothingWasSent(ex) };
        }
    }

    private static bool NothingWasSent(HttpRequestException ex)
    {
        if (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError) return true;
        if (ex.HttpRequestError != HttpRequestError.ConnectionError) return false;
        for (Exception? e = ex.InnerException; e is not null; e = e.InnerException)
            if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }) return true;
        return false;
    }

    private static string? TryReadMessageId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("messages", out var messages)
                && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0
                && messages[0].TryGetProperty("id", out var id))
                return id.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    private static (string? Message, int? Code, string? Trace) TryReadError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var message = err.TryGetProperty("message", out var m) ? m.GetString() : null;
                int? code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
                var trace = err.TryGetProperty("fbtrace_id", out var t) ? t.GetString() : null;
                return (message, code, trace);
            }
        }
        catch (JsonException) { }
        return (null, null, null);
    }
}
