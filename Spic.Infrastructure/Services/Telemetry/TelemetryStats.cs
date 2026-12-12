namespace Spic.Infrastructure.Services.Telemetry;

/// <summary>
/// Pure aggregation helpers for the usage-summary and developer-analysis pages (2026-12-13).
/// Percentiles over a single day are exact (TelemetryAggregator.Percentile on the raw durations).
/// Percentiles over a RANGE of days come from the per-day duration histograms summed together:
/// daily percentiles cannot be averaged into a true range percentile, but histograms add up exactly,
/// and interpolating inside the matching bucket is accurate to the bucket width (about +-12 % here).
/// Pinned by SPIC.RegressionHarness/MetricsAnalyticsTests.
/// </summary>
public static class TelemetryStats
{
    /// <summary>
    /// Upper bound (inclusive, ms) of every histogram bucket but the last; the last bucket is
    /// "above 60 s". Changing this list invalidates stored histograms: append only, never edit.
    /// </summary>
    public static readonly int[] BucketUpperMs =
    {
        10, 25, 50, 75, 100, 150, 200, 300, 400, 500, 750,
        1000, 1500, 2000, 3000, 5000, 7500, 10000, 15000, 30000, 60000
    };

    /// <summary>Number of buckets (the bounds plus the open "above 60 s" bucket).</summary>
    public static int BucketCount => BucketUpperMs.Length + 1;

    public static int BucketOf(int durationMs)
    {
        if (durationMs < 0) durationMs = 0;
        var i = Array.BinarySearch(BucketUpperMs, durationMs);
        return i >= 0 ? i : ~i;
    }

    public static int[] Histogram(IEnumerable<int> durations)
    {
        var h = new int[BucketCount];
        foreach (var d in durations) h[BucketOf(d)]++;
        return h;
    }

    /// <summary>Adds <paramref name="add"/> into <paramref name="into"/> (shorter / null arrays tolerated).</summary>
    public static void AddInto(int[] into, int[]? add)
    {
        if (add is null) return;
        var n = Math.Min(into.Length, add.Length);
        for (var i = 0; i < n; i++) into[i] += add[i];
    }

    /// <summary>
    /// Estimated percentile from a histogram: find the bucket holding the rank, interpolate linearly
    /// between its bounds. <paramref name="maxMs"/> (the largest duration actually seen) caps the
    /// open last bucket and any bucket above it, so p99 never exceeds the real maximum.
    /// 0 when the histogram is empty.
    /// </summary>
    public static int PercentileFromHistogram(int[] histogram, double fraction, int maxMs)
    {
        long total = 0;
        foreach (var c in histogram) total += c;
        if (total == 0) return 0;

        fraction = Math.Clamp(fraction, 0, 1);
        var rank = fraction * total; // the rank-th request, 0 < rank <= total
        long seen = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            var count = histogram[i];
            if (count == 0) continue;
            if (seen + count >= rank)
            {
                double lower = i == 0 ? 0 : BucketUpperMs[i - 1];
                double upper = i < BucketUpperMs.Length ? BucketUpperMs[i] : Math.Max(lower, maxMs);
                if (maxMs > 0) upper = Math.Min(upper, Math.Max(lower, maxMs));
                var within = (rank - seen) / count;
                return (int)Math.Round(lower + (upper - lower) * within);
            }
            seen += count;
        }
        return maxMs;
    }

    /// <summary>"2xx" .. "5xx" for 200..599; "other" otherwise (1xx, 499 counts as 4xx).</summary>
    public static string StatusClass(int statusCode) => statusCode switch
    {
        >= 200 and < 300 => "2xx",
        >= 300 and < 400 => "3xx",
        >= 400 and < 500 => "4xx",
        >= 500 and < 600 => "5xx",
        _ => "other"
    };

    /// <summary>Inclusive status bounds of a class filter ("2xx" -> 200..299); null = no filter.</summary>
    public static (int Min, int Max)? StatusRange(string? statusClass) => statusClass?.Trim().ToLowerInvariant() switch
    {
        "2xx" => (200, 299),
        "3xx" => (300, 399),
        "4xx" => (400, 499),
        "5xx" => (500, 599),
        "errors" => (400, 599),
        _ => null
    };

    /// <summary>Errors / requests, 0..1 (0 when there are no requests).</summary>
    public static double Rate(int part, int total) => total <= 0 ? 0 : (double)part / total;

    /// <summary>
    /// Change of <paramref name="current"/> against <paramref name="previous"/> in percent, rounded.
    /// Null when there is nothing to compare with (previous 0).
    /// </summary>
    public static int? TrendPercent(int current, int previous) =>
        previous <= 0 ? null : (int)Math.Round((current - previous) * 100.0 / previous);

    /// <summary>
    /// Inclusive UTC day range from the query (yyyy-MM-dd), clamped: to &lt;= today, from &lt;= to,
    /// at most <paramref name="maxDays"/> days. Defaults: the last <paramref name="defaultDays"/> days.
    /// </summary>
    public static (DateTime From, DateTime To) DayRange(DateTime? from, DateTime? to, DateTime today, int defaultDays = 30, int maxDays = 400)
    {
        today = today.Date;
        var end = (to?.Date ?? today);
        if (end > today) end = today;
        var start = from?.Date ?? end.AddDays(-(Math.Max(1, defaultDays) - 1));
        if (start > end) start = end;
        if ((end - start).TotalDays + 1 > maxDays) start = end.AddDays(-(maxDays - 1));
        return (start, end);
    }
}
