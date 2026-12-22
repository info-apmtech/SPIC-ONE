using System.Text;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Pages.PannaiSeithi;

/// <summary>Page / page size of one hand-built table (PsAllocPager).</summary>
public sealed class PsPageState
{
    public static readonly int[] Sizes = { 16, 32, 50, 100 };
    public int Page { get; set; } = 1;
    public int Size { get; set; } = 16;

    public List<T> Slice<T>(IReadOnlyList<T> rows)
    {
        var pages = Math.Max(1, (int)Math.Ceiling(rows.Count / (double)Math.Max(1, Size)));
        if (Page > pages) Page = pages;
        if (Page < 1) Page = 1;
        return rows.Skip((Page - 1) * Size).Take(Size).ToList();
    }
}

/// <summary>Where an allocation's receipts come from: ADMIN SAS stock (IsStock) or an allocation the
/// caller received. Free = the free sub-ranges, listed separately (never merged).</summary>
public sealed record PsAllocSource(int Id, bool IsStock, string No, string Code, int Fy, string Plan, int From, int To,
    int Available, int PerBook, List<PsRange> Free, DateTime? Date, int? StateId, DateOnly? TargetDate = null);

/// <summary>
/// Presentation helpers shared by the Receipt Management screens (PannaiSeithiAllocations and its
/// page-state components). Receipt FORMS and receipt BOOKS only - never magazine issues.
/// </summary>
internal static class PsAllocUi
{
    /// <summary>"20 Books", or "62 Books + 20 Receipts" when the forms are not whole books.</summary>
    public static string Books(int forms, int perBook)
    {
        if (perBook <= 0 || forms <= 0) return "0 Books";
        var books = forms / perBook;
        var rest = forms % perBook;
        var bookText = books == 1 ? "1 Book" : $"{books} Books";
        if (rest == 0) return bookText;
        var restText = rest == 1 ? "1 Receipt" : $"{rest} Receipts";
        return books == 0 ? restText : $"{bookText} + {restText}";
    }

    /// <summary>Full books + remaining receipts for a set of lines, each with its stock's book size
    /// (lines sharing a book size are added up first, so 3 x 20 receipts of 50 = "1 Book + 10 Receipts").</summary>
    public static string BooksTotal(IEnumerable<(int Forms, int PerBook)> parts)
    {
        var groups = parts.Where(p => p.Forms > 0).GroupBy(p => p.PerBook).Select(g => Books(g.Sum(p => p.Forms), g.Key)).ToList();
        return groups.Count == 0 ? "0 Books" : string.Join(" · ", groups);
    }

    /// <summary>Whole receipt books in a number of forms (rounded up, as the API's Books field).</summary>
    public static int BookCount(int forms, int perBook) => perBook <= 0 || forms <= 0 ? 0 : (int)Math.Ceiling(forms / (double)perBook);

    public static string Fy(int startYear) => startYear <= 0 ? "-" : $"FY {startYear} - {(startYear + 1) % 100:00}";

    public static string Date(DateTime utc) => utc.ToLocalTime().ToString("dd MMM yyyy");

    public static string RoleTone(string? role) => (role ?? "").ToUpperInvariant() switch
    {
        "RMDO" => "pub-pill--violet",
        "JMDO" => "pub-pill--blue",
        "MO" => "pub-pill--cyan",
        "MDO" => "pub-pill--orange",
        "RM" => "pub-pill--amber",
        _ => "pub-pill--green"
    };

    /// <summary>Field roles in the order the design's role cards show them (MDO only when present).</summary>
    public static readonly string[] FieldRoleOrder = { "MO", "RMDO", "JMDO", "MDO" };

    public static string PaymentShort(PannaiPaymentMethod m) => m switch
    {
        PannaiPaymentMethod.Cheque => "Cheque",
        PannaiPaymentMethod.DemandDraft => "DD",
        _ => "Online"
    };

    public static string PaymentTone(PannaiPaymentMethod m) => m switch
    {
        PannaiPaymentMethod.Cheque => "pub-pill--blue",
        PannaiPaymentMethod.DemandDraft => "pub-pill--violet",
        _ => "pub-pill--green"
    };

    /// <summary>Collection status of a group of allocations, worded like PsAllocationDto.ProgressStatus.</summary>
    public static string Progress(int collected, int total) =>
        collected <= 0 ? "Not Started" : collected >= total ? "Complete" : "In Progress";

    /// <summary>UTF-8 CSV (with BOM so Excel keeps Tamil / rupee text) for the hand-built tables.</summary>
    public static byte[] Csv(IEnumerable<string> headers, IEnumerable<IEnumerable<string>> rows)
    {
        static string Cell(string? v)
        {
            v ??= "";
            return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(Cell)));
        foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(Cell)));
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    /// <summary>Role cards (MO / RMDO / JMDO) of a set of field allocations: employees, receipts, books.</summary>
    public static List<(string Role, int Employees, int Receipts, int Books)> RoleCards(IEnumerable<PsAllocationDto> field, int perBook)
    {
        var list = field.ToList();
        var result = new List<(string, int, int, int)>();
        foreach (var role in FieldRoleOrder)
        {
            var rows = list.Where(a => string.Equals(a.ToRole, role, StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count == 0 && role == "MDO") continue;
            var forms = rows.Sum(a => a.TotalReceipts);
            result.Add((role, rows.Select(a => a.ToUserId).Distinct().Count(), forms, BookCount(forms, perBook)));
        }
        return result;
    }
}
