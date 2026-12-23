using System.Text;
using ClosedXML.Excel;
using Microsoft.JSInterop;
using SPIC.MauiBlazorApp.Shared.Services;

namespace SPIC.MauiBlazorApp.Shared.Pages.PannaiSeithi;

/// <summary>
/// Copy/CSV/Excel/PDF/Print export for the Pannai Seithi tables that are hand-rolled (expandable
/// sub-rows) rather than built on SpicDataTable, so they cannot use its own export toolbar. Mirrors
/// SpicDataTable's export logic exactly (same CSV BOM, print HTML, PDF endpoint) over plain
/// header/row string data instead of ExportColumn[TItem], so one copy serves every such table.
/// </summary>
internal static class PsExport
{
    public static async Task CopyAsync(IJSRuntime js, IReadOnlyList<string> headers, IReadOnlyList<IEnumerable<string>> rows)
    {
        if (rows.Count == 0) return;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join("\t", headers));
        foreach (var row in rows) sb.AppendLine(string.Join("\t", row));
        await js.InvokeVoidAsync("navigator.clipboard.writeText", sb.ToString());
        await js.InvokeVoidAsync("alert", "Table data copied to clipboard!");
    }

    public static async Task CsvAsync(FileDownloadService downloads, string fileName, IReadOnlyList<string> headers, IReadOnlyList<IEnumerable<string>> rows)
    {
        if (rows.Count == 0) return;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(h => $"\"{h.Replace("\"", "\"\"")}\"")));
        foreach (var row in rows) sb.AppendLine(string.Join(",", row.Select(v => $"\"{v?.Replace("\"", "\"\"")}\"")));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        await downloads.SaveAsync($"{fileName}_{DateTime.Now:yyyyMMdd}.csv", "text/csv", bytes);
    }

    public static async Task ExcelAsync(FileDownloadService downloads, string fileName, IReadOnlyList<string> headers, IReadOnlyList<IEnumerable<string>> rows)
    {
        if (rows.Count == 0) return;
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(fileName.Length > 31 ? fileName[..31] : fileName);
        for (var c = 0; c < headers.Count; c++) worksheet.Cell(1, c + 1).Value = headers[c];
        var r = 2;
        foreach (var row in rows)
        {
            var c = 1;
            foreach (var v in row) worksheet.Cell(r, c++).Value = v;
            r++;
        }
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        await downloads.SaveAsync($"{fileName}_{DateTime.Now:yyyyMMdd}.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", stream.ToArray());
    }

    public static async Task PdfAsync(FileDownloadService downloads, IJSRuntime js, string fileName, IReadOnlyList<string> headers, IReadOnlyList<IEnumerable<string>> rows)
    {
        if (rows.Count == 0) return;
        var request = new { Title = fileName, Headers = headers, Rows = rows.Select(row => row.ToList()).ToList() };
        try
        {
            await downloads.PostAsync("api/Export/table-pdf", request, $"{fileName}_{DateTime.Now:yyyyMMdd}.pdf");
        }
        catch (Exception ex)
        {
            await js.InvokeVoidAsync("alert", $"PDF export failed: {ex.Message}");
        }
    }

    public static async Task PrintAsync(IJSRuntime js, string fileName, IReadOnlyList<string> headers, IReadOnlyList<IEnumerable<string>> rows)
    {
        if (rows.Count == 0) return;
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr>");
        foreach (var h in headers) sb.Append($"<th>{h}</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            sb.Append("<tr>");
            foreach (var v in row) sb.Append($"<td>{v}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table>");
        var html = $"<html><head><meta charset=\"UTF-8\"><title>{fileName}</title><style>body{{font-family:Arial,sans-serif;}} table{{border-collapse:collapse;width:100%;margin-top:20px;}} th,td{{border:1px solid #ddd;padding:8px;text-align:left;}} th{{background-color:#f2f2f2;}} h2{{text-align:center;}}</style></head><body><h2>{fileName}</h2>{sb}</body></html>";
        await js.InvokeVoidAsync("openPrintableHtml", html);
    }
}
