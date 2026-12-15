using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

/// <summary>
/// Usage Summary (management) and Developer Metrics pages (2026-12-13, V45_MetricsAnalytics).
/// Dates: "from" / "to" are inclusive UTC days (yyyy-MM-dd); default the last 30 days, at most 400.
/// "app" filters by TelemetryApp (omitted = all). Figures come from the daily rollups, which the API
/// refreshes every 15 minutes (today included); only "slow-requests" reads the raw request log.
///
/// USAGE (MetricsAnalyticsController; role SuperAdmin / Admin / CorporateAdmin, or page key Metrics or UsageSummary)
///   GET api/Metrics/usage/overview?from=&amp;to=&amp;app=                         -> UsageOverviewDto
///   GET api/Metrics/usage/pages?from=&amp;to=&amp;app=                            -> List&lt;UsagePageRowDto&gt; (every page opened, most visits first)
///   GET api/Metrics/usage/users?from=&amp;to=&amp;app=&amp;role=&amp;q=&amp;page=&amp;pageSize=  -> PageResult&lt;UsageUserRowDto&gt; (last active first)
///   GET api/Metrics/usage/users/{userId}?from=&amp;to=&amp;app=                   -> UsageUserDetailDto
///
/// DEVELOPER (role SuperAdmin / Admin, or page key DeveloperMetrics)
///   GET api/Metrics/dev/endpoints?from=&amp;to=&amp;app=&amp;endpoint=&amp;status=&amp;user=&amp;sort=&amp;page=&amp;pageSize=
///         -> DevEndpointPageDto. sort = p95 (default) | total | requests | errors | errorrate | p99 | max | avg.
///            status = 2xx | 3xx | 4xx | 5xx | errors (4xx + 5xx). With status or user set the figures
///            are computed from the raw request log (kept Telemetry:Retention:RequestDays, 30 by default),
///            so Source = "detail" and DetailFrom says where the detail starts.
///   GET api/Metrics/dev/slow-requests?from=&amp;to=&amp;app=&amp;endpoint=&amp;status=&amp;user=&amp;page=&amp;pageSize=
///         -> PageResult&lt;DevSlowRequestDto&gt; (slowest first; raw request log)
///   GET api/Metrics/dev/errors?from=&amp;to=&amp;app=&amp;endpoint=&amp;status=&amp;user=  -> DevErrorBreakdownDto (status &gt;= 400 unless status says otherwise)
///   GET api/Metrics/dev/trend?endpoint=&amp;from=&amp;to=&amp;app=                  -> DevTrendDto (one point per day)
///   GET api/Metrics/dev/endpoint-names?q=                                  -> List&lt;string&gt; (endpoints seen in the last 90 days)
/// </summary>
public class UsageCountDto
{
    /// <summary>Distinct people in the window.</summary>
    public int Users { get; set; }
    /// <summary>Distinct people in the window of the same length just before it.</summary>
    public int Previous { get; set; }
    /// <summary>Change against Previous in percent; null when Previous is 0.</summary>
    public int? ChangePercent { get; set; }
}

public class UsageDayPointDto
{
    public DateTime Day { get; set; }
    public int ActiveUsers { get; set; }
    public int PageViews { get; set; }
}

public class UsageSliceDto
{
    /// <summary>Role name, or the app name for the platform slices.</summary>
    public string Key { get; set; } = "";
    public TelemetryApp? App { get; set; }
    public int Users { get; set; }
}

public class UsageOverviewDto
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public TelemetryApp? App { get; set; }
    public UsageCountDto Today { get; set; } = new();
    public UsageCountDto Last7Days { get; set; } = new();
    public UsageCountDto Last30Days { get; set; } = new();
    /// <summary>The selected from..to window.</summary>
    public UsageCountDto Range { get; set; } = new();
    public int PageViews { get; set; }
    public int AverageDailyUsers { get; set; }
    public List<UsageDayPointDto> Daily { get; set; } = new();
    /// <summary>Each person once, under the role they last used.</summary>
    public List<UsageSliceDto> ByRole { get; set; } = new();
    /// <summary>A person who used two apps counts under both.</summary>
    public List<UsageSliceDto> ByPlatform { get; set; } = new();
    /// <summary>When the rollup last ran (max ComputedAt), so the page can say how fresh it is.</summary>
    public DateTime? UpdatedAt { get; set; }
}

public class UsagePageRowDto
{
    /// <summary>Normalised app route ("/Lab/Tracking/{id}"); the page maps it to a friendly name.</summary>
    public string Route { get; set; } = "";
    public int Visits { get; set; }
    public int Users { get; set; }
    public DateTime LastVisited { get; set; }
}

public class UsageUserRowDto
{
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? Designation { get; set; }
    public List<TelemetryApp> Platforms { get; set; } = new();
    public DateTime LastActive { get; set; }
    public int ActiveDays { get; set; }
    public int PageViews { get; set; }
    public string? TopPage { get; set; }
}

public class UsageUserPageDto
{
    public string Route { get; set; } = "";
    public int Visits { get; set; }
    public int Days { get; set; }
    public DateTime LastVisited { get; set; }
}

public class UsageUserDetailDto
{
    public UsageUserRowDto User { get; set; } = new();
    public List<UsageUserPageDto> Pages { get; set; } = new();
    public List<UsageDayPointDto> Daily { get; set; } = new();
}

// ---------------------------------------------------------------- developer

public class DevEndpointRowDto
{
    /// <summary>"GET api/Lab/batches/{id}".</summary>
    public string Endpoint { get; set; } = "";
    public int Requests { get; set; }
    /// <summary>Server failures: 5xx, or an API error logged for the request.</summary>
    public int Errors { get; set; }
    /// <summary>Errors / Requests, 0..1.</summary>
    public double ErrorRate { get; set; }
    public int ClientErrors { get; set; }
    public int AvgMs { get; set; }
    public int P50Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
    /// <summary>Sum of all durations: the time this endpoint cost the server in the window.</summary>
    public long TotalMs { get; set; }
    /// <summary>Share of all endpoints' TotalMs in the window, 0..1.</summary>
    public double ShareOfTotal { get; set; }
    /// <summary>
    /// True when the percentiles are exact (one day, or computed from the raw log); false when they are
    /// estimated from the daily duration histograms (accurate to about +-12 %).
    /// </summary>
    public bool Exact { get; set; }
}

public class DevEndpointPageDto
{
    public List<DevEndpointRowDto> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    /// <summary>"rollup" (daily tables) or "detail" (raw request log).</summary>
    public string Source { get; set; } = "rollup";
    /// <summary>With Source "detail": the first day the raw log still covers.</summary>
    public DateTime? DetailFrom { get; set; }
    public int TotalRequests { get; set; }
    public int TotalErrors { get; set; }
    public long TotalMs { get; set; }
}

public class DevSlowRequestDto
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
    public string? UserName { get; set; }
    public string? Role { get; set; }
    public TelemetryApp App { get; set; }
    public string? AppVersion { get; set; }
    public string? TraceId { get; set; }
}

public class DevStatusRowDto
{
    public string Endpoint { get; set; } = "";
    public int StatusCode { get; set; }
    public int Count { get; set; }
    /// <summary>Count / all requests of that endpoint in the window, 0..1.</summary>
    public double ShareOfEndpoint { get; set; }
}

public class DevStatusTotalDto
{
    public int StatusCode { get; set; }
    public int Count { get; set; }
}

public class DevErrorBreakdownDto
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public string Source { get; set; } = "rollup";
    public List<DevStatusTotalDto> ByStatus { get; set; } = new();
    /// <summary>Top 100 (endpoint, status) pairs by count.</summary>
    public List<DevStatusRowDto> Rows { get; set; } = new();
}

public class DevTrendPointDto
{
    public DateTime Day { get; set; }
    public int Requests { get; set; }
    public int Errors { get; set; }
    public int AvgMs { get; set; }
    public int P50Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
}

public class DevTrendDto
{
    public string Endpoint { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public List<DevTrendPointDto> Points { get; set; } = new();
}
