using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Telemetry;
using SPIC.Core.Entities;
using SPIC.MauiBlazorApp.Shared.Components.Metrics;

namespace SPIC.RegressionHarness;

/// <summary>
/// Usage Summary + Developer Metrics (2026-12-13, V45_MetricsAnalytics): percentiles, duration
/// histograms, the day rollup's new per-user / per-status rows, range merging of endpoint rows,
/// active-user counts and trends, and the friendly page names. InMemory database (no PostgreSQL),
/// so the raw-SQL "detail" path is covered by the local API walk, not here.
/// </summary>
internal static class MetricsAnalyticsTests
{
    public static void Run()
    {
        Console.WriteLine("MetricsAnalyticsTests");
        Console.WriteLine("---------------------");

        Percentiles();
        Histograms();
        HelperRules();
        MergeEndpointDays();
        ComputeDayRollup().GetAwaiter().GetResult();
        OverviewAndUsers().GetAwaiter().GetResult();
        EndpointRankingFloor().GetAwaiter().GetResult();
        PageNames();
        Console.WriteLine();
    }

    private static AppDbContext Db() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("metrics-" + Guid.NewGuid()).Options);

    private sealed class Monitor : IOptionsMonitor<TelemetryOptions>
    {
        public TelemetryOptions CurrentValue { get; } = new();
        public TelemetryOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<TelemetryOptions, string?> listener) => null;
    }

    // ------------------------------------------------------------------ percentiles

    private static void Percentiles()
    {
        var oneToHundred = Enumerable.Range(1, 100).ToList();
        Check.Equal("percentile_cont p95 of 1..100 is 95 (95.05 rounded)", 95, TelemetryAggregator.Percentile(oneToHundred, 0.95));
        Check.Equal("percentile_cont p99 of 1..100 is 99", 99, TelemetryAggregator.Percentile(oneToHundred, 0.99));
        Check.Equal("percentile_cont p50 of 10,20,30,40 interpolates to 25", 25, TelemetryAggregator.Percentile(new List<int> { 40, 10, 30, 20 }, 0.5));
        Check.Equal("percentile of a single value is that value", 7, TelemetryAggregator.Percentile(new List<int> { 7 }, 0.99));
        Check.Equal("percentile of no values is 0", 0, TelemetryAggregator.Percentile(new List<int>(), 0.95));
        Check.Equal("percentile p100 is the max", 100, TelemetryAggregator.Percentile(oneToHundred, 1.0));
    }

    private static void Histograms()
    {
        Check.Equal("bucket: 0 ms -> first bucket", 0, TelemetryStats.BucketOf(0));
        Check.Equal("bucket: 10 ms is inclusive upper bound of the first bucket", 0, TelemetryStats.BucketOf(10));
        Check.Equal("bucket: 11 ms -> second bucket", 1, TelemetryStats.BucketOf(11));
        Check.Equal("bucket: 60 000 ms -> last bounded bucket", TelemetryStats.BucketUpperMs.Length - 1, TelemetryStats.BucketOf(60000));
        Check.Equal("bucket: above 60 s -> open bucket", TelemetryStats.BucketCount - 1, TelemetryStats.BucketOf(90000));
        Check.Equal("bucket: negative clamps to first", 0, TelemetryStats.BucketOf(-5));

        var durations = Enumerable.Range(1, 1000).ToList();
        var h = TelemetryStats.Histogram(durations);
        Check.Equal("histogram counts every value", 1000, h.Sum());

        foreach (var (f, label) in new[] { (0.5, "p50"), (0.95, "p95"), (0.99, "p99") })
        {
            var exact = TelemetryAggregator.Percentile(durations, f);
            var est = TelemetryStats.PercentileFromHistogram(h, f, 1000);
            var err = Math.Abs(est - exact) / (double)exact;
            Check.That($"histogram {label} of 1..1000 ms within 12 % of exact ({est} vs {exact})", err <= 0.12);
        }

        Check.Equal("histogram percentile of empty is 0", 0, TelemetryStats.PercentileFromHistogram(new int[TelemetryStats.BucketCount], 0.95, 0));
        var slow = TelemetryStats.Histogram(new[] { 70000, 80000 });
        Check.That("open bucket p99 capped at the real max", TelemetryStats.PercentileFromHistogram(slow, 0.99, 80000) <= 80000);
        var one = TelemetryStats.Histogram(new[] { 120 });
        Check.That("single 120 ms request: p50 between bucket bounds 100..120",
            TelemetryStats.PercentileFromHistogram(one, 0.5, 120) is >= 100 and <= 120);

        var a = TelemetryStats.Histogram(new[] { 5, 50, 500 });
        var b = TelemetryStats.Histogram(new[] { 5000, 50 });
        var merged = new int[TelemetryStats.BucketCount];
        TelemetryStats.AddInto(merged, a);
        TelemetryStats.AddInto(merged, b);
        TelemetryStats.AddInto(merged, null);
        Check.That("summed day histograms equal the histogram of all values",
            merged.SequenceEqual(TelemetryStats.Histogram(new[] { 5, 50, 500, 5000, 50 })));
    }

    private static void HelperRules()
    {
        Check.Equal("trend: 12 vs 10 is +20 %", 20, TelemetryStats.TrendPercent(12, 10));
        Check.Equal("trend: 5 vs 10 is -50 %", -50, TelemetryStats.TrendPercent(5, 10));
        Check.Equal("trend: nothing before -> null", (int?)null, TelemetryStats.TrendPercent(5, 0));
        Check.Equal("rate: 0 requests -> 0", 0.0, TelemetryStats.Rate(3, 0));
        Check.Equal("status class 499 is 4xx", "4xx", TelemetryStats.StatusClass(499));
        Check.Equal("status filter 'errors' = 400..599", (400, 599), TelemetryStats.StatusRange("errors")!.Value);
        Check.Equal("status filter unknown = none", ((int, int)?)null, TelemetryStats.StatusRange("bogus"));

        var today = new DateTime(2026, 12, 13);
        var (f1, t1) = TelemetryStats.DayRange(null, null, today);
        Check.That("range default: last 30 days ending today", f1 == today.AddDays(-29) && t1 == today);
        var (f2, t2) = TelemetryStats.DayRange(today.AddDays(5), today.AddDays(9), today);
        Check.That("range: future dates clamp to today", f2 == today && t2 == today);
        var (f3, _) = TelemetryStats.DayRange(today.AddYears(-3), today, today);
        Check.Equal("range: at most 400 days", today.AddDays(-399), f3);

        Check.Equal("ILIKE term escapes % _ and backslash", @"%a\%b\_c\\%", MetricsAnalyticsService.LikeContains(@"a%b_c\"));
        Check.Equal("endpoint split", ("GET", "api/Lab/batches/{id}"), MetricsAnalyticsService.SplitEndpoint("GET api/Lab/batches/{id}"));
        Check.That("detail needed for status or user filter only",
            MetricsAnalyticsService.NeedsDetail("5xx", null) && MetricsAnalyticsService.NeedsDetail(null, "ram")
            && !MetricsAnalyticsService.NeedsDetail(null, " ") && !MetricsAnalyticsService.NeedsDetail("", null));
    }

    // ------------------------------------------------------------------ range merge of endpoint rows

    private static AppRouteDaily Day(DateTime day, string route, params int[] durations) => new()
    {
        Day = day,
        Kind = TelemetryRouteKind.Endpoint,
        Route = route,
        Hits = durations.Length,
        AvgDurationMs = TelemetryAggregator.Average(durations.ToList()),
        P50DurationMs = TelemetryAggregator.Percentile(durations.ToList(), 0.5),
        P95DurationMs = TelemetryAggregator.Percentile(durations.ToList(), 0.95),
        P99DurationMs = TelemetryAggregator.Percentile(durations.ToList(), 0.99),
        MaxDurationMs = durations.Max(),
        TotalDurationMs = durations.Sum(d => (long)d),
        DurationHistogram = TelemetryStats.Histogram(durations)
    };

    private static void MergeEndpointDays()
    {
        var d1 = new DateTime(2026, 12, 1);
        var single = MetricsAnalyticsService.MergeEndpointDays(new[] { Day(d1, "GET api/a", 10, 20, 30, 40, 1000) }).Single();
        Check.That("one day: exact figures passed through", single.Exact && single.P50Ms == 30 && single.MaxMs == 1000 && single.Requests == 5);
        Check.Equal("one day: total time = sum of durations", 1100L, single.TotalMs);
        Check.Equal("one day: avg = total / requests", 220, single.AvgMs);

        var two = MetricsAnalyticsService.MergeEndpointDays(new[]
        {
            Day(d1, "GET api/a", 100, 100, 100),
            Day(d1.AddDays(1), "GET api/a", 2000),
            Day(d1, "POST api/b", 50)
        });
        var a = two.Single(r => r.Endpoint == "GET api/a");
        Check.That("two days: requests summed, total summed, max kept", a.Requests == 4 && a.TotalMs == 2300 && a.MaxMs == 2000);
        Check.That("two days: estimated, not exact", !a.Exact);
        Check.That("two days: p50 from merged histogram sits in the 100 ms bucket", a.P50Ms is > 75 and <= 100);
        Check.That("two days: p99 lands in the slow bucket, capped at max", a.P99Ms is > 1500 and <= 2000);
        Check.Equal("each endpoint is its own row", 2, two.Count);

        var legacy = new AppRouteDaily { Day = d1, Kind = TelemetryRouteKind.Endpoint, Route = "GET api/old", Hits = 10, AvgDurationMs = 50, P95DurationMs = 200, Errors = 1 };
        var legacy2 = new AppRouteDaily { Day = d1.AddDays(1), Kind = TelemetryRouteKind.Endpoint, Route = "GET api/old", Hits = 30, AvgDurationMs = 50, P95DurationMs = 100 };
        var old = MetricsAnalyticsService.MergeEndpointDays(new[] { legacy, legacy2 }).Single();
        Check.Equal("pre-V45 days: p95 = hits-weighted daily p95", 125, old.P95Ms);
        Check.Equal("pre-V45 days: total time from avg x hits", 2000L, old.TotalMs);
        Check.Equal("pre-V45 days: error rate", 0.025, old.ErrorRate);

        var sorted = MetricsAnalyticsService.SortEndpoints(two, "total").First();
        Check.Equal("sort total puts the most time consumed first", "GET api/a", sorted.Endpoint);
        var byReq = MetricsAnalyticsService.SortEndpoints(new[] { a, two.Single(r => r.Endpoint == "POST api/b") }, "requests").Last();
        Check.Equal("sort requests: fewest last", "POST api/b", byReq.Endpoint);
    }

    // ------------------------------------------------------------------ day rollup

    private static async Task ComputeDayRollup()
    {
        await using var db = Db();
        var day = new DateTime(2026, 12, 10);
        db.AppRequestLogs.AddRange(
            new AppRequestLog { At = day.AddHours(1), Method = "GET", Path = "api/x", StatusCode = 200, DurationMs = 100, UserId = "u1", UserName = "ravi", Role = "MDO", App = TelemetryApp.Android },
            new AppRequestLog { At = day.AddHours(2), Method = "GET", Path = "api/x", StatusCode = 500, DurationMs = 300, UserId = "u1", UserName = "ravi", Role = "MDO", App = TelemetryApp.Android },
            new AppRequestLog { At = day.AddHours(3), Method = "GET", Path = "api/x", StatusCode = 404, DurationMs = 900, UserId = "u2", UserName = "anu", Role = "RM", App = TelemetryApp.Web },
            new AppRequestLog { At = day.AddHours(4), Method = "POST", Path = "api/login", StatusCode = 200, DurationMs = 50, App = TelemetryApp.Web },
            new AppRequestLog { At = day.AddDays(1), Method = "GET", Path = "api/x", StatusCode = 200, DurationMs = 5, UserId = "u3", App = TelemetryApp.Web });
        db.AppPageViews.AddRange(
            new AppPageView { At = day.AddHours(1), Route = "/Farmers", UserId = "u1", UserName = "ravi", Role = "MDO", App = TelemetryApp.Android },
            new AppPageView { At = day.AddHours(5), Route = "/Farmers", UserId = "u1", UserName = "ravi", Role = "MDO", App = TelemetryApp.Android },
            new AppPageView { At = day.AddHours(6), Route = "/Activities", UserId = "u1", UserName = "ravi", Role = "MDO", App = TelemetryApp.Web },
            new AppPageView { At = day.AddHours(2), Route = "/login", App = TelemetryApp.Web });
        await db.SaveChangesAsync();

        var r = await TelemetryAggregator.ComputeDayAsync(db, day, CancellationToken.None);

        var x = r.Routes.Single(t => t.App == TelemetryApp.Unknown && t.Kind == TelemetryRouteKind.Endpoint && t.Route == "GET api/x");
        Check.That("rollup: endpoint all-apps row counts only that day", x.Hits == 3);
        Check.That("rollup: p50 / p99 / max / total", x.P50DurationMs == 300 && x.P99DurationMs == 888 && x.MaxDurationMs == 900 && x.TotalDurationMs == 1300);
        Check.Equal("rollup: histogram holds every request", 3, x.DurationHistogram!.Sum());
        Check.That("rollup: page rows carry no histogram",
            r.Routes.Where(t => t.Kind == TelemetryRouteKind.Page).All(t => t.DurationHistogram is null));

        Check.Equal("rollup: one status row per (app, endpoint, status)", 4, r.Statuses.Count);
        Check.That("rollup: 404 counted on the web app", r.Statuses.Any(s => s.StatusCode == 404 && s.App == TelemetryApp.Web && s.Count == 1));

        Check.Equal("rollup: user-days only for signed-in users, per app", 3, r.UserDays.Count);
        var ravi = r.UserDays.Single(u => u.UserId == "u1" && u.App == TelemetryApp.Android);
        Check.That("rollup: user-day counts requests and page views", ravi.Requests == 2 && ravi.PageViews == 2 && ravi.Role == "MDO" && ravi.UserName == "ravi");
        Check.Equal("rollup: user-day LastAt = latest activity", day.AddHours(5), ravi.LastAt);

        var farmers = r.UserRoutes.Single(u => u.UserId == "u1" && u.Route == "/Farmers");
        Check.That("rollup: user-page hits and last visit", farmers.Hits == 2 && farmers.LastAt == day.AddHours(5));
        Check.That("rollup: anonymous page views are not per-user rows", r.UserRoutes.All(u => u.Route != "/login"));
    }

    // ------------------------------------------------------------------ overview + users (rollup tables)

    private static async Task OverviewAndUsers()
    {
        await using var db = Db();
        var today = DateTime.UtcNow.Date;
        void UserDay(int daysAgo, string id, TelemetryApp app, string role, int views, int hour = 9) =>
            db.AppUserDaily.Add(new AppUserDaily
            {
                Day = today.AddDays(-daysAgo), App = app, UserId = id, UserName = id, Role = role,
                PageViews = views, Requests = views * 3, LastAt = today.AddDays(-daysAgo).AddHours(hour)
            });

        UserDay(0, "u1", TelemetryApp.Android, "MDO", 5);
        UserDay(0, "u1", TelemetryApp.Web, "MDO", 1, 10);       // same person, second device today
        UserDay(0, "u2", TelemetryApp.Web, "RM", 2);
        UserDay(1, "u3", TelemetryApp.Android, "MDO", 4);       // yesterday only
        UserDay(3, "u1", TelemetryApp.Android, "RM", 2);        // older day, older role
        UserDay(10, "u4", TelemetryApp.iOS, "RMD", 1);          // previous 7-day window
        UserDay(40, "u5", TelemetryApp.Android, "MDO", 1);      // previous 30-day window
        db.AppUserRouteDaily.AddRange(
            new AppUserRouteDaily { Day = today, App = TelemetryApp.Android, UserId = "u1", Route = "/Farmers", Hits = 4, LastAt = today.AddHours(9) },
            new AppUserRouteDaily { Day = today, App = TelemetryApp.Web, UserId = "u1", Route = "/Activities", Hits = 1, LastAt = today.AddHours(10) },
            new AppUserRouteDaily { Day = today.AddDays(-3), App = TelemetryApp.Android, UserId = "u1", Route = "/Farmers", Hits = 2, LastAt = today.AddDays(-3) },
            new AppUserRouteDaily { Day = today, App = TelemetryApp.Web, UserId = "u2", Route = "/Activities", Hits = 2, LastAt = today.AddHours(8) });
        await db.SaveChangesAsync();

        var svc = new MetricsAnalyticsService(db, new Monitor());
        var o = await svc.OverviewAsync(today.AddDays(-6), today, null, CancellationToken.None);
        Check.Equal("overview: today counts each person once across devices", 2, o.Today.Users);
        Check.Equal("overview: yesterday is the comparison for today", 1, o.Today.Previous);
        Check.Equal("overview: today trend +100 %", 100, o.Today.ChangePercent);
        Check.Equal("overview: last 7 days distinct people", 3, o.Last7Days.Users);
        Check.Equal("overview: previous 7 days", 1, o.Last7Days.Previous);
        Check.Equal("overview: last 30 days distinct people", 4, o.Last30Days.Users);
        Check.Equal("overview: previous 30 days", 1, o.Last30Days.Previous);
        Check.Equal("overview: one daily point per day of the range", 7, o.Daily.Count);
        Check.Equal("overview: today's point = 2 people", 2, o.Daily.Last().ActiveUsers);
        Check.Equal("overview: page views summed over the range", 14, o.PageViews);
        Check.That("overview: role = latest role per person (u1 MDO now, was RM)",
            o.ByRole.Single(s => s.Key == "MDO").Users == 2 && o.ByRole.Single(s => s.Key == "RM").Users == 1);
        Check.That("overview: platform counts a two-device person under both",
            o.ByPlatform.Single(p => p.App == TelemetryApp.Web).Users == 2 && o.ByPlatform.Single(p => p.App == TelemetryApp.Android).Users == 2);

        var android = await svc.OverviewAsync(today.AddDays(-6), today, TelemetryApp.Android, CancellationToken.None);
        Check.Equal("overview: device filter (Android today)", 1, android.Today.Users);

        var users = await svc.UsersAsync(today.AddDays(-6), today, null, null, null, 1, 2, CancellationToken.None);
        Check.Equal("users: total people in range", 3, users.Total);
        Check.Equal("users: paged", 2, users.Items.Count);
        Check.Equal("users: last active first", "u1", users.Items[0].UserId);
        Check.Equal("users: top page = most visits in range", "/Farmers", users.Items[0].TopPage);
        Check.Equal("users: active days counted once across devices", 2, users.Items[0].ActiveDays);
        Check.That("users: both devices listed", users.Items[0].Platforms.SequenceEqual(new[] { TelemetryApp.Web, TelemetryApp.Android }));
        var rms = await svc.UsersAsync(today.AddDays(-6), today, null, "RM", null, 1, 20, CancellationToken.None);
        Check.That("users: role filter uses the latest role", rms.Items.Select(i => i.UserId).SequenceEqual(new[] { "u2" }));

        var pages = await svc.PagesAsync(today.AddDays(-6), today, null, CancellationToken.None);
        var farmers = pages.Single(p => p.Route == "/Farmers");
        Check.That("pages: visits summed, people distinct", farmers.Visits == 6 && farmers.Users == 1);
        Check.That("pages: most visits first", pages[0].Route == "/Farmers");

        var detail = await svc.UserAsync("u1", today.AddDays(-6), today, null, CancellationToken.None);
        Check.That("person: pages listed with days used", detail!.Pages.Single(p => p.Route == "/Farmers").Days == 2);
        Check.Equal("person: unknown id -> null", null, await svc.UserAsync("nobody", today, today, null, CancellationToken.None));
    }

    private static async Task EndpointRankingFloor()
    {
        await using var db = Db();
        var today = DateTime.UtcNow.Date;
        AppRouteDaily Day(string route, int hits, int p95) => new()
        {
            Day = today, Kind = TelemetryRouteKind.Endpoint, App = TelemetryApp.Unknown, Route = route, Hits = hits,
            P50DurationMs = p95 / 2, P95DurationMs = p95, P99DurationMs = p95, MaxDurationMs = p95, AvgDurationMs = p95 / 2,
            TotalDurationMs = (long)hits * (p95 / 2), DurationHistogram = TelemetryStats.Histogram(Enumerable.Repeat(p95 / 2, hits))
        };
        db.AppRouteDaily.AddRange(Day("GET api/rare", 3, 8000), Day("GET api/busy", 40, 900), Day("GET api/quick", 25, 50));
        await db.SaveChangesAsync();

        var svc = new MetricsAnalyticsService(db, new Monitor());
        var all = await svc.EndpointsAsync(today, today, null, null, null, null, "p95", 1, 10, CancellationToken.None);
        Check.Equal("endpoints: without a floor the rare endpoint leads p95", "GET api/rare", all.Items[0].Endpoint);
        var floored = await svc.EndpointsAsync(today, today, null, null, null, null, "p95", 1, 10, CancellationToken.None, minRequests: 20);
        Check.That("endpoints: minRequests drops endpoints with fewer calls from the list",
            floored.Items.Select(i => i.Endpoint).SequenceEqual(new[] { "GET api/busy", "GET api/quick" }));
        Check.Equal("endpoints: totals still count every call", 68, floored.TotalRequests);
    }

    // ------------------------------------------------------------------ page names

    private static void PageNames()
    {
        Check.Equal("page name: menu label for a menu route", "Usage Summary", MetricsPageNames.Friendly("/UsageSummary"));
        Check.Equal("page name: sub-route takes the menu label", "Developer Metrics", MetricsPageNames.Friendly("/DeveloperMetrics/{id}"));
        Check.Equal("page name: root is Home", "Home", MetricsPageNames.Friendly("/"));
        Check.Equal("page name: sub-page keeps its own part", "Help Desk › Field Force", MetricsPageNames.Friendly("/Help/field-force"));
        Check.Equal("page name: deeper sub-pages stay distinct", "Help Desk › Lab › Flow", MetricsPageNames.Friendly("/Help/lab/flow"));
        Check.Equal("page name: ids in the middle are skipped", "Publicity Request › Transfer", MetricsPageNames.Friendly("/PublicityRequest/{id}/transfer/{id}"));
        Check.Equal("page name: unknown route words", "Some New Page", MetricsPageNames.Friendly("/SomeNewPage/{id}"));
        Check.Equal("page name: dashes to words", "Farmer Requests", MetricsPageNames.Words("farmer-requests"));
        var notOpened = MetricsPageNames.NotOpened(new[] { "/UsageSummary" });
        Check.That("not opened: a visited menu page is excluded", notOpened.All(n => n.Href != "/UsageSummary"));
        Check.That("not opened: an unvisited menu page is listed", notOpened.Any(n => n.Href == "/DeveloperMetrics"));
    }
}
