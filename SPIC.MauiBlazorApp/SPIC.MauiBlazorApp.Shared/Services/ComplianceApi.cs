using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// The only HTTP surface of the Compliance module (api/Compliance; controllers in
/// SpicAPI/Controllers/Compliance, contracts in SPIC.Core/DTOs/ComplianceDtos.cs). One method per route.
/// Every call is defensive (ApiClientBase): a failure raises ONE toast with the server's message and
/// returns null / false, so pages never catch. Registered with AddScoped in both hosts.
/// The server enforces every rule; the page-permission helpers below only decide what to show.
/// </summary>
public sealed class ComplianceApi : ApiClientBase, IDisposable
{
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public const int MaxFilesPerUpload = 5;
    public const string Accept = ".pdf,.jpg,.jpeg,.png,.webp,.doc,.docx";

    private CmpMeDto? _me;

    public ComplianceApi(HttpClient http, LoginState login, ToastService toast) : base(http, login, toast, "api/Compliance")
    {
        // A scope can outlive one login (MAUI keeps one scope per app session), so drop the cached
        // "me" when the signed-in user changes (same pattern as PublicityApi).
        Login.OnChange += OnLoginChanged;
    }

    private void OnLoginChanged() => _me = null;

    public void Dispose() => Login.OnChange -= OnLoginChanged;

    // ---- load errors (fix round 1) ----

    public const string ForbiddenText = "You do not have permission to do this.";
    public const string ConnectionText = "Please check your connection and try again.";

    /// <summary>
    /// Why the most recent failed load (any Get* method here) returned null: the server's message when it sent
    /// one, <see cref="ForbiddenText"/> for a 403, <see cref="ConnectionText"/> only when the server could not
    /// be reached. Set on failure only, so a page reads it right after its own call came back null.
    /// Actions (save, submit, upload, approve, ...) also set it: cleared when they start, the server's
    /// {message} (or the toast text) when they fail.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Hides ApiClientBase.GetAsync for every Get* method in this class: same contract (one toast, null on
    /// failure), plus <see cref="LastError"/>. ApiClientBase itself is shared and stays unchanged.
    /// </summary>
    private new async Task<T?> GetAsync<T>(string relative, string what, CancellationToken ct = default) where T : class
    {
        try
        {
            var response = await Http.GetAsync(Url(relative), ct);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<T>(Json, ct);

            // AuthHttpMessageHandler turns refused / dropped connections into a synthetic 503 whose body is the raw
            // exception text: treat every 503 as "could not reach the server".
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                LastError = ConnectionText;
                Toast.Error($"We could not load {what}. {ConnectionText}");
                return null;
            }
            var message = await ReadServerMessageAsync(response);
            LastError = !string.IsNullOrWhiteSpace(message) ? message : response.StatusCode switch
            {
                HttpStatusCode.Forbidden => ForbiddenText,
                HttpStatusCode.Unauthorized => "Your session has expired. Please sign in again.",
                HttpStatusCode.NotFound => "That record is no longer available.",
                _ => $"We could not load {what}. Please try again."
            };
            Toast.Error(LastError);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            LastError = ConnectionText;
            Toast.Error($"We could not load {what}. {ConnectionText}");
            return null;
        }
    }

    /// <summary>
    /// Raised after any action (submit, approve, reject, mark read, ...) succeeded, so listeners such as
    /// <see cref="ComplianceNotificationState"/> can refresh without every page having to call them.
    /// </summary>
    public event Action? Changed;

    // ---- action errors (Task 7) ----
    // Same contract and the same toast texts as ApiClientBase.SendAsync / UploadAsync, plus LastError, so a page
    // can repeat the server's reason inline (e.g. "saved as a draft, not submitted: <reason>").

    private new async Task<T?> SendAsync<T>(HttpMethod method, string relative, object? body, string what, CancellationToken ct = default) where T : class
    {
        LastError = null;
        T? result;
        try
        {
            using var request = new HttpRequestMessage(method, Url(relative));
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
            var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                await ActionFailedAsync(response, what);
                return null;
            }
            result = await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception) { ActionOffline(what); return null; }

        // Outside the try: a listener's error must never turn a successful action into a reported failure.
        try { Changed?.Invoke(); } catch { /* listeners refresh themselves; ignore their failures here */ }
        return result;
    }

    private new async Task<bool> SendAsync(HttpMethod method, string relative, object? body, string what, CancellationToken ct = default) =>
        await SendAsync<object>(method, relative, body, what, ct) is not null;

    private async Task<T?> UploadWithReasonAsync<T>(string relative, string field, IReadOnlyList<IBrowserFile> files, long maxBytes, string what) where T : class
    {
        LastError = null;
        using var content = new MultipartFormDataContent();
        var streams = new List<Stream>();
        try
        {
            foreach (var file in files)
            {
                var stream = file.OpenReadStream(maxBytes);
                streams.Add(stream);
                var part = new StreamContent(stream);
                if (!string.IsNullOrWhiteSpace(file.ContentType) && System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out var mediaType))
                    part.Headers.ContentType = mediaType;
                content.Add(part, field, file.Name);
            }
            var response = await Http.PostAsync(Url(relative), content);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>(Json);
            await ActionFailedAsync(response, what);
            return null;
        }
        catch (Exception) { ActionOffline(what); return null; }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    private async Task ActionFailedAsync(HttpResponseMessage response, string what)
    {
        var message = await ReadServerMessageAsync(response);
        LastError = !string.IsNullOrWhiteSpace(message) ? message! : response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Your session has expired. Please sign in again.",
            HttpStatusCode.Forbidden => $"You are not allowed to {what}.",
            HttpStatusCode.NotFound => "That record is no longer available.",
            HttpStatusCode.ServiceUnavailable => "API server is currently unavailable. Please ensure the backend is running.",
            _ => $"We could not {what}. Please try again."
        };
        Toast.Error(LastError);
    }

    private void ActionOffline(string what)
    {
        LastError = $"We could not {what}. Please check your connection and try again.";
        Toast.Error(LastError);
    }

    private static async Task<string?> ReadServerMessageAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith("{")) return null;
            using var document = JsonDocument.Parse(body);
            foreach (var name in new[] { "message", "Message", "detail" })
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } text)
                    return text;
        }
        catch (Exception) { }
        return null;
    }

    // ---- page permissions (mirror of the server's page checks; Admin / SuperAdmin pass inside Can) ----

    public bool Can(PagePermission page, string action) => Login.Can(page, action);
    public bool CanView(PagePermission page) => Can(page, "View");
    public bool CanEntry(PagePermission page) => Can(page, "Entry");
    public bool CanUpdate(PagePermission page) => Can(page, "Update");
    public bool CanDelete(PagePermission page) => Can(page, "Delete");

    // ================================================================ setup (ComplianceSetupController)

    /// <summary>Role master options for document type role mapping.</summary>
    public Task<List<CmpLookupDto>?> GetDocumentTypeRolesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("document-types/roles", "the document type roles", ct);

    public Task<List<CmpDocumentTypeDto>?> GetDocumentTypesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpDocumentTypeDto>>("document-types", "the document types", ct);

    /// <summary>Active types with their field rules (dropdown source for any Compliance user).</summary>
    public Task<List<CmpDocumentTypeDto>?> GetActiveDocumentTypesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpDocumentTypeDto>>("document-types/active", "the document types", ct);

    public Task<List<CmpDocumentTypeDto>?> GetSelectableDocumentTypesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpDocumentTypeDto>>("document-types/selectable", "the permitted document types", ct);

    public Task<CmpDocumentTypeDto?> GetDocumentTypeAsync(int id) =>
        GetAsync<CmpDocumentTypeDto>($"document-types/{id}", "the document type");

    /// <summary>POST document-types when <paramref name="id"/> is null, otherwise PUT document-types/{id}.
    /// On update the approval flags in <paramref name="dto"/> are saved too, so send the current ones.</summary>
    public Task<CmpDocumentTypeDto?> SaveDocumentTypeAsync(int? id, CmpDocumentTypeSaveDto dto) => id is > 0
        ? SendAsync<CmpDocumentTypeDto>(HttpMethod.Put, $"document-types/{id}", dto, "save the document type")
        : SendAsync<CmpDocumentTypeDto>(HttpMethod.Post, "document-types", dto, "save the document type");

    public Task<bool> SetDocumentTypeStatusAsync(int id, bool isActive) =>
        SendAsync(HttpMethod.Patch, $"document-types/{id}/status", new CmpStatusDto { IsActive = isActive }, "change the status");

    /// <summary>Refused (toast with the server's reason) once certificates use the type.</summary>
    public Task<bool> DeleteDocumentTypeAsync(int id) =>
        SendAsync(HttpMethod.Delete, $"document-types/{id}", null, "delete the document type");

    public Task<List<CmpEmployeeDto>?> GetEmployeeOptionsAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpEmployeeDto>>("lookups/employees", "the employees", ct);

    public Task<List<CmpLookupDto>?> GetFertilizersAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("lookups/fertilizers", "the fertilizers", ct);

    public Task<List<CmpSpecialtyDto>?> GetSpecialtiesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpSpecialtyDto>>("specialties", "the specialties", ct);

    public Task<List<CmpSpecialtyDto>?> GetActiveSpecialtiesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpSpecialtyDto>>("specialties/active", "the specialties", ct);

    /// <summary>POST specialties when <paramref name="id"/> is null, otherwise PUT specialties/{id}.</summary>
    public Task<CmpSpecialtyDto?> SaveSpecialtyAsync(int? id, CmpSpecialtyDto dto) => id is > 0
        ? SendAsync<CmpSpecialtyDto>(HttpMethod.Put, $"specialties/{id}", dto, "save the specialty")
        : SendAsync<CmpSpecialtyDto>(HttpMethod.Post, "specialties", dto, "save the specialty");

    public Task<CmpSpecialtyDto?> SetSpecialtyStatusAsync(int id, bool isActive) =>
        SendAsync<CmpSpecialtyDto>(HttpMethod.Patch, $"specialties/{id}/status", new CmpStatusDto { IsActive = isActive }, "change the status");

    public Task<List<CmpConfigRowDto>?> GetConfigurationAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpConfigRowDto>>("configuration", "the configuration", ct);

    /// <summary>Saves the approval flags and reminder days of one type (IsActive is ignored by this route).</summary>
    public Task<CmpConfigRowDto?> UpdateConfigurationAsync(int id, CmpConfigRowDto row) =>
        SendAsync<CmpConfigRowDto>(HttpMethod.Put, $"configuration/{id}", row, "save the configuration");

    public Task<CmpSettingsDto?> GetSettingsAsync(CancellationToken ct = default) =>
        GetAsync<CmpSettingsDto>("settings", "the approval settings", ct);

    public Task<CmpSettingsDto?> SaveSettingsAsync(CmpSettingsDto dto) =>
        SendAsync<CmpSettingsDto>(HttpMethod.Put, "settings", dto, "save the approval settings");

    public Task<List<CmpLookupDto>?> GetDesignationsAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("lookups/designations", "the designations", ct);

    public Task<List<CmpLookupDto>?> GetStatesAsync(CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("lookups/states", "the states", ct);

    /// <summary>Extra = the region's StateId.</summary>
    public Task<List<CmpLookupDto>?> GetRegionsAsync(int? stateId, CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("lookups/regions" + Query(("stateId", stateId)), "the regions", ct);

    /// <summary>Extra = the HQ's RegionId.</summary>
    public Task<List<CmpLookupDto>?> GetHeadquartersAsync(int? regionId, CancellationToken ct = default) =>
        GetAsync<List<CmpLookupDto>>("lookups/headquarters" + Query(("regionId", regionId)), "the headquarters", ct);

    /// <summary>Active dealers with a dealer or GreenStar code, top 30.</summary>
    public Task<List<CmpDealerLookupDto>?> GetDealersAsync(int? stateId, int? regionId, int? hqId, string? q, CancellationToken ct = default) =>
        GetAsync<List<CmpDealerLookupDto>>("lookups/dealers" + Query(("stateId", stateId), ("regionId", regionId), ("hqId", hqId), ("q", q)),
            "the dealers", ct);

    /// <summary>Who am I in Compliance (admin, watcher, stages, page rights). Cached until the login changes.</summary>
    public async Task<CmpMeDto?> GetMeAsync(bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && _me is not null) return _me;
        var me = await GetAsync<CmpMeDto>("me", "your Compliance access", ct);
        if (me is not null) _me = me;
        return me;
    }

    // ================================================================ certificates (ComplianceCertificatesController)

    public Task<CmpPaged<CmpCertificateRowDto>?> GetCertificatesAsync(CmpCertificateQuery query, CancellationToken ct = default) =>
        GetAsync<CmpPaged<CmpCertificateRowDto>>("certificates" + Query(
            ("typeId", query.TypeId), ("stateId", query.StateId), ("status", (int?)query.Status), ("validity", (int?)query.Validity),
            ("currentOnly", query.CurrentOnly ? "true" : null), ("mine", query.Mine ? "true" : null),
            ("pending", query.PendingOnly ? "true" : null),
            ("page", query.Page), ("pageSize", query.PageSize)), "the certificates", ct);

    public Task<CmpCertificateDetailDto?> GetCertificateAsync(int id, CancellationToken ct = default) =>
        GetAsync<CmpCertificateDetailDto>($"certificates/{id}", "the certificate", ct);

    /// <summary>Creates a draft; Submit=true submits in the same call unless the type requires a file.</summary>
    public Task<CmpCertificateDetailDto?> CreateCertificateAsync(CmpCertificateSaveDto dto) =>
        SendAsync<CmpCertificateDetailDto>(HttpMethod.Post, "certificates", dto, "save the certificate");

    /// <summary>Edits a Draft / Rejected certificate; Submit=true (re)submits it.</summary>
    public Task<CmpCertificateDetailDto?> UpdateCertificateAsync(int id, CmpCertificateSaveDto dto) =>
        SendAsync<CmpCertificateDetailDto>(HttpMethod.Put, $"certificates/{id}", dto, "save the certificate");

    public Task<CmpCertificateDetailDto?> SubmitCertificateAsync(int id) =>
        SendAsync<CmpCertificateDetailDto>(HttpMethod.Post, $"certificates/{id}/submit", null, "submit the certificate");

    /// <summary>Deletes the caller's own Draft (and its files).</summary>
    public Task<bool> DeleteCertificateAsync(int id) =>
        SendAsync(HttpMethod.Delete, $"certificates/{id}", null, "delete the draft");

    /// <summary>Starts a renewal; returns the new Draft version's id.</summary>
    public Task<CmpIdDto?> RenewCertificateAsync(int id) =>
        SendAsync<CmpIdDto>(HttpMethod.Post, $"certificates/{id}/renew", null, "start the renewal");

    /// <summary>Multipart upload (field "files"), 10 MB per file, pdf/jpg/jpeg/png/webp/doc/docx.</summary>
    public Task<List<CmpFileDto>?> UploadFilesAsync(int certificateId, IReadOnlyList<IBrowserFile> files) =>
        UploadWithReasonAsync<List<CmpFileDto>>($"certificates/{certificateId}/files", "files", files, MaxFileBytes, "upload the file");

    public Task<bool> DeleteFileAsync(int certificateId, int fileId) =>
        SendAsync(HttpMethod.Delete, $"certificates/{certificateId}/files/{fileId}", null, "remove the file");

    /// <summary>
    /// Absolute URL of GET certificates/files/{fileId} with ?access_token= so an &lt;a target="_blank"&gt;,
    /// &lt;img&gt; or &lt;iframe&gt; can open it (the API accepts the token in the query for this path only).
    /// PDFs and images open inline unless <paramref name="download"/> is true.
    /// </summary>
    public string FileUrl(int fileId, bool download = false)
    {
        var baseUrl = Http.BaseAddress?.ToString().TrimEnd('/') ?? "";
        var parts = new List<string>();
        var token = Login.Token;
        if (!string.IsNullOrEmpty(token))
            parts.Add("access_token=" + Uri.EscapeDataString(token.StartsWith("Bearer ") ? token["Bearer ".Length..] : token));
        if (download) parts.Add("download=true");
        return $"{baseUrl}/{Url($"certificates/files/{fileId}")}" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
    }

    /// <summary>Streams a file through the authenticated HttpClient (for hosts that cannot open a URL,
    /// e.g. saving through FileDownloadService on the phone). Null (and a toast) on failure.</summary>
    public async Task<CmpFileContent?> DownloadFileAsync(int fileId, CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(Url($"certificates/files/{fileId}?download=true"), ct);
            if (!response.IsSuccessStatusCode)
            {
                Toast.Error(response.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "That file is no longer available."
                    : "We could not download the file. Please try again.");
                return null;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var name = response.Content.Headers.ContentDisposition?.FileNameStar
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? $"file-{fileId}";
            var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            return new CmpFileContent(name, type, bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            Toast.Error("We could not download the file. Please check your connection and try again.");
            return null;
        }
    }

    // ================================================================ approvals (ComplianceApprovalsController)

    /// <summary>Queue of one stage the caller holds. Bucket: pending (default), approved or rejected (by me).</summary>
    public Task<CmpPaged<CmpCertificateRowDto>?> GetApprovalsAsync(ComplianceStage stage, string bucket = "pending", int page = 1, int pageSize = 10,
        CancellationToken ct = default) =>
        GetAsync<CmpPaged<CmpCertificateRowDto>>("approvals" + Query(("stage", (int)stage), ("bucket", bucket), ("page", page), ("pageSize", pageSize)),
            "the approvals", ct);

    public Task<CmpApprovalCountsDto?> GetApprovalCountsAsync(CancellationToken ct = default) =>
        GetAsync<CmpApprovalCountsDto>("approvals/counts", "the approval counts", ct);

    public Task<CmpCertificateDetailDto?> ApproveAsync(int id, CmpApproveDto dto) =>
        SendAsync<CmpCertificateDetailDto>(HttpMethod.Post, $"approvals/{id}/approve", dto, "approve the certificate");

    /// <summary>Comments are required.</summary>
    public Task<CmpCertificateDetailDto?> RejectAsync(int id, CmpRejectDto dto) =>
        SendAsync<CmpCertificateDetailDto>(HttpMethod.Post, $"approvals/{id}/reject", dto, "reject the certificate");

    // ================================================================ notifications, dashboard, reports (ComplianceInsightsController)

    public Task<CmpPaged<CmpNotificationDto>?> GetNotificationsAsync(bool unreadOnly = false, int page = 1, int pageSize = 10, CancellationToken ct = default) =>
        GetAsync<CmpPaged<CmpNotificationDto>>("notifications" + Query(("unreadOnly", unreadOnly ? "true" : null), ("page", page), ("pageSize", pageSize)),
            "the notifications", ct);

    public Task<CmpUnreadCountDto?> GetUnreadCountAsync(CancellationToken ct = default) =>
        GetAsync<CmpUnreadCountDto>("notifications/unread-count", "the unread count", ct);

    /// <summary>
    /// The unread count for the header bell: silent (no toast, LastError untouched) and null on any failure,
    /// so a background refresh can never disturb the page the user is on.
    /// </summary>
    public async Task<int?> TryGetUnreadCountAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(Url("notifications/unread-count"), ct);
            if (!response.IsSuccessStatusCode) return null;
            var dto = await response.Content.ReadFromJsonAsync<CmpUnreadCountDto>(Json, ct);
            return dto?.Count;
        }
        catch (Exception) { return null; }
    }

    public Task<CmpNotificationDto?> MarkNotificationReadAsync(int id) =>
        SendAsync<CmpNotificationDto>(HttpMethod.Post, $"notifications/{id}/read", null, "mark the notification as read");

    public Task<CmpMarkedReadDto?> MarkAllNotificationsReadAsync() =>
        SendAsync<CmpMarkedReadDto>(HttpMethod.Post, "notifications/read-all", null, "mark the notifications as read");

    /// <summary>View: "management", "approver", "creator" or null for the caller's default.</summary>
    public Task<CmpDashboardDto?> GetDashboardAsync(string? view = null, int? stateId = null, int? typeId = null, ComplianceValidity? validity = null,
        CancellationToken ct = default) =>
        GetAsync<CmpDashboardDto>("dashboard" + Query(("view", view), ("stateId", stateId), ("typeId", typeId), ("validity", (int?)validity)),
            "the dashboard", ct);

    /// <summary>Versions: "latest" (default) or "all".</summary>
    public Task<CmpReportDto<CmpReportRowDto>?> GetRegisterReportAsync(CmpReportFilter filter, string? versions = null, CancellationToken ct = default) =>
        GetAsync<CmpReportDto<CmpReportRowDto>>("reports/register" + ReportQuery(filter, ("versions", versions)), "the certificate register", ct);

    /// <summary>Window: "30" (default), "60", "90" or "expired".</summary>
    public Task<CmpReportDto<CmpReportRowDto>?> GetExpiryReportAsync(CmpReportFilter filter, string? window = null, CancellationToken ct = default) =>
        GetAsync<CmpReportDto<CmpReportRowDto>>("reports/expiry" + ReportQuery(filter, ("window", window)), "the expiry report", ct);

    public Task<CmpReportDto<CmpTurnaroundRowDto>?> GetTurnaroundReportAsync(CmpReportFilter filter, CancellationToken ct = default) =>
        GetAsync<CmpReportDto<CmpTurnaroundRowDto>>("reports/turnaround" + ReportQuery(filter), "the turnaround report", ct);

    public Task<CmpReportDto<CmpRenewalRowDto>?> GetRenewalsReportAsync(CmpReportFilter filter, CancellationToken ct = default) =>
        GetAsync<CmpReportDto<CmpRenewalRowDto>>("reports/renewals" + ReportQuery(filter), "the renewal history", ct);

    // ---- query strings ------------------------------------------------------------------------

    private static string ReportQuery(CmpReportFilter f, params (string Key, object? Value)[] extra)
    {
        var pairs = new List<(string, object?)>
        {
            ("dateFrom", f.DateFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("dateTo", f.DateTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("dateBasis", f.DateBasis), ("stateId", f.StateId), ("typeId", f.TypeId),
            ("status", (int?)f.Status), ("validity", (int?)f.Validity), ("createdBy", f.CreatedBy)
        };
        pairs.AddRange(extra);
        return Query(pairs.ToArray());
    }

    /// <summary>"?a=1&amp;b=x" from the non-empty pairs ("" when none).</summary>
    private static string Query(params (string Key, object? Value)[] pairs)
    {
        var parts = pairs
            .Where(p => p.Value is not null && !(p.Value is string s && string.IsNullOrWhiteSpace(s)))
            .Select(p => $"{p.Key}={Uri.EscapeDataString(Convert.ToString(p.Value, CultureInfo.InvariantCulture)!.Trim())}")
            .ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }
}

/// <summary>Filters of GET certificates (all optional). PageSize defaults to 10 on the server, max 100.</summary>
public sealed class CmpCertificateQuery
{
    public int? TypeId { get; set; }
    public int? StateId { get; set; }
    public ComplianceStatus? Status { get; set; }
    public ComplianceValidity? Validity { get; set; }
    public bool CurrentOnly { get; set; }
    public bool Mine { get; set; }
    /// <summary>Pending at any stage (PendingState, PendingCentral or PendingGovernment).</summary>
    public bool PendingOnly { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 10;
}

/// <summary>A downloaded certificate file.</summary>
public sealed record CmpFileContent(string FileName, string ContentType, byte[] Bytes);

/// <summary>
/// Labels and pill tones shared by every Compliance page. Tones map to <c>.cmp-pill--{tone}</c> in
/// Compliance.css: valid, expiring, expired, pending, approved, rejected, draft, active, inactive, neutral.
/// Pages pick a pill with <c>&lt;CmpStatusPill Status="..." /&gt;</c> (Components/Compliance).
/// </summary>
public static class CmpText
{
    /// <summary>The fields in the order the forms and the field checklist show them.</summary>
    public static readonly IReadOnlyList<ComplianceFieldKey> FieldOrder = new[]
    {
        ComplianceFieldKey.State, ComplianceFieldKey.Region, ComplianceFieldKey.HQ, ComplianceFieldKey.Entity, ComplianceFieldKey.DealerId,
        ComplianceFieldKey.Specialty, ComplianceFieldKey.Fertilizer, ComplianceFieldKey.DateOfIssue,ComplianceFieldKey.DateOfExpiry,
        ComplianceFieldKey.ReminderDays, ComplianceFieldKey.UploadDoc, ComplianceFieldKey.Remarks
    };

    public static string Field(ComplianceFieldKey k) => k switch
    {
        ComplianceFieldKey.State => "State",
        ComplianceFieldKey.Region => "Region",
        ComplianceFieldKey.HQ => "HQ",
        ComplianceFieldKey.Entity => "Entity",
        ComplianceFieldKey.DealerId => "DealerId",
        ComplianceFieldKey.Specialty => "Specialty",
        ComplianceFieldKey.DateOfIssue => "Date of Issue",
        ComplianceFieldKey.DateOfExpiry => "Date of Expiry",
        ComplianceFieldKey.ReminderDays => "Reminder Days",
        ComplianceFieldKey.UploadDoc => "Upload Doc",
        ComplianceFieldKey.Remarks => "Remarks",
        _ => k.ToString()
    };

    public static string Company(ComplianceEntityCompany c) => c switch
    {
        ComplianceEntityCompany.Spic => "SPIC",
        _ => c.ToString()
    };

    /// <summary>Short label for chips in lists.</summary>
    public static string FieldShort(ComplianceFieldKey k) => k switch
    {
        ComplianceFieldKey.Entity => "Entity",
        ComplianceFieldKey.DateOfIssue => "Issue",
        ComplianceFieldKey.DateOfExpiry => "Expiry",
        ComplianceFieldKey.ReminderDays => "Reminder",
        ComplianceFieldKey.UploadDoc => "Upload",
        _ => Field(k)
    };

    public static string Stage(ComplianceStage s) => s switch
    {
        ComplianceStage.State => "State",
        ComplianceStage.Central => "Central",
        ComplianceStage.Government => "Government",
        _ => s.ToString()
    };

    public static string Status(ComplianceStatus s) => s switch
    {
        ComplianceStatus.Draft => "Draft",
        ComplianceStatus.PendingState => "Pending State",
        ComplianceStatus.PendingCentral => "Pending Central",
        ComplianceStatus.PendingGovernment => "Pending Government",
        ComplianceStatus.Approved => "Approved",
        ComplianceStatus.Rejected => "Rejected",
        _ => s.ToString()
    };

    public static string StatusTone(ComplianceStatus s) => s switch
    {
        ComplianceStatus.Draft => "draft",
        ComplianceStatus.Approved => "approved",
        ComplianceStatus.Rejected => "rejected",
        _ => "pending"
    };

    public static string Validity(ComplianceValidity v) => v switch
    {
        ComplianceValidity.Valid => "Valid",
        ComplianceValidity.ExpiringSoon => "Expiring soon",
        ComplianceValidity.Expired => "Expired",
        _ => "-"
    };

    public static string ValidityTone(ComplianceValidity v) => v switch
    {
        ComplianceValidity.Valid => "valid",
        ComplianceValidity.ExpiringSoon => "expiring",
        ComplianceValidity.Expired => "expired",
        _ => "neutral"
    };

    public static string History(ComplianceHistoryAction a) => a switch
    {
        ComplianceHistoryAction.RenewalStarted => "Renewal started",
        ComplianceHistoryAction.FileAdded => "File added",
        ComplianceHistoryAction.FileRemoved => "File removed",
        _ => a.ToString()
    };

    /// <summary>Dates arrive as server-local values (dates of issue / expiry at midnight).</summary>
    public static string Date(DateTime? d) => d is null ? "-" : d.Value.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
    public static string DateAndTime(DateTime? d) => d is null ? "-" : IndiaTime(d.Value).ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture);
    public static string Days(int? days) => days is null ? "-" : days == 1 ? "1 day" : $"{days} days";
    public static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    // ---- Task 7 ----

    /// <summary>Status as the record cards say it: "Pending State Approval", "Approved", ...</summary>
    public static string StatusLong(ComplianceStatus s) => s switch
    {
        ComplianceStatus.PendingState => "Pending State Approval",
        ComplianceStatus.PendingCentral => "Pending Central Approval",
        ComplianceStatus.PendingGovernment => "Pending Government Approval",
        _ => Status(s)
    };

    /// <summary>"State Approval" / "Central Approval" / "Government Approval" (approval screen titles).</summary>
    public static string StageTitle(ComplianceStage s) => $"{Stage(s)} Approval";

    /// <summary>dd-MM-yyyy (record cards, approval screens, renewal banner).</summary>
    public static string DateDash(DateTime? d) => d is null ? "-" : d.Value.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

    /// <summary>Upper-case extension for "PDF · 2.4 MB".</summary>
    public static string FileType(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.');
        return ext.Length == 0 ? "FILE" : ext.ToUpperInvariant();
    }

    public static bool IsPreviewable(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".pdf" or ".jpg" or ".jpeg" or ".png" or ".webp";

    public static bool IsImage(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

    /// <summary>Today's date in India (UTC+5:30), the same "today" the server uses for validity.</summary>
    public static DateTime IndiaToday => DateTime.UtcNow.AddHours(5.5).Date;

    // ---- Task 8 ----

    /// <summary>
    /// A server time as India wall-clock time. A UTC instant (sent with "Z": notification and activity times) is
    /// converted; a time without zone is shown as it came, as before.
    /// </summary>
    public static DateTime IndiaTime(DateTime at) => at.Kind switch
    {
        DateTimeKind.Utc => DateTime.SpecifyKind(at.AddHours(5.5), DateTimeKind.Unspecified),
        DateTimeKind.Local => DateTime.SpecifyKind(at.ToUniversalTime().AddHours(5.5), DateTimeKind.Unspecified),
        _ => at
    };

    /// <summary>
    /// "just now", "5 min ago", "3 h ago", "yesterday", "4 days ago", else the date. The API sends these times as
    /// UTC instants, so the span does not depend on the server's or the device's time zone; days follow India dates.
    /// </summary>
    public static string Ago(DateTime at)
    {
        var now = DateTime.UtcNow.AddHours(5.5);
        at = IndiaTime(at);
        var span = now - at;
        if (span.TotalSeconds < 60) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
        if (span.TotalHours < 24 && at.Date == now.Date) return $"{(int)span.TotalHours} h ago";
        var days = (now.Date - at.Date).Days;
        if (days == 1) return "yesterday";
        if (days < 7) return $"{days} days ago";
        return Date(at);
    }
}
