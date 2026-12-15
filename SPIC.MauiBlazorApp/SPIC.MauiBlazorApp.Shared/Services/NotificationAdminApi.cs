using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Client wrapper for the notification admin screen (<c>api/NotificationAdmin/...</c>; contracts in
/// SPIC.Core/DTOs/NotificationAdminDtos.cs). Same conventions as <see cref="MetricsApi"/>: a failure raises ONE
/// toast and returns null, enums travel as integers, <see cref="LastStatus"/> lets the page tell a 403
/// ("no access") from a failed call. Message actions are different: the server answers 400 / 404 / 409 with a
/// <see cref="NotificationAdminActionResult"/> whose text the administrator must read, so those come back as a
/// result (Success false, the server's message) and the same text is toasted. The plain key of a new or rotated
/// API client is only ever returned to the caller: this class never keeps, logs or URL-encodes it.
///
/// Registered with <c>services.AddScoped&lt;NotificationAdminApi&gt;()</c> in both hosts.
/// </summary>
public sealed class NotificationAdminApi
{
    private const string Root = "api/NotificationAdmin";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly ToastService _toast;

    public NotificationAdminApi(HttpClient http, ToastService toast)
    {
        _http = http;
        _toast = toast;
    }

    /// <summary>Status of the last call (null when it never reached the API).</summary>
    public HttpStatusCode? LastStatus { get; private set; }

    // ---------------------------------------------------------------- messages

    public Task<PageResult<NotificationAdminMessageRowDto>?> GetMessagesAsync(NotificationAdminQuery query, CancellationToken ct = default) =>
        GetAsync<PageResult<NotificationAdminMessageRowDto>>($"{Root}/messages{MessageQuery(query, paged: true)}", "the messages", ct);

    public Task<List<NotificationAdminCountDto>?> GetCountsAsync(NotificationAdminQuery query, CancellationToken ct = default) =>
        GetAsync<List<NotificationAdminCountDto>>($"{Root}/messages/counts{MessageQuery(query, paged: false)}", "the message totals", ct, quiet: true);

    public Task<List<string>?> GetModulesAsync(CancellationToken ct = default) =>
        GetAsync<List<string>>($"{Root}/messages/modules", "the module list", ct, quiet: true);

    public Task<NotificationAdminMessageDetailDto?> GetMessageAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<NotificationAdminMessageDetailDto>($"{Root}/messages/{id}", "this message", ct);

    /// <summary>Resend. For an Unknown row pass <paramref name="confirmDuplicate"/> true after the administrator confirmed it.</summary>
    public Task<NotificationAdminActionResult?> ResendAsync(Guid id, bool confirmDuplicate, CancellationToken ct = default) =>
        SendActionAsync($"{Root}/messages/{id}/resend", new NotificationAdminActionRequest { ConfirmDuplicate = confirmDuplicate }, "resend this message", ct);

    public Task<NotificationAdminActionResult?> MarkSentAsync(Guid id, CancellationToken ct = default) =>
        SendActionAsync($"{Root}/messages/{id}/mark-sent", null, "mark this message as sent", ct);

    public Task<NotificationAdminActionResult?> CancelAsync(Guid id, CancellationToken ct = default) =>
        SendActionAsync($"{Root}/messages/{id}/cancel", null, "cancel this message", ct);

    // ---------------------------------------------------------------- API clients

    public Task<List<NotificationAdminClientDto>?> GetClientsAsync(CancellationToken ct = default) =>
        GetAsync<List<NotificationAdminClientDto>>($"{Root}/clients", "the API clients", ct);

    /// <summary>The response carries the plain key: the caller keeps it in memory only.</summary>
    public Task<NotificationAdminClientKeyDto?> CreateClientAsync(NotificationAdminClientEditDto edit, CancellationToken ct = default) =>
        SendJsonAsync<NotificationAdminClientKeyDto>(HttpMethod.Post, $"{Root}/clients", edit, "create the API client", ct);

    public Task<NotificationAdminClientDto?> UpdateClientAsync(int id, NotificationAdminClientEditDto edit, CancellationToken ct = default) =>
        SendJsonAsync<NotificationAdminClientDto>(HttpMethod.Put, $"{Root}/clients/{id}", edit, "save the API client", ct);

    public Task<NotificationAdminClientDto?> SetClientActiveAsync(int id, bool active, CancellationToken ct = default) =>
        SendJsonAsync<NotificationAdminClientDto>(HttpMethod.Post, $"{Root}/clients/{id}/{(active ? "enable" : "disable")}", null,
            active ? "enable the API client" : "disable the API client", ct);

    /// <summary>The response carries the plain key: the caller keeps it in memory only.</summary>
    public Task<NotificationAdminClientKeyDto?> RotateClientKeyAsync(int id, CancellationToken ct = default) =>
        SendJsonAsync<NotificationAdminClientKeyDto>(HttpMethod.Post, $"{Root}/clients/{id}/rotate-key", null, "rotate the key", ct);

    /// <returns>True when the client was deleted.</returns>
    public async Task<bool> DeleteClientAsync(int id, CancellationToken ct = default) =>
        await SendJsonAsync<JsonElement?>(HttpMethod.Delete, $"{Root}/clients/{id}", null, "delete the API client", ct) is not null;

    // ---------------------------------------------------------------- devices

    public Task<PageResult<NotificationAdminDeviceDto>?> GetDevicesAsync(NotificationAdminDeviceQuery query, CancellationToken ct = default)
    {
        var url = $"{Root}/devices?page={Math.Max(1, query.Page)}&pageSize={query.PageSize}{Text("user", query.User)}";
        if (query.Platform is { } p) url += $"&platform={(int)p}";
        if (query.Active is { } a) url += $"&active={(a ? "true" : "false")}";
        return GetAsync<PageResult<NotificationAdminDeviceDto>>(url, "the devices", ct);
    }

    /// <returns>True when the device was deactivated.</returns>
    public async Task<bool> DeactivateDeviceAsync(int id, CancellationToken ct = default) =>
        await SendJsonAsync<JsonElement?>(HttpMethod.Post, $"{Root}/devices/{id}/deactivate", null, "deactivate the device", ct) is not null;

    // ---------------------------------------------------------------- health

    public Task<NotificationAdminHealthDto?> GetHealthAsync(CancellationToken ct = default) =>
        GetAsync<NotificationAdminHealthDto>($"{Root}/health", "the channel health", ct);

    // ---------------------------------------------------------------- plumbing

    private static string MessageQuery(NotificationAdminQuery q, bool paged)
    {
        var url = "?";
        if (paged) url += $"page={Math.Max(1, q.Page)}&pageSize={q.PageSize}";
        if (q.Status is { } s) url += $"&status={(int)s}";
        if (q.Channel is { } c) url += $"&channel={(int)c}";
        if (q.ClientId is { } client) url += $"&clientId={client}";
        if (q.FromUtc is { } from) url += $"&fromUtc={Uri.EscapeDataString(Iso(from))}";
        if (q.ToUtc is { } to) url += $"&toUtc={Uri.EscapeDataString(Iso(to))}";
        url += Text("sourceModule", q.SourceModule) + Text("recipient", q.Recipient);
        return url.Replace("?&", "?").TrimEnd('?');
    }

    private static string Iso(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture);

    private static string Text(string key, string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : $"&{key}={Uri.EscapeDataString(value.Trim())}";

    private async Task<T?> GetAsync<T>(string url, string what, CancellationToken ct, bool quiet = false) where T : class
    {
        try
        {
            var response = await _http.GetAsync(url, ct);
            LastStatus = response.StatusCode;

            if (!response.IsSuccessStatusCode)
            {
                if (!quiet) await ToastFailureAsync(response, $"load {what}");
                return null;
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            LastStatus = null;
            if (!quiet) ToastOffline($"load {what}");
            return null;
        }
    }

    private async Task<T?> SendJsonAsync<T>(HttpMethod method, string url, object? body, string what, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);

            var response = await _http.SendAsync(request, ct);
            LastStatus = response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                await ToastFailureAsync(response, what);
                return default;
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (OperationCanceledException)
        {
            return default;
        }
        catch (Exception)
        {
            LastStatus = null;
            ToastOffline(what);
            return default;
        }
    }

    /// <summary>
    /// A message action. 200 and the refusals (400 / 404 / 409) all carry a NotificationAdminActionResult: its
    /// message is toasted and the result returned, so the page can refresh the row. Null only when the call
    /// itself failed (offline, 401, 403, 5xx without that body).
    /// </summary>
    private async Task<NotificationAdminActionResult?> SendActionAsync(string url, object? body, string what, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);

            var response = await _http.SendAsync(request, ct);
            LastStatus = response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(ct);

            NotificationAdminActionResult? result = null;
            if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
            {
                try { result = JsonSerializer.Deserialize<NotificationAdminActionResult>(text, Json); }
                catch (JsonException) { /* falls back to the generic message below */ }
            }

            if (response.IsSuccessStatusCode)
            {
                result ??= new NotificationAdminActionResult { Success = true };
                if (!string.IsNullOrWhiteSpace(result.Message)) _toast.Success(result.Message);
                return result;
            }

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
                && result is not null && !string.IsNullOrWhiteSpace(result.Message))
            {
                result.Success = false;
                _toast.Error(result.Message);
                return result;
            }

            _toast.Error(FailureText(response.StatusCode, ExtractMessage(text), what));
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            LastStatus = null;
            ToastOffline(what);
            return null;
        }
    }

    private async Task ToastFailureAsync(HttpResponseMessage response, string what)
    {
        string? body = null;
        try { body = await response.Content.ReadAsStringAsync(); }
        catch (Exception) { /* generic text below */ }

        _toast.Error(FailureText(response.StatusCode, ExtractMessage(body), what));
    }

    private static string FailureText(HttpStatusCode status, string? message, string what)
    {
        if (!string.IsNullOrWhiteSpace(message)) return message!;

        return status switch
        {
            HttpStatusCode.Unauthorized => "Your session has expired. Please sign in again.",
            HttpStatusCode.Forbidden => $"You are not allowed to {what}.",
            HttpStatusCode.NotFound => "That record is no longer available.",
            _ => $"We could not {what}. Please try again."
        };
    }

    private void ToastOffline(string what) =>
        _toast.Error($"We could not {what}. Please check your connection and try again.");

    private static string? ExtractMessage(string? body)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{')) return null;

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

            foreach (var name in new[] { "message", "Message", "title", "detail" })
            {
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        catch (Exception)
        {
            // an unparsable body just falls back to the status-code message
        }

        return null;
    }
}
