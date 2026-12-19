using SPIC.Core.DTOs;

namespace SPIC.MauiBlazorApp.Shared.Services;

// Pannai Seithi - field staff (RMDO / MO / JMDO), RM and SMM dashboard client additions.
public sealed partial class PannaiSeithiApi
{
    /// <summary>Role dashboard narrowed by the header selectors (Receipt Code (FY) / State). The API
    /// only narrows within what the caller may already see.</summary>
    public Task<PsDashboardDto?> DashboardAsync(string? view, string? receiptCode, int? stateId)
    {
        var q = new List<string>();
        if (!string.IsNullOrWhiteSpace(view)) q.Add($"view={Uri.EscapeDataString(view)}");
        if (!string.IsNullOrWhiteSpace(receiptCode)) q.Add($"receiptCode={Uri.EscapeDataString(receiptCode)}");
        if (stateId is int s) q.Add($"stateId={s}");
        return GetAsync<PsDashboardDto>("dashboard" + (q.Count > 0 ? "?" + string.Join("&", q) : ""), "the dashboard");
    }
}
