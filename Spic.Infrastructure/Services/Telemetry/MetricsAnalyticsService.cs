using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace Spic.Infrastructure.Services.Telemetry;

/// <summary>
/// Read side of the Usage Summary and Developer Metrics pages (contract: SPIC.Core/DTOs/MetricsAnalyticsDtos.cs).
/// Everything comes from the daily rollups (AppUserDaily, AppUserRouteDaily, AppRouteDaily,
/// AppEndpointStatusDaily), which TelemetryRollupService refreshes for today and yesterday every
/// Telemetry:RollupMinutes - so no query here scans the raw tables, EXCEPT:
///   * slow-requests (it lists individual requests; walks IX_AppRequestLogs_DurationMs), and
///   * developer queries filtered by user or status class, which the rollups do not split by
///     (computed from AppRequestLogs over the raw retention window, flagged Source = "detail").
/// Every query is AsNoTracking. Merging logic is static so SPIC.RegressionHarness can pin it.
/// </summary>
public sealed class MetricsAnalyticsService
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;

    private readonly AppDbContext _db;
    private readonly IOptionsMonitor<TelemetryOptions> _options;

    public MetricsAnalyticsService(AppDbContext db, IOptionsMonitor<TelemetryOptions> options)
    {
        _db = db;
        _options = options;
    }

    private static DateTime Today => DateTime.UtcNow.Date;

    // ================================================================== usage (management)

    public async Task<UsageOverviewDto> OverviewAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, CancellationToken ct)
    {
        var today = Today;
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, today);
        var length = (int)(to - from).TotalDays + 1;

        async Task<UsageCountDto> Window(DateTime start, DateTime end)
        {
            var span = (int)(end - start).TotalDays + 1;
            var current = await DistinctUsersAsync(start, end, app, ct);
            var previous = await DistinctUsersAsync(start.AddDays(-span), start.AddDays(-1), app, ct);
            return new UsageCountDto { Users = current, Previous = previous, ChangePercent = TelemetryStats.TrendPercent(current, previous) };
        }

        var users = UserDays(from, to, app);
        var daily = await users
            .GroupBy(u => u.Day)
            .Select(g => new { Day = g.Key, Users = g.Select(x => x.UserId).Distinct().Count(), PageViews = g.Sum(x => x.PageViews) })
            .ToListAsync(ct);
        var roleRows = await users
            .GroupBy(u => new { u.UserId, u.Role })
            .Select(g => new { g.Key.UserId, g.Key.Role, Last = g.Max(x => x.LastAt) })
            .ToListAsync(ct);
        var platformRows = await users
            .GroupBy(u => u.App)
            .Select(g => new { App = g.Key, Users = g.Select(x => x.UserId).Distinct().Count() })
            .ToListAsync(ct);
        var updatedAt = await _db.AppUsageDaily.AsNoTracking().MaxAsync(u => (DateTime?)u.ComputedAt, ct);

        var byDay = daily.ToDictionary(d => d.Day.Date);
        var points = new List<UsageDayPointDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            byDay.TryGetValue(d, out var p);
            points.Add(new UsageDayPointDto { Day = DateTime.SpecifyKind(d, DateTimeKind.Utc), ActiveUsers = p?.Users ?? 0, PageViews = p?.PageViews ?? 0 });
        }

        return new UsageOverviewDto
        {
            From = DateTime.SpecifyKind(from, DateTimeKind.Utc),
            To = DateTime.SpecifyKind(to, DateTimeKind.Utc),
            App = app,
            Today = await Window(today, today),
            Last7Days = await Window(today.AddDays(-6), today),
            Last30Days = await Window(today.AddDays(-29), today),
            Range = await Window(from, to),
            PageViews = points.Sum(p => p.PageViews),
            AverageDailyUsers = length == 0 ? 0 : (int)Math.Round(points.Average(p => (double)p.ActiveUsers)),
            Daily = points,
            ByRole = LatestRoleCounts(roleRows.Select(r => (r.UserId, r.Role, r.Last))),
            ByPlatform = platformRows
                .OrderByDescending(p => p.Users)
                .Select(p => new UsageSliceDto { Key = p.App.ToString(), App = p.App, Users = p.Users })
                .ToList(),
            UpdatedAt = updatedAt is DateTime u ? DateTime.SpecifyKind(u, DateTimeKind.Utc) : null
        };
    }

    /// <summary>Each user once, under the role of their latest activity; largest group first.</summary>
    public static List<UsageSliceDto> LatestRoleCounts(IEnumerable<(string UserId, string Role, DateTime Last)> rows) =>
        rows.GroupBy(r => r.UserId)
            .Select(g => g.OrderByDescending(r => r.Last).First().Role)
            .GroupBy(role => string.IsNullOrWhiteSpace(role) ? TelemetryAggregator.AnonymousRole : role)
            .Select(g => new UsageSliceDto { Key = g.Key, Users = g.Count() })
            .OrderByDescending(s => s.Users).ThenBy(s => s.Key)
            .ToList();

    private IQueryable<AppUserDaily> UserDays(DateTime from, DateTime to, TelemetryApp? app) =>
        _db.AppUserDaily.AsNoTracking().Where(u => u.Day >= from && u.Day <= to && (app == null || u.App == app));

    public Task<int> DistinctUsersAsync(DateTime from, DateTime to, TelemetryApp? app, CancellationToken ct) =>
        UserDays(from, to, app).Select(u => u.UserId).Distinct().CountAsync(ct);

    public async Task<List<UsagePageRowDto>> PagesAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, CancellationToken ct)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var rows = await _db.AppUserRouteDaily.AsNoTracking()
            .Where(r => r.Day >= from && r.Day <= to && (app == null || r.App == app))
            .GroupBy(r => r.Route)
            .Select(g => new UsagePageRowDto
            {
                Route = g.Key,
                Visits = g.Sum(x => x.Hits),
                Users = g.Select(x => x.UserId).Distinct().Count(),
                LastVisited = g.Max(x => x.LastAt)
            })
            .ToListAsync(ct);
        foreach (var r in rows) r.LastVisited = DateTime.SpecifyKind(r.LastVisited, DateTimeKind.Utc);
        return rows.OrderByDescending(r => r.Visits).ThenBy(r => r.Route).Take(1000).ToList();
    }

    public async Task<PageResult<UsageUserRowDto>> UsersAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, string? role,
        string? q, int? pageArg, int? pageSizeArg, CancellationToken ct)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var page = Math.Max(1, pageArg ?? 1);
        var pageSize = Math.Clamp(pageSizeArg ?? DefaultPageSize, 1, MaxPageSize);

        var rows = await BuildUserRowsAsync(UserDays(from, to, app), ct);

        IEnumerable<UsageUserRowDto> filtered = rows;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            filtered = filtered.Where(r => Has(r.UserName, t) || Has(r.Name, t) || Has(r.Designation, t) || Has(r.Role, t));
        }
        if (!string.IsNullOrWhiteSpace(role))
        {
            var wanted = role.Trim();
            filtered = filtered.Where(r => string.Equals(r.Role, wanted, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.OrderByDescending(r => r.LastActive).ThenBy(r => r.UserName).ToList();
        var items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        if (items.Count > 0)
        {
            var ids = items.Select(i => i.UserId).ToList();
            var top = await _db.AppUserRouteDaily.AsNoTracking()
                .Where(r => r.Day >= from && r.Day <= to && (app == null || r.App == app) && ids.Contains(r.UserId))
                .GroupBy(r => new { r.UserId, r.Route })
                .Select(g => new { g.Key.UserId, g.Key.Route, Hits = g.Sum(x => x.Hits) })
                .ToListAsync(ct);
            foreach (var item in items)
            {
                item.TopPage = top.Where(t => t.UserId == item.UserId)
                    .OrderByDescending(t => t.Hits).ThenBy(t => t.Route)
                    .Select(t => t.Route).FirstOrDefault();
            }
        }

        return new PageResult<UsageUserRowDto> { Items = items, Total = list.Count, Page = page, PageSize = pageSize };
    }

    public async Task<UsageUserDetailDto?> UserAsync(string userId, DateTime? fromArg, DateTime? toArg, TelemetryApp? app, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);

        var days = UserDays(from, to, app).Where(u => u.UserId == userId);
        var row = (await BuildUserRowsAsync(days, ct)).FirstOrDefault();
        if (row is null)
        {
            // No activity in the window: still show who it is, with an empty list.
            var profile = await _db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => new { u.UserName, u.Name, u.Role, Designation = u.Designation != null ? u.Designation.Name : null })
                .FirstOrDefaultAsync(ct);
            if (profile is null) return null;
            row = new UsageUserRowDto { UserId = userId, UserName = profile.UserName ?? userId, Name = profile.Name, Role = profile.Role.ToString(), Designation = profile.Designation };
        }

        var pages = await _db.AppUserRouteDaily.AsNoTracking()
            .Where(r => r.UserId == userId && r.Day >= from && r.Day <= to && (app == null || r.App == app))
            .GroupBy(r => r.Route)
            .Select(g => new UsageUserPageDto
            {
                Route = g.Key,
                Visits = g.Sum(x => x.Hits),
                Days = g.Select(x => x.Day).Distinct().Count(),
                LastVisited = g.Max(x => x.LastAt)
            })
            .ToListAsync(ct);
        foreach (var p in pages) p.LastVisited = DateTime.SpecifyKind(p.LastVisited, DateTimeKind.Utc);

        var perDay = await days.GroupBy(u => u.Day).Select(g => new { Day = g.Key, PageViews = g.Sum(x => x.PageViews) }).ToListAsync(ct);
        var byDay = perDay.ToDictionary(d => d.Day.Date, d => d.PageViews);
        var daily = new List<UsageDayPointDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var views = byDay.TryGetValue(d, out var v) ? v : 0;
            daily.Add(new UsageDayPointDto { Day = DateTime.SpecifyKind(d, DateTimeKind.Utc), ActiveUsers = byDay.ContainsKey(d) ? 1 : 0, PageViews = views });
        }

        row.TopPage = pages.OrderByDescending(p => p.Visits).Select(p => p.Route).FirstOrDefault();
        return new UsageUserDetailDto
        {
            User = row,
            Pages = pages.OrderByDescending(p => p.Visits).ThenByDescending(p => p.LastVisited).ToList(),
            Daily = daily
        };
    }

    private async Task<List<UsageUserRowDto>> BuildUserRowsAsync(IQueryable<AppUserDaily> days, CancellationToken ct)
    {
        var agg = await days
            .GroupBy(u => u.UserId)
            .Select(g => new
            {
                UserId = g.Key,
                PageViews = g.Sum(x => x.PageViews),
                ActiveDays = g.Select(x => x.Day).Distinct().Count(),
                Last = g.Max(x => x.LastAt),
                UserName = g.Max(x => x.UserName)
            })
            .ToListAsync(ct);
        if (agg.Count == 0) return new List<UsageUserRowDto>();

        var roleRows = await days
            .GroupBy(u => new { u.UserId, u.Role })
            .Select(g => new { g.Key.UserId, g.Key.Role, Last = g.Max(x => x.LastAt) })
            .ToListAsync(ct);
        var latestRole = roleRows.GroupBy(r => r.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Last).First().Role);
        var platforms = (await days.Select(u => new { u.UserId, u.App }).Distinct().ToListAsync(ct))
            .GroupBy(p => p.UserId)
            .ToDictionary(g => g.Key, g => g.Select(p => p.App).OrderBy(a => a).ToList());

        var ids = agg.Select(a => a.UserId).ToList();
        var profiles = (await _db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.Id))
                .Select(u => new { u.Id, u.UserName, u.Name, u.Role, Designation = u.Designation != null ? u.Designation.Name : null })
                .ToListAsync(ct))
            .ToDictionary(u => u.Id);

        return agg.Select(a =>
        {
            profiles.TryGetValue(a.UserId, out var p);
            return new UsageUserRowDto
            {
                UserId = a.UserId,
                UserName = p?.UserName ?? a.UserName ?? a.UserId,
                Name = p?.Name,
                Role = p is not null ? p.Role.ToString() : latestRole.GetValueOrDefault(a.UserId),
                Designation = p?.Designation,
                Platforms = platforms.GetValueOrDefault(a.UserId) ?? new List<TelemetryApp>(),
                LastActive = DateTime.SpecifyKind(a.Last, DateTimeKind.Utc),
                ActiveDays = a.ActiveDays,
                PageViews = a.PageViews
            };
        }).ToList();
    }

    private static bool Has(string? value, string term) =>
        value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    // ================================================================== developer

    /// <summary>True when a filter needs the raw request log (the rollups are not split by it).</summary>
    public static bool NeedsDetail(string? status, string? user) =>
        TelemetryStats.StatusRange(status) is not null || !string.IsNullOrWhiteSpace(user);

    /// <summary>First day the raw request log still covers.</summary>
    private DateTime DetailStart => Today.AddDays(-(Math.Max(1, _options.CurrentValue.Retention.RequestDays) - 1));

    public async Task<DevEndpointPageDto> EndpointsAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, string? endpoint,
        string? status, string? user, string? sort, int? pageArg, int? pageSizeArg, CancellationToken ct, int? minRequests = null)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var page = Math.Max(1, pageArg ?? 1);
        var pageSize = Math.Clamp(pageSizeArg ?? DefaultPageSize, 1, MaxPageSize);
        var result = new DevEndpointPageDto
        {
            From = DateTime.SpecifyKind(from, DateTimeKind.Utc),
            To = DateTime.SpecifyKind(to, DateTimeKind.Utc),
            Page = page,
            PageSize = pageSize
        };

        List<DevEndpointRowDto> rows;
        if (NeedsDetail(status, user))
        {
            var detailFrom = from < DetailStart ? DetailStart : from;
            result.Source = "detail";
            result.DetailFrom = DateTime.SpecifyKind(detailFrom, DateTimeKind.Utc);
            rows = await DetailEndpointsAsync(detailFrom, to, app, endpoint, status, user, ct);
        }
        else
        {
            var appKey = app ?? TelemetryApp.Unknown;
            var daily = await _db.AppRouteDaily.AsNoTracking()
                .Where(r => r.Kind == TelemetryRouteKind.Endpoint && r.App == appKey && r.Day >= from && r.Day <= to
                    && (endpoint == null || r.Route == endpoint))
                .ToListAsync(ct);
            var clientErrors = (await _db.AppEndpointStatusDaily.AsNoTracking()
                    .Where(s => s.Day >= from && s.Day <= to && s.StatusCode >= 400 && s.StatusCode < 500
                        && (app == null || s.App == app) && (endpoint == null || s.Route == endpoint))
                    .GroupBy(s => s.Route)
                    .Select(g => new { Route = g.Key, Count = g.Sum(x => x.Count) })
                    .ToListAsync(ct))
                .ToDictionary(x => x.Route, x => x.Count);
            rows = MergeEndpointDays(daily, clientErrors);
        }

        var allMs = rows.Sum(r => r.TotalMs);
        foreach (var r in rows) r.ShareOfTotal = allMs <= 0 ? 0 : (double)r.TotalMs / allMs;

        result.TotalRequests = rows.Sum(r => r.Requests);
        result.TotalErrors = rows.Sum(r => r.Errors);
        result.TotalMs = allMs;
        // A p95 from a handful of calls is noise: "slowest" lists ask for a floor; totals above keep every row.
        if (minRequests is > 1) rows = rows.Where(r => r.Requests >= minRequests.Value).ToList();
        result.Total = rows.Count;
        result.Items = SortEndpoints(rows, sort).Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return result;
    }

    /// <summary>
    /// Folds daily AppRouteDaily endpoint rows into one row per endpoint. Range percentiles come from
    /// the summed histograms (exact copy of the day's figures when the range holds one day); days
    /// rolled up before V45 (no histogram) fall back to the hits-weighted daily p95 / avg.
    /// </summary>
    public static List<DevEndpointRowDto> MergeEndpointDays(IEnumerable<AppRouteDaily> daily, IReadOnlyDictionary<string, int>? clientErrors = null)
    {
        var result = new List<DevEndpointRowDto>();
        foreach (var g in daily.GroupBy(r => r.Route))
        {
            var days = g.ToList();
            var requests = days.Sum(d => d.Hits);
            if (requests == 0) continue;

            long total = days.Sum(d => d.TotalDurationMs > 0 || d.DurationHistogram is not null ? d.TotalDurationMs : (long)d.AvgDurationMs * d.Hits);
            var max = days.Max(d => d.MaxDurationMs > 0 ? d.MaxDurationMs : d.P95DurationMs);
            var errors = days.Sum(d => d.Errors);
            var row = new DevEndpointRowDto
            {
                Endpoint = g.Key,
                Requests = requests,
                Errors = errors,
                ErrorRate = TelemetryStats.Rate(errors, requests),
                ClientErrors = clientErrors is not null && clientErrors.TryGetValue(g.Key, out var ce) ? ce : 0,
                TotalMs = total,
                AvgMs = (int)Math.Round((double)total / requests),
                MaxMs = max
            };

            var withHistogram = days.Where(d => d.DurationHistogram is { Length: > 0 }).ToList();
            if (days.Count == 1 && withHistogram.Count == 1)
            {
                var d = days[0];
                row.P50Ms = d.P50DurationMs;
                row.P95Ms = d.P95DurationMs;
                row.P99Ms = d.P99DurationMs;
                row.Exact = true;
            }
            else if (withHistogram.Count > 0)
            {
                var h = new int[TelemetryStats.BucketCount];
                foreach (var d in withHistogram) TelemetryStats.AddInto(h, d.DurationHistogram);
                row.P50Ms = TelemetryStats.PercentileFromHistogram(h, 0.50, max);
                row.P95Ms = TelemetryStats.PercentileFromHistogram(h, 0.95, max);
                row.P99Ms = TelemetryStats.PercentileFromHistogram(h, 0.99, max);
            }
            else
            {
                // Only pre-V45 days: the weighted daily p95 is the best figure available.
                var p95 = (int)Math.Round(days.Sum(d => (double)d.P95DurationMs * d.Hits) / requests);
                row.P95Ms = p95;
                row.P50Ms = row.AvgMs;
                row.P99Ms = Math.Max(p95, max);
            }
            result.Add(row);
        }
        return result;
    }

    public static IEnumerable<DevEndpointRowDto> SortEndpoints(IEnumerable<DevEndpointRowDto> rows, string? sort) =>
        (sort ?? "p95").Trim().ToLowerInvariant() switch
        {
            "total" => rows.OrderByDescending(r => r.TotalMs).ThenByDescending(r => r.Requests),
            "requests" => rows.OrderByDescending(r => r.Requests).ThenBy(r => r.Endpoint),
            "errors" => rows.OrderByDescending(r => r.Errors).ThenByDescending(r => r.Requests),
            "errorrate" => rows.OrderByDescending(r => r.ErrorRate).ThenByDescending(r => r.Errors),
            "p99" => rows.OrderByDescending(r => r.P99Ms).ThenByDescending(r => r.Requests),
            "max" => rows.OrderByDescending(r => r.MaxMs).ThenByDescending(r => r.Requests),
            "avg" => rows.OrderByDescending(r => r.AvgMs).ThenByDescending(r => r.Requests),
            _ => rows.OrderByDescending(r => r.P95Ms).ThenByDescending(r => r.Requests)
        };

    private sealed class DetailRow
    {
        public string Endpoint { get; set; } = "";
        public int Requests { get; set; }
        public int Errors { get; set; }
        public int ClientErrors { get; set; }
        public long TotalMs { get; set; }
        public int MaxMs { get; set; }
        public double? P50 { get; set; }
        public double? P95 { get; set; }
        public double? P99 { get; set; }
    }

    /// <summary>Exact per-endpoint figures from the raw log (percentile_cont), for user / status filters.</summary>
    private async Task<List<DevEndpointRowDto>> DetailEndpointsAsync(DateTime from, DateTime to, TelemetryApp? app, string? endpoint,
        string? status, string? user, CancellationToken ct)
    {
        var (where, parameters) = DetailWhere(from, to, app, endpoint, status, user);
        var sql = $@"SELECT (""Method"" || ' ' || ""Path"") AS ""Endpoint"",
       COUNT(*)::int AS ""Requests"",
       SUM(CASE WHEN ""StatusCode"" >= 500 THEN 1 ELSE 0 END)::int AS ""Errors"",
       SUM(CASE WHEN ""StatusCode"" BETWEEN 400 AND 499 THEN 1 ELSE 0 END)::int AS ""ClientErrors"",
       COALESCE(SUM(""DurationMs""), 0)::bigint AS ""TotalMs"",
       COALESCE(MAX(""DurationMs""), 0) AS ""MaxMs"",
       percentile_cont(0.5) WITHIN GROUP (ORDER BY ""DurationMs"") AS ""P50"",
       percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") AS ""P95"",
       percentile_cont(0.99) WITHIN GROUP (ORDER BY ""DurationMs"") AS ""P99""
FROM ""AppRequestLogs""
WHERE {where}
GROUP BY ""Method"", ""Path""";
        var rows = await _db.Database.SqlQueryRaw<DetailRow>(sql, parameters.ToArray<object>()).ToListAsync(ct);
        return rows.Where(r => r.Requests > 0).Select(r => new DevEndpointRowDto
        {
            Endpoint = r.Endpoint,
            Requests = r.Requests,
            Errors = r.Errors,
            ErrorRate = TelemetryStats.Rate(r.Errors, r.Requests),
            ClientErrors = r.ClientErrors,
            TotalMs = r.TotalMs,
            AvgMs = (int)Math.Round((double)r.TotalMs / r.Requests),
            MaxMs = r.MaxMs,
            P50Ms = (int)Math.Round(r.P50 ?? 0),
            P95Ms = (int)Math.Round(r.P95 ?? 0),
            P99Ms = (int)Math.Round(r.P99 ?? 0),
            Exact = true
        }).ToList();
    }

    private static (string Where, List<NpgsqlParameter> Parameters) DetailWhere(DateTime from, DateTime to, TelemetryApp? app,
        string? endpoint, string? status, string? user)
    {
        var parts = new List<string> { @"""At"" >= @from", @"""At"" < @to" };
        var ps = new List<NpgsqlParameter>
        {
            new("from", from),
            new("to", to.AddDays(1))
        };
        if (app is TelemetryApp a)
        {
            parts.Add(@"""App"" = @app");
            ps.Add(new NpgsqlParameter("app", (int)a));
        }
        if (TelemetryStats.StatusRange(status) is { } range)
        {
            parts.Add(@"""StatusCode"" BETWEEN @smin AND @smax");
            ps.Add(new NpgsqlParameter("smin", range.Min));
            ps.Add(new NpgsqlParameter("smax", range.Max));
        }
        if (!string.IsNullOrWhiteSpace(user))
        {
            parts.Add(@"""UserName"" ILIKE @user ESCAPE '\'");
            ps.Add(new NpgsqlParameter("user", LikeContains(user)));
        }
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var (method, path) = SplitEndpoint(endpoint);
            parts.Add(@"""Method"" = @method AND ""Path"" = @path");
            ps.Add(new NpgsqlParameter("method", method));
            ps.Add(new NpgsqlParameter("path", path));
        }
        return (string.Join(" AND ", parts), ps);
    }

    /// <summary>"%term%" with %, _ and \ escaped (ESCAPE '\').</summary>
    public static string LikeContains(string term) =>
        "%" + term.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";

    public static (string Method, string Path) SplitEndpoint(string endpoint)
    {
        var e = endpoint.Trim();
        var space = e.IndexOf(' ');
        return space < 0 ? ("", e) : (e[..space], e[(space + 1)..]);
    }

    private IQueryable<AppRequestLog> RawRequests(DateTime from, DateTime to, TelemetryApp? app, string? endpoint, string? status, string? user)
    {
        var end = to.AddDays(1);
        var q = _db.AppRequestLogs.AsNoTracking().Where(r => r.At >= from && r.At < end);
        if (app is TelemetryApp a) q = q.Where(r => r.App == a);
        if (TelemetryStats.StatusRange(status) is { } range) q = q.Where(r => r.StatusCode >= range.Min && r.StatusCode <= range.Max);
        if (!string.IsNullOrWhiteSpace(user))
        {
            var pattern = LikeContains(user);
            q = q.Where(r => r.UserName != null && EF.Functions.ILike(r.UserName, pattern, @"\"));
        }
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var (method, path) = SplitEndpoint(endpoint);
            q = q.Where(r => r.Method == method && r.Path == path);
        }
        return q;
    }

    public async Task<PageResult<DevSlowRequestDto>> SlowRequestsAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, string? endpoint,
        string? status, string? user, int? pageArg, int? pageSizeArg, CancellationToken ct)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var page = Math.Max(1, pageArg ?? 1);
        var pageSize = Math.Clamp(pageSizeArg ?? DefaultPageSize, 1, MaxPageSize);
        var q = RawRequests(from, to, app, endpoint, status, user);

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(r => r.DurationMs).ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(r => new DevSlowRequestDto
            {
                Id = r.Id,
                At = r.At,
                Method = r.Method,
                Path = r.Path,
                StatusCode = r.StatusCode,
                DurationMs = r.DurationMs,
                UserName = r.UserName,
                Role = r.Role,
                App = r.App,
                AppVersion = r.AppVersion,
                TraceId = r.TraceId
            })
            .ToListAsync(ct);
        foreach (var i in items) i.At = DateTime.SpecifyKind(i.At, DateTimeKind.Utc);
        return new PageResult<DevSlowRequestDto> { Items = items, Total = total, Page = page, PageSize = pageSize };
    }

    public async Task<DevErrorBreakdownDto> ErrorBreakdownAsync(DateTime? fromArg, DateTime? toArg, TelemetryApp? app, string? endpoint,
        string? status, string? user, CancellationToken ct)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var range = TelemetryStats.StatusRange(status) ?? (400, 599);
        var dto = new DevErrorBreakdownDto { From = DateTime.SpecifyKind(from, DateTimeKind.Utc), To = DateTime.SpecifyKind(to, DateTimeKind.Utc) };

        List<(string Endpoint, int Status, int Count)> pairs;
        Dictionary<string, int> totals;
        if (!string.IsNullOrWhiteSpace(user))
        {
            var detailFrom = from < DetailStart ? DetailStart : from;
            dto.Source = "detail";
            var all = RawRequests(detailFrom, to, app, endpoint, null, user);
            pairs = (await all.Where(r => r.StatusCode >= range.Min && r.StatusCode <= range.Max)
                    .GroupBy(r => new { r.Method, r.Path, r.StatusCode })
                    .Select(g => new { g.Key.Method, g.Key.Path, g.Key.StatusCode, Count = g.Count() })
                    .ToListAsync(ct))
                .Select(x => ($"{x.Method} {x.Path}", x.StatusCode, x.Count)).ToList();
            totals = (await all.GroupBy(r => new { r.Method, r.Path }).Select(g => new { g.Key.Method, g.Key.Path, Count = g.Count() }).ToListAsync(ct))
                .ToDictionary(x => $"{x.Method} {x.Path}", x => x.Count);
        }
        else
        {
            var q = _db.AppEndpointStatusDaily.AsNoTracking()
                .Where(s => s.Day >= from && s.Day <= to && (app == null || s.App == app) && (endpoint == null || s.Route == endpoint));
            pairs = (await q.Where(s => s.StatusCode >= range.Min && s.StatusCode <= range.Max)
                    .GroupBy(s => new { s.Route, s.StatusCode })
                    .Select(g => new { g.Key.Route, g.Key.StatusCode, Count = g.Sum(x => x.Count) })
                    .ToListAsync(ct))
                .Select(x => (x.Route, x.StatusCode, x.Count)).ToList();
            totals = (await q.GroupBy(s => s.Route).Select(g => new { Route = g.Key, Count = g.Sum(x => x.Count) }).ToListAsync(ct))
                .ToDictionary(x => x.Route, x => x.Count);
        }

        dto.ByStatus = pairs.GroupBy(p => p.Status)
            .Select(g => new DevStatusTotalDto { StatusCode = g.Key, Count = g.Sum(x => x.Count) })
            .OrderByDescending(s => s.Count).ThenBy(s => s.StatusCode).ToList();
        dto.Rows = pairs
            .OrderByDescending(p => p.Count).ThenBy(p => p.Endpoint).ThenBy(p => p.Status)
            .Take(100)
            .Select(p => new DevStatusRowDto
            {
                Endpoint = p.Endpoint,
                StatusCode = p.Status,
                Count = p.Count,
                ShareOfEndpoint = TelemetryStats.Rate(p.Count, totals.GetValueOrDefault(p.Endpoint))
            })
            .ToList();
        return dto;
    }

    public async Task<DevTrendDto> TrendAsync(string endpoint, DateTime? fromArg, DateTime? toArg, TelemetryApp? app, CancellationToken ct)
    {
        var (from, to) = TelemetryStats.DayRange(fromArg, toArg, Today);
        var appKey = app ?? TelemetryApp.Unknown;
        var key = endpoint.Trim();
        var rows = await _db.AppRouteDaily.AsNoTracking()
            .Where(r => r.Kind == TelemetryRouteKind.Endpoint && r.App == appKey && r.Route == key && r.Day >= from && r.Day <= to)
            .ToListAsync(ct);
        var byDay = rows.GroupBy(r => r.Day.Date).ToDictionary(g => g.Key, g => g.First());

        var dto = new DevTrendDto { Endpoint = key, From = DateTime.SpecifyKind(from, DateTimeKind.Utc), To = DateTime.SpecifyKind(to, DateTimeKind.Utc) };
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            byDay.TryGetValue(d, out var r);
            dto.Points.Add(new DevTrendPointDto
            {
                Day = DateTime.SpecifyKind(d, DateTimeKind.Utc),
                Requests = r?.Hits ?? 0,
                Errors = r?.Errors ?? 0,
                AvgMs = r?.AvgDurationMs ?? 0,
                P50Ms = r?.P50DurationMs ?? 0,
                P95Ms = r?.P95DurationMs ?? 0,
                P99Ms = r?.P99DurationMs ?? 0,
                MaxMs = r?.MaxDurationMs ?? 0
            });
        }
        return dto;
    }

    public async Task<List<string>> EndpointNamesAsync(string? q, CancellationToken ct)
    {
        var since = Today.AddDays(-89);
        var query = _db.AppRouteDaily.AsNoTracking()
            .Where(r => r.Kind == TelemetryRouteKind.Endpoint && r.App == TelemetryApp.Unknown && r.Day >= since);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = LikeContains(q);
            query = query.Where(r => EF.Functions.ILike(r.Route, pattern, @"\"));
        }
        return await query.GroupBy(r => r.Route)
            .Select(g => new { Route = g.Key, Hits = g.Sum(x => x.Hits) })
            .OrderByDescending(x => x.Hits).ThenBy(x => x.Route)
            .Take(500)
            .Select(x => x.Route)
            .ToListAsync(ct);
    }
}
