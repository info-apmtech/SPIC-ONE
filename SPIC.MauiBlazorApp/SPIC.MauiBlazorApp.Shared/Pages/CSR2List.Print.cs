using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SPIC.Core.DTOs;

namespace SPIC.MauiBlazorApp.Shared.Pages;

// Printed completion report for an approved CSR-2.
public partial class CSR2List
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private bool printBusy;

    private async Task PrintCSR2(int csr2Id)
    {
        if (printBusy) return;
        printBusy = true;
        errorMessage = "";
        try
        {
            using var reply = await Http.GetAsync($"api/CSR2/{csr2Id}/print-report");
            if (!reply.IsSuccessStatusCode)
            {
                errorMessage = $"Unable to print CSR-2 (HTTP {(int)reply.StatusCode}).";
                return;
            }
            var report = await reply.Content.ReadFromJsonAsync<CSR2PrintReportDto>();
            if (report == null) return;
            await using var module = await JS.InvokeAsync<IJSObjectReference>(
                "import", "./_content/SPIC.MauiBlazorApp.Shared/js/csr2-print.js");
            await module.InvokeVoidAsync("printHtml", BuildPrintHtml(report, NavigationManager.BaseUri));
        }
        catch (Exception ex)
        {
            errorMessage = $"Unable to print CSR-2: {ex.Message}";
        }
        finally { printBusy = false; }
    }

    private static string BuildPrintHtml(CSR2PrintReportDto r, string baseUri)
    {
        static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
        static string D(DateTime? value, string format = "dd-MM-yyyy") =>
            value?.ToString(format, CultureInfo.InvariantCulture) ?? "-";
        static string M(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

        var images = baseUri + "_content/SPIC.MauiBlazorApp.Shared/Images/LayoutImages/";
        var total = r.Expenses.Sum(x => x.Amount);

        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>")
            .Append(E(r.SanctionNo.Replace('/', '_')))
            .Append("</title><style>")
            .Append("@page{size:A4;margin:12mm}")
            .Append("body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#000;margin:0;-webkit-print-color-adjust:exact;print-color-adjust:exact}")
            .Append(".logos{display:flex;justify-content:space-between;align-items:center}.logos img{height:48px}")
            .Append("h1{text-align:center;font-size:20px;margin:16px 0 20px}h2{text-align:center;font-size:14px;margin:18px 0 0}")
            .Append("table{width:100%;border-collapse:collapse}th,td{border:1px solid #000;padding:2px 5px;vertical-align:top}")
            .Append("th{text-align:left}.c th{text-align:center}.r{text-align:right}tr{break-inside:avoid}")
            .Append(".mark{position:fixed;top:38%;left:50%;width:260px;transform:translateX(-50%);opacity:.12;z-index:-1}")
            .Append(".sign{margin-top:28px;font-weight:bold;width:auto}.sign td{border:0;padding:3px 40px 3px 0}")
            .Append("</style></head><body>")
            .Append("<img class=\"mark\" alt=\"\" src=\"").Append(images).Append("spiclogo.png\">")
            .Append("<div class=\"logos\"><img alt=\"SPIC\" src=\"").Append(images).Append("spiclogo.png\">")
            .Append("<img alt=\"Greenstar\" src=\"").Append(images).Append("greenstarlogo.png\"></div>")
            .Append("<h1>CSR 2: PROGRAMME EXPENSES CUM COMPLETION REPORT</h1>");

        html.Append("<h2>Program Details</h2><table>")
            .Append($"<tr><th>State</th><td>{E(r.State)}</td><th>Region</th><td>{E(r.Region)}</td></tr>")
            .Append($"<tr><th>HQ</th><td>{E(r.Headquarters)}</td><th>Sanction No</th><td>{E(r.SanctionNo)}</td></tr>")
            .Append($"<tr><th>Program Name</th><td colspan=\"3\">{E(r.ProgramName)}</td></tr>")
            .Append($"<tr><th>Prog. Start</th><td>{D(r.ProgramStart)}</td><th>Prog. End</th><td>{D(r.ProgramEnd)}</td></tr>")
            .Append($"<tr><th>District</th><td colspan=\"3\">{E(r.District)}</td></tr></table>");

        html.Append("<h2>Program Coverage / Beneficiaries (in No's)</h2><table class=\"c\">")
            .Append("<tr><th>Villages Covered</th><th>Farmers</th><th>Dealers</th><th>SPIC Officials</th></tr>")
            .Append($"<tr class=\"r\"><td>{r.VillagesCovered}</td><td>{r.Farmers}</td><td>{r.Dealers}</td><td>{r.SpicOfficials}</td></tr></table>");

        html.Append("<h2>Focused Crop &amp; Products</h2><table class=\"c\"><tr><th>Focused Crop</th><th>Focused Products</th></tr>");
        foreach (var crop in r.Crops)
            html.Append($"<tr><td>{E(crop.Crop)}</td><td class=\"r\">{E(crop.Products)}</td></tr>");
        html.Append("</table>");

        html.Append("<h2>Program Expenses</h2><table><tr class=\"c\"><th>Expenses</th><th>Voucher Number</th><th>Voucher Date</th><th>Amount (in Rs.)</th></tr>");
        foreach (var x in r.Expenses)
            html.Append($"<tr><td>{E(x.Name)}</td><td class=\"r\">{E(x.VoucherNumber)}</td><td class=\"r\">{D(x.VoucherDate, "dd-MM-yy")}</td><td class=\"r\">{M(x.Amount)}</td></tr>");
        // No advance is recorded against a CSR-2, so the balance equals the total.
        html.Append($"<tr><th colspan=\"3\">Total Expenses</th><th class=\"r\">{M(total)}</th></tr>")
            .Append($"<tr><th colspan=\"3\">Advance Amount</th><th class=\"r\">{M(0)}</th></tr>")
            .Append($"<tr><th colspan=\"3\">Balance Amount</th><th class=\"r\">{M(total)}</th></tr></table>");

        html.Append("<h2>Program Outcome</h2><p>").Append(E(r.Outcome)).Append("</p>")
            .Append("<table class=\"sign\">")
            .Append($"<tr><td>Generated by</td><td>{E(r.GeneratedBy)}</td></tr>")
            .Append($"<tr><td>Approved by</td><td>{E(r.ApprovedBy)}</td></tr>")
            .Append($"<tr><td>Reimbursement to</td><td>{E(r.ReimbursementTo)}</td></tr></table>")
            .Append("<p><strong>This is an electronically generated report, hence does not require a signature</strong></p>")
            .Append("</body></html>");
        return html.ToString();
    }
}
