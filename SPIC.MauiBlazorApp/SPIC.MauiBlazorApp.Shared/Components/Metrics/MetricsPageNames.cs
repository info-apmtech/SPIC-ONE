using System.Globalization;
using System.Text;
using SPIC.MauiBlazorApp.Shared.Services;

namespace SPIC.MauiBlazorApp.Shared.Components.Metrics;

/// <summary>
/// Plain names for recorded page routes on the Usage Summary page ("/Lab/Tracking/{id}" -> the menu
/// label of the longest menu link that is a prefix of it, plus the rest of the path without id
/// placeholders - "/Help/lab/flow" -> "Help Desk › Lab › Flow" - else the first path segment split into words). Also lists the menu pages nobody opened in a period. Pinned by
/// SPIC.RegressionHarness/MetricsAnalyticsTests.
/// </summary>
public static class MetricsPageNames
{
    private static readonly Lazy<List<(string Href, string Label)>> Menu = new(() =>
        ShellNavigation.Candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Href) && c.Href.StartsWith('/') && c.Href.Length > 1)
            .GroupBy(c => Normalise(c.Href), StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.First().Label))
            .OrderByDescending(x => x.Key.Length)
            .ToList());

    private static string Normalise(string href)
    {
        var q = href.IndexOfAny(new[] { '?', '#' });
        var path = (q >= 0 ? href[..q] : href).TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static bool IsPrefix(string prefix, string route) =>
        route.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || route.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Friendly name of a recorded route.</summary>
    public static string Friendly(string? route)
    {
        if (string.IsNullOrWhiteSpace(route)) return "Unknown page";
        var r = Normalise(route.Trim());
        if (r == "/") return "Home";

        foreach (var (href, label) in Menu.Value)
        {
            if (!IsPrefix(href, r)) continue;
            // "/Help/lab/flow" -> "Help Desk › Lab › Flow"; id placeholders ("{id}") add nothing.
            var rest = r[href.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(seg => !seg.StartsWith('{'))
                .Select(Words)
                .ToList();
            return rest.Count == 0 ? label : $"{label} › {string.Join(" › ", rest)}";
        }

        var parts = r.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(seg => !seg.StartsWith('{')).Select(Words).ToList();
        return parts.Count == 0 ? r : string.Join(" › ", parts);
    }

    /// <summary>"FarmerData" / "farmer-requests" -> "Farmer Data" / "Farmer Requests".</summary>
    public static string Words(string segment)
    {
        var sb = new StringBuilder();
        var text = segment.Replace('-', ' ').Replace('_', ' ');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (i > 0 && char.IsUpper(c) && char.IsLower(text[i - 1])) sb.Append(' ');
            sb.Append(c);
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Length == 0 ? w : char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..]);
        var result = string.Join(' ', words);
        return result.Length == 0 ? segment : result;
    }

    /// <summary>Menu pages (label, link) that none of <paramref name="visitedRoutes"/> falls under.</summary>
    public static List<(string Label, string Href)> NotOpened(IEnumerable<string> visitedRoutes)
    {
        var visited = visitedRoutes.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => Normalise(v.Trim())).ToList();
        return Menu.Value
            .Where(m => !visited.Any(v => IsPrefix(m.Href, v)))
            .Select(m => (m.Label, m.Href))
            .GroupBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
