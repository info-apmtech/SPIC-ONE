using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

// Office ID summary screens (api/PannaiSeithi/office/*) and the extra design filters of the
// subscriber and payment reports. Same conventions as PannaiSeithiApi.cs: errors are toasted here
// and the call returns null.
public sealed partial class PannaiSeithiApi
{
    private static string Query(List<string> q) => q.Count > 0 ? "?" + string.Join("&", q) : "";

    public Task<PsOfficeEmployeesDto?> OfficeEmployeesAsync(int? fy = null, int? regionId = null, DateOnly? from = null, DateOnly? to = null,
        AppRole? role = null, string? employeeId = null, string? receiptCode = null)
    {
        var q = new List<string>();
        if (fy is int y) q.Add($"fy={y}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (from is DateOnly f) q.Add($"from={f:yyyy-MM-dd}");
        if (to is DateOnly t) q.Add($"to={t:yyyy-MM-dd}");
        if (role is AppRole ro) q.Add($"role={ro}");
        if (!string.IsNullOrWhiteSpace(employeeId)) q.Add($"employeeId={Uri.EscapeDataString(employeeId)}");
        if (!string.IsNullOrWhiteSpace(receiptCode)) q.Add($"receiptCode={Uri.EscapeDataString(receiptCode)}");
        return GetAsync<PsOfficeEmployeesDto>("office/employees" + Query(q), "the employee summary");
    }

    public Task<PsOfficeEmployeeDetailDto?> OfficeEmployeeAsync(string userId, int? fy = null) =>
        GetAsync<PsOfficeEmployeeDetailDto>($"office/employees/{Uri.EscapeDataString(userId)}" + (fy is int y ? $"?fy={y}" : ""), "the employee details");

    public Task<PsSubmissionCountsDto?> SubmissionCountsAsync(int? regionId = null) =>
        GetAsync<PsSubmissionCountsDto>("office/submission-counts" + (regionId is int r ? $"?regionId={r}" : ""), "the submission counts");

    public Task<List<PsEntrySubmissionRowDto>?> EntryListAsync() =>
        GetAsync<List<PsEntrySubmissionRowDto>>("office/entry-list", "the verified submissions");

    public Task<PsAllocationFlowDto?> AllocationFlowAsync(int? fy = null) =>
        GetAsync<PsAllocationFlowDto>("office/allocation-flow" + (fy is int y ? $"?fy={y}" : ""), "the allocation flow");

    /// <summary>Subscriber reports with the design's Employee / Subscription Type / Status filters.</summary>
    public Task<PsSubscriptionReportDto?> SubscriptionsFilteredAsync(string? tab, int? regionId, DateOnly? from, DateOnly? to, string? search,
        string? employeeId, PannaiSubscriptionType? type, string? status)
    {
        var q = new List<string>();
        if (!string.IsNullOrWhiteSpace(tab)) q.Add($"tab={Uri.EscapeDataString(tab)}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (from is DateOnly f) q.Add($"from={f:yyyy-MM-dd}");
        if (to is DateOnly t) q.Add($"to={t:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(search)) q.Add($"q={Uri.EscapeDataString(search)}");
        if (!string.IsNullOrWhiteSpace(employeeId)) q.Add($"employeeId={Uri.EscapeDataString(employeeId)}");
        if (type is PannaiSubscriptionType ty) q.Add($"type={ty}");
        if (!string.IsNullOrWhiteSpace(status)) q.Add($"status={Uri.EscapeDataString(status)}");
        return GetAsync<PsSubscriptionReportDto>("subscriptions" + Query(q), "the subscribers");
    }

    /// <summary>Payment &amp; Registration report with the design's Date / Employee / Role / HQ filters.</summary>
    public Task<PsPaymentRegistrationDto?> PaymentRegistrationFilteredAsync(int? issueId, int? regionId, string? dispatchStatus,
        DateOnly? from, DateOnly? to, string? employeeId, AppRole? role, int? hqId)
    {
        var q = new List<string>();
        if (issueId is int i) q.Add($"issueId={i}");
        if (regionId is int r) q.Add($"regionId={r}");
        if (!string.IsNullOrWhiteSpace(dispatchStatus)) q.Add($"dispatchStatus={Uri.EscapeDataString(dispatchStatus)}");
        if (from is DateOnly f) q.Add($"from={f:yyyy-MM-dd}");
        if (to is DateOnly t) q.Add($"to={t:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(employeeId)) q.Add($"employeeId={Uri.EscapeDataString(employeeId)}");
        if (role is AppRole ro) q.Add($"role={ro}");
        if (hqId is int h) q.Add($"hqId={h}");
        return GetAsync<PsPaymentRegistrationDto>("reports/payment-registration" + Query(q), "the report");
    }

    /// <summary>Field roles for the Role / Designation filters (value = AppRole, label = display name).</summary>
    public static readonly (AppRole Role, string Label)[] FieldRoles =
    {
        (AppRole.MO, "MO"), (AppRole.RMD, "RMDO"), (AppRole.MDO, "MDO"), (AppRole.JMDO, "JMDO")
    };

    /// <summary>Pill tone per role label, as in the designs (RMDO violet, JMDO blue, MO cyan).</summary>
    public static string RoleTone(string? role) => role switch
    {
        "RMDO" => "pub-pill--violet",
        "JMDO" => "pub-pill--blue",
        "MO" => "pub-pill--cyan",
        _ => "pub-pill--grey"
    };

    /// <summary>Days-left pill: Overdue - N Days (red), N Days Left (green), Complete. No amber band:
    /// a "due soon" threshold has not been confirmed.</summary>
    public static (string Label, string Tone) DaysLeftBadge(int? daysLeft, int balance) =>
        balance <= 0 ? ("Complete", "pub-pill--green")
        : daysLeft is not int d ? ("No target date", "pub-pill--grey")
        : d < 0 ? ($"Overdue - {-d} Day{(d == -1 ? "" : "s")}", "pub-pill--red")
        : ($"{d} Day{(d == 1 ? "" : "s")} Left", "pub-pill--green");

    /// <summary>The current issue: the latest issue whose month has started (IssueMonth &lt;= today), else
    /// the earliest upcoming one. Not simply the latest, because issues can be added far ahead.</summary>
    public static PsIssueDto? CurrentIssue(IEnumerable<PsIssueDto> issues, DateOnly today)
    {
        var list = issues.ToList();
        return list.Where(i => i.IssueMonth <= today).OrderByDescending(i => i.IssueMonth).FirstOrDefault()
            ?? list.Where(i => i.IssueMonth > today).OrderBy(i => i.IssueMonth).FirstOrDefault();
    }
}
