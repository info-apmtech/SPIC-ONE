using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// The only HTTP surface of Pannai Seithi (api/PannaiSeithi, contract in SPIC.Core/DTOs/PannaiSeithiDtos.cs).
/// Role flags come from the server's own /me answer (the same rules the API enforces), so a page can
/// never show an action the API would refuse. Registered with AddScoped in both hosts.
/// </summary>
public sealed partial class PannaiSeithiApi : ApiClientBase, IDisposable
{
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public const string Accept = ".pdf,.jpg,.jpeg,.png,.webp";

    private PsMeDto? _me;

    public PannaiSeithiApi(HttpClient http, LoginState login, ToastService toast) : base(http, login, toast, "api/PannaiSeithi")
    {
        // One scope can outlive a login (MAUI app session / Web circuit) - drop the cached roles.
        Login.OnChange += OnLoginChanged;
    }

    private void OnLoginChanged() => _me = null;

    public void Dispose() => Login.OnChange -= OnLoginChanged;

    // ---- who is asking ----------------------------------------------------------------------

    public async Task<PsMeDto> MeAsync()
    {
        if (_me != null) return _me;
        _me = await GetAsync<PsMeDto>("me", "your Pannai Seithi access") ?? new PsMeDto();
        return _me;
    }

    /// <summary>Default dashboard view for the caller (highest Pannai Seithi role first).</summary>
    public static string? DefaultView(PsMeDto me) =>
        me.IsAdminSas ? "admin" : me.IsHod ? "hod" : me.IsStateMdo ? "state" : me.IsSmm ? "smm" : me.IsRm ? "rm" : me.IsField ? "field" : me.IsOffice ? "office" : null;

    public static List<(string View, string Label)> Views(PsMeDto me)
    {
        var list = new List<(string, string)>();
        if (me.IsAdminSas) list.Add(("admin", "ADMIN SAS"));
        if (me.IsHod) list.Add(("hod", "HOD MD&CS"));
        if (me.IsStateMdo) list.Add(("state", "State MDO"));
        if (me.IsSmm) list.Add(("smm", "SMM"));
        if (me.IsRm) list.Add(("rm", "RM"));
        if (me.IsField) list.Add(("field", "My Receipts"));
        if (me.IsOffice) list.Add(("office", "Office ID"));
        return list;
    }

    // ---- setup (ADMIN SAS) ------------------------------------------------------------------

    public Task<List<PsPlanDto>?> PlansAsync() => GetAsync<List<PsPlanDto>>("plans", "the subscription plans");
    public Task<PsPlanDto?> CreatePlanAsync(PsPlanUpsertDto dto) => SendAsync<PsPlanDto>(HttpMethod.Post, "plans", dto, "save the plan");
    public Task<PsPlanDto?> UpdatePlanAsync(int id, PsPlanUpsertDto dto) => SendAsync<PsPlanDto>(HttpMethod.Put, $"plans/{id}", dto, "save the plan");
    public Task<bool> DeletePlanAsync(int id) => SendAsync(HttpMethod.Delete, $"plans/{id}", null, "delete the plan");
    public Task<List<PsIssueDto>?> IssuesAsync() => GetAsync<List<PsIssueDto>>("issues", "the issue calendar");
    public Task<List<PsStockDto>?> StocksAsync() => GetAsync<List<PsStockDto>>("stocks", "the receipt stock");
    public Task<PsStockDto?> CreateStockAsync(PsStockCreateDto dto) => SendAsync<PsStockDto>(HttpMethod.Post, "stocks", dto, "save the receipt stock");
    public Task<PsStockDto?> UpdateStockAsync(int id, PsStockCreateDto dto) => SendAsync<PsStockDto>(HttpMethod.Put, $"stocks/{id}", dto, "update the receipt stock");
    public Task<bool> DeleteStockAsync(int id) => SendAsync(HttpMethod.Delete, $"stocks/{id}", null, "delete the receipt stock");
    public Task<PsNextSerialDto?> NextStockSerialAsync(int fyStartYear) => GetAsync<PsNextSerialDto>($"stocks/next-serial?fyStartYear={fyStartYear}", "the next receipt serial");

    // ---- lookups ----------------------------------------------------------------------------

    public Task<List<PsOption>?> RegionsAsync(int? stateId = null) => GetAsync<List<PsOption>>(stateId is int s ? $"regions?stateId={s}" : "regions", "the regions");
    public Task<List<PsOption>?> StatesAsync() => GetAsync<List<PsOption>>("states", "the states");
    public Task<List<PsPerson>?> PeopleAsync(PannaiLevel level, int? parentId) =>
        GetAsync<List<PsPerson>>($"people?level={(int)level}" + (parentId is int p ? $"&parentId={p}" : ""), "the people list");

    // ---- allocations ------------------------------------------------------------------------

    public Task<List<PsAllocationDto>?> AllocationsAsync(PannaiLevel? level = null, bool mine = false, int? parentId = null)
    {
        var q = new List<string>();
        if (level is PannaiLevel l) q.Add($"level={(int)l}");
        if (mine) q.Add("mine=true");
        if (parentId is int p) q.Add($"parentId={p}");
        return GetAsync<List<PsAllocationDto>>("allocations" + (q.Count > 0 ? "?" + string.Join("&", q) : ""), "the allocations");
    }

    public Task<PsAllocationDetailDto?> AllocationAsync(int id) => GetAsync<PsAllocationDetailDto>($"allocations/{id}", "the allocation");
    public Task<List<PsAllocationDto>?> CreateAllocationsAsync(PsAllocationBatchDto dto) => SendAsync<List<PsAllocationDto>>(HttpMethod.Post, "allocations", dto, "save the allocation");

    public Task<PsProposalDto?> ProposalAsync(int stateAllocationId) => GetAsync<PsProposalDto>($"proposals/{stateAllocationId}", "the region proposal");
    public Task<PsProposalDto?> SaveProposalAsync(int stateAllocationId, PsProposalSaveDto dto, bool submit) =>
        SendAsync<PsProposalDto>(HttpMethod.Put, $"proposals/{stateAllocationId}" + (submit ? "?submit=true" : ""), dto, submit ? "submit the proposal" : "save the proposal");
    public Task<PsProposalDto?> FinalizeProposalAsync(int stateAllocationId, PsProposalSaveDto dto) =>
        SendAsync<PsProposalDto>(HttpMethod.Post, $"proposals/{stateAllocationId}/finalize", dto, "finalise the allocation");

    // ---- submissions + Office ID review -----------------------------------------------------

    public Task<List<PsSubmissionDto>?> SubmissionsAsync(PannaiSubmissionStatus? status = null, int? allocationId = null, int? regionId = null, bool mine = false)
    {
        var q = new List<string>();
        if (status is PannaiSubmissionStatus s) q.Add($"status={(int)s}");
        if (allocationId is int a) q.Add($"allocationId={a}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (mine) q.Add("mine=true");
        return GetAsync<List<PsSubmissionDto>>("submissions" + (q.Count > 0 ? "?" + string.Join("&", q) : ""), "the submissions");
    }

    public Task<PsSubmissionDto?> SubmissionAsync(int id) => GetAsync<PsSubmissionDto>($"submissions/{id}", "the submission");
    public Task<PsSubmissionDto?> CreateSubmissionAsync(PsSubmissionCreateDto dto) => SendAsync<PsSubmissionDto>(HttpMethod.Post, "submissions", dto, "submit the collection details");
    public Task<PsSubmissionDto?> UpdateSubmissionAsync(int id, PsSubmissionCreateDto dto) => SendAsync<PsSubmissionDto>(HttpMethod.Put, $"submissions/{id}", dto, "save the collection details");
    public Task<PsSubmissionDto?> ReviewAsync(int id, PsReviewDto dto) => SendAsync<PsSubmissionDto>(HttpMethod.Post, $"submissions/{id}/review", dto,
        dto.Action switch { PsReviewAction.Verify => "verify the submission", PsReviewAction.Clarification => "request clarification", _ => "save the review" });

    public Task<List<PsFileDto>?> UploadAsync(int submissionId, PannaiFileKind kind, IReadOnlyList<IBrowserFile> files) =>
        UploadAsync<List<PsFileDto>>($"submissions/{submissionId}/files?kind={(int)kind}", "files", files, MaxFileBytes, "upload the file");
    public Task<bool> DeleteFileAsync(int id) => SendAsync(HttpMethod.Delete, $"files/{id}", null, "remove the file");

    // ---- My Receipts: receipt-copy uploads ---------------------------------------------------

    public Task<List<PsReceiptUploadStatusDto>?> ReceiptUploadsAsync(int allocationId) =>
        GetAsync<List<PsReceiptUploadStatusDto>>($"allocations/{allocationId}/receipt-uploads", "the receipt uploads");

    public Task<PsReceiptUploadStatusDto?> UploadReceiptCopyAsync(int allocationId, int receiptNo, IBrowserFile file) =>
        UploadAsync<PsReceiptUploadStatusDto>($"allocations/{allocationId}/receipt-uploads/{receiptNo}", "file", new[] { file }, MaxFileBytes, "upload the receipt copy");

    // ---- receipt-level discrepancies (Office ID) and resend (employee) ----------------------

    public Task<PsSubmissionDto?> RaiseExceptionsAsync(int submissionId, PsRaiseExceptionDto dto) =>
        SendAsync<PsSubmissionDto>(HttpMethod.Post, $"submissions/{submissionId}/exceptions", dto, "raise the discrepancy");
    public Task<PsSubmissionDto?> CancelExceptionAsync(int exceptionId, PsCancelExceptionDto dto) =>
        SendAsync<PsSubmissionDto>(HttpMethod.Post, $"exceptions/{exceptionId}/cancel", dto, "cancel the discrepancy");
    public Task<PsSubmissionDto?> RespondToExceptionAsync(int exceptionId, PsResendRequestDto dto) =>
        SendAsync<PsSubmissionDto>(HttpMethod.Post, $"exceptions/{exceptionId}/respond", dto, "send the response");
    public Task<PsSubmissionDto?> RespondToExceptionsGroupAsync(PsGroupedResendRequestDto dto) =>
        SendAsync<PsSubmissionDto>(HttpMethod.Post, "exceptions/respond-group", dto, "send the response");
    public Task<PsSubmissionDto?> ReviewAttemptAsync(int attemptId, PsReviewAttemptDto dto) =>
        SendAsync<PsSubmissionDto>(HttpMethod.Post, $"attempts/{attemptId}/review", dto, "review the resend");

    // Proof files are fetched with the Authorization header and handed to the browser as a blob,
    // so the sign-in token never appears in a URL (address bar, history, server logs, Referer).
    private async Task<(byte[] Bytes, string ContentType)?> FileBytesAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var relative = "file/" + Uri.EscapeDataString(path).Replace("%2F", "/").TrimStart('/');
            var response = await Http.GetAsync(Url(relative));
            if (!response.IsSuccessStatusCode) { Toast.Error("We could not open the file. You may not have access to it, or it was removed."); return null; }
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return (bytes, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
        }
        catch (Exception) { Toast.Error("We could not open the file. Please check your connection and try again."); return null; }
    }

    /// <summary>Opens a proof file in a new tab without a token in the URL.</summary>
    public async Task OpenFileAsync(IJSRuntime js, string? path)
    {
        if (await FileBytesAsync(path) is not { } file) return;
        await js.InvokeVoidAsync("openFileInNewWindow", Convert.ToBase64String(file.Bytes), file.ContentType);
    }

    /// <summary>data: URL for an image thumbnail (null when it cannot be loaded).</summary>
    public async Task<string?> FileDataUrlAsync(string? path) =>
        await FileBytesAsync(path) is { } file ? $"data:{file.ContentType};base64,{Convert.ToBase64String(file.Bytes)}" : null;

    // ---- subscribers ------------------------------------------------------------------------

    public Task<PsSubscriptionReportDto?> SubscriptionsAsync(string? tab = null, int? regionId = null, int? submissionId = null,
        DateOnly? from = null, DateOnly? to = null, string? search = null)
    {
        var q = new List<string>();
        if (!string.IsNullOrWhiteSpace(tab)) q.Add($"tab={Uri.EscapeDataString(tab)}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (submissionId is int s) q.Add($"submissionId={s}");
        if (from is DateOnly f) q.Add($"from={f:yyyy-MM-dd}");
        if (to is DateOnly t) q.Add($"to={t:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(search)) q.Add($"q={Uri.EscapeDataString(search)}");
        return GetAsync<PsSubscriptionReportDto>("subscriptions" + (q.Count > 0 ? "?" + string.Join("&", q) : ""), "the subscribers");
    }

    public Task<PsSubscriptionDto?> SubscriptionAsync(int id) => GetAsync<PsSubscriptionDto>($"subscriptions/{id}", "the subscriber");
    public Task<PsMobileCheckDto?> ByMobileAsync(string mobile) => GetAsync<PsMobileCheckDto>($"subscribers/by-mobile?mobile={Uri.EscapeDataString(mobile)}", "existing subscribers");
    public Task<PsSubscriptionDto?> SaveEntryAsync(int subscriptionId, PsEntryDto dto) =>
        SendAsync<PsSubscriptionDto>(HttpMethod.Put, $"subscriptions/{subscriptionId}/entry", dto, dto.SaveAsDraft ? "save the draft" : "save the subscriber details");

    // ---- dispatch ---------------------------------------------------------------------------

    public Task<PsDispatchReviewDto?> DispatchReviewAsync(int issueId, int regionId) =>
        GetAsync<PsDispatchReviewDto>($"dispatch/review?issueId={issueId}&regionId={regionId}", "the subscription review");
    public Task<bool> ExcludeAsync(PsExcludeDto dto) => SendAsync(HttpMethod.Post, "dispatch/exclude", dto, dto.Exclude ? "exclude the subscribers" : "include the subscribers");
    public Task<PsGenerateResultDto?> GenerateLabelsAsync(int issueId, int regionId) =>
        SendAsync<PsGenerateResultDto>(HttpMethod.Post, "dispatch/generate", new PsIssueRegionDto { IssueId = issueId, RegionId = regionId }, "generate the dispatch labels");
    public Task<List<PsLabelDto>?> LabelsAsync(int issueId, int regionId) =>
        GetAsync<List<PsLabelDto>>($"dispatch/labels?issueId={issueId}&regionId={regionId}", "the dispatch labels");
    public Task<List<PsLabelDto>?> RecordPrintAsync(List<int> labelIds) =>
        SendAsync<List<PsLabelDto>>(HttpMethod.Post, "dispatch/labels/print", new PsPrintDto { LabelIds = labelIds }, "record the print");
    public Task<bool> MarkDispatchedAsync(int issueId, int regionId) =>
        SendAsync(HttpMethod.Post, "dispatch/dispatched", new PsIssueRegionDto { IssueId = issueId, RegionId = regionId }, "mark the batch dispatched");

    // ---- dashboards + reports ---------------------------------------------------------------

    public Task<PsDashboardDto?> DashboardAsync(string? view) => GetAsync<PsDashboardDto>(string.IsNullOrWhiteSpace(view) ? "dashboard" : $"dashboard?view={view}", "the dashboard");

    public Task<PsPaymentRegistrationDto?> PaymentRegistrationAsync(int? issueId, int? regionId, string? dispatchStatus)
    {
        var q = new List<string>();
        if (issueId is int i) q.Add($"issueId={i}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (!string.IsNullOrWhiteSpace(dispatchStatus)) q.Add($"dispatchStatus={Uri.EscapeDataString(dispatchStatus)}");
        return GetAsync<PsPaymentRegistrationDto>("reports/payment-registration" + (q.Count > 0 ? "?" + string.Join("&", q) : ""), "the report");
    }

    // ---- shared presentation helpers (one place, so every page words things the same way) ----

    public static string StatusLabel(PannaiSubmissionStatus s) => s switch
    {
        PannaiSubmissionStatus.Verified => "Verified",
        PannaiSubmissionStatus.PartiallyVerified => "Partially Verified",
        PannaiSubmissionStatus.Clarification => "Clarification Needed",
        _ => "Pending Verification"
    };

    public static string StatusTone(PannaiSubmissionStatus s) => s switch
    {
        PannaiSubmissionStatus.Verified => "pub-pill--green",
        PannaiSubmissionStatus.PartiallyVerified => "pub-pill--amber",
        PannaiSubmissionStatus.Clarification => "pub-pill--red",
        _ => "pub-pill--amber"
    };

    public static string ProgressTone(string status) => status switch
    {
        "Complete" => "pub-pill--green",
        "In Progress" => "pub-pill--amber",
        _ => "pub-pill--blue"
    };

    public static string PaymentLabel(PannaiPaymentMethod m) => m switch
    {
        PannaiPaymentMethod.Cheque => "Cheque",
        PannaiPaymentMethod.DemandDraft => "Demand Draft",
        _ => "Online Transfer"
    };

    public static string TypeLabel(PannaiSubscriptionType? t) => t switch
    {
        PannaiSubscriptionType.Renewal => "Renewal",
        PannaiSubscriptionType.Additional => "Additional",
        PannaiSubscriptionType.New => "New",
        _ => "-"
    };

    /// <summary>Validity badge: Active, or Expired with the design's two bands (0-30 days, 31+ days).</summary>
    public static (string Label, string Tone) ValidityBadge(string? validity, int? daysSinceExpiry) => validity switch
    {
        "Active" => ("Active", "pub-pill--green"),
        "Expired" when daysSinceExpiry is <= 30 => ($"Expired ({daysSinceExpiry} days)", "pub-pill--amber"),
        "Expired" => ($"Expired ({daysSinceExpiry} days)", "pub-pill--red"),
        _ => ("Entry Pending", "pub-pill--blue")
    };

    /// <summary>Percent as a whole number clamped to 0-100 (never "NaN%" or "120%").</summary>
    public static int Percent(long part, long whole) => whole <= 0 ? 0 : (int)Math.Clamp(Math.Round(part * 100.0 / whole), 0, 100);

    public static string Money(decimal v) => "₹" + v.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-IN"));
}
