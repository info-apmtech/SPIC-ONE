namespace SPIC.Core.DTOs;

// Pannai Seithi - field staff (RMDO / MO / JMDO), RM and SMM dashboard additions.

/// <summary>One choice of a dashboard header selector (Receipt Code (FY) / State). Only values the
/// caller may already see are offered; the server re-checks the selected value.</summary>
public sealed class PsDashboardFilterOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}
