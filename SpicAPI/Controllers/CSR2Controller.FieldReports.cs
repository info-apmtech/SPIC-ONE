using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers;

public partial class CSR2Controller
{
    private static readonly string[] ReportHeaders = { "Sl No", "State", "Region", "HQ", "Month", "Sanction No", "Program Type", "Program Name", "ProgramStatus", "Program Start Date", "Program End Date", "Location", "District", "FocusedCrop1", "FocusedCrop2", "FocusedCrop3", "FocusedProduct11", "FocusedProduct12", "FocusedProduct13", "FocusedProduct21", "FocusedProduct22", "FocusedProduct23", "FocusedProduct31", "FocusedProduct32", "FocusedProduct33", "No. of Villages Covered", "No. of Farmers", "No. of Dealers", "No. of Company Officials", "PrintingAndStationary", "VNPrintingandStationary", "VDPrintingandStationary", "PublicityMaterial", "VNPublicityMaterial", "VDPublicityMaterial", "StageArrangements", "VNStageArrangements", "VDStageArrangements", "Service Charges LCA", "VNServiceCharges", "VDServiceCharges", "Transport Rent", "VNTransport", "VDTransport", "Jeep Running Expenses", "VNJeepRunningExpenses", "VDJeepRunningExpenses", "Refreshments", "VNRefreshments", "VDRefreshments", "Inputs", "VNInputs", "VDInputs", "Photography", "VNPhotography", "VDPhotography", "Compliments", "VNCompliements", "VDCompliements", "Others", "VNOthers", "VDOthers", "OthersExpenses", "Other1", "Others1Expenses", "Total Expense", "Note Approval File", "Note Approval Date", "NoteApprovalAmount", "NoteApprovalDescription", "RMEdit", "RMDEdit", "RMDSubmitDate", "RMDFinalMonthSubmit", "MOID", "MOValidation", "MOValidationDate", "RMSubmitDate" };
    private static readonly string[] SummaryPrograms = { "AV Van Campaign", "Crop Seminar", "Dealers Meet - State Level", "Display Contest", "Farmers Training programme", "IFCP", "Planters Meet/ Participation in AGMs", "Printing of Publicity Materials", "Rural Events/ Festival/ Sports", "Shandy Campaign/ Shandy Display", "Shop-men Training programme", "Spot Demonstration", "Spray-men Training programme", "Squad campaign (Jeep/ Van)", "Sub Dealers Training programme", "Technical Assistants Training programme", "Village Level meeting" };
    private static readonly (string Type, string Name)[] ConsolidatedPrograms = { ("Dealer Program", "Plant Visit"), ("Dealer Program", "Display Contest"), ("Dealer Program", "Spray-men Training programme"), ("Dealer Program", "Shop-men Training program"), ("Dealer Program", "Mystery Customer"), ("Dealer Program", "Dealer Meet- State level"), ("Dealer Program", "Dealers Meet - Regional Level"), ("Dealer Program", "Sub Dealers Training program"), ("Farmer Program", "AV Van Campaign"), ("Farmer Program", "Crop Seminar"), ("Farmer Program", "District Farmers meeting"), ("Farmer Program", "Farmers Training program"), ("Farmer Program", "Regional Farmers meeting"), ("Farmer Program", "IFCP"), ("Farmer Program", "Shandy Campaign/ Shandy Display"), ("Farmer Program", "Spot Demonstration"), ("Farmer Program", "Squad campaign (Jeep/ Van)"), ("Farmer Program", "Village Level meeting"), ("Institutional Program", "FEDERATIONS"), ("Institutional Program", "Program with Dept of Agri./ Univ./ RS/ FAI/ SICCI"), ("Mass Media Advertisement", "TV Advertisement - Film Production"), ("Mass Media Advertisement", "Printing of Publicity Materials"), ("Special Program", "Dealer Tour"), ("Special Program", "Exhibition (Incidental expenses)"), ("Special Program", "Planters Meet/ Participation in AGMs"), ("Special Program", "Rural Events/ Festival/ Sports"), ("Special Program", "Technical Assistants Training programmes"), ("Special Program", "Soil sample collection (Transportation cost)") };
    private sealed record ReportRow(string Type, string Name, DateTime Date, int? Farmers, int? Dealers);

    [HttpGet("reports/field-programs")]
    public async Task<IActionResult> ExportFieldPrograms([FromQuery] DateTime? fromDate, [FromQuery] DateTime? toDate, [FromQuery] bool preview = false)
    {
        if (!fromDate.HasValue || !toDate.HasValue || fromDate.Value.Date > toDate.Value.Date || toDate.Value.Date == DateTime.MaxValue.Date)
            return BadRequest("Select a valid From Date and To Date.");
        var startDate = fromDate.Value.Date;
        var to = toDate.Value.Date;
        if ((to - startDate).TotalDays > 3660) return BadRequest("Select a period of ten years or less.");
        var end = to.AddDays(1);
        var ct = HttpContext.RequestAborted;
        var permitted = await VisibleApprovedCSR1Async();
        var records = await (from c in _db.Set<CSR2>().AsNoTracking()
                             join a in permitted on c.CSR1Id equals a.Id
                             where c.Status == CSR2Status.Approved && c.ActualEventDate.HasValue && c.ActualEventDate.Value >= startDate && c.ActualEventDate.Value < end
                             orderby c.ActualEventDate, c.Id
                             select new { C = c, A = a }).ToListAsync(ct);
        var ids = records.Select(x => x.C.Id).ToArray();
        var reports = await _db.Set<CSR2>().AsNoTracking().Where(x => ids.Contains(x.Id))
            .Include(x => x.Participants).Include(x => x.Employees)
            .Include(x => x.Products1).Include(x => x.Products2).Include(x => x.Products3)
            .Include(x => x.Expenses).ThenInclude(x => x.ExpenseInformation)
            .Include(x => x.ApprovalDetails).AsSplitQuery().ToDictionaryAsync(x => x.Id, ct);
        var programs = await _db.Set<ProgramMaster>().AsNoTracking().Select(x => new { x.Id, x.Name, Type = x.ProgramType.Name }).ToDictionaryAsync(x => x.Id, ct);
        var crops = (await ImportTableAsync("Crops", ct)).GroupBy(x => ImportInt(x, "Id")).ToDictionary(g => g.Key, g => ImportValue(g.First(), "Name"));
        var products = (await ImportTableAsync("Products", ct)).GroupBy(x => ImportInt(x, "Id")).ToDictionary(g => g.Key, g => ImportValue(g.First(), "Name"));
        var hqs = (await ImportTableAsync("Headquarters", ct)).GroupBy(x => ImportInt(x, "Id")).ToDictionary(g => g.Key, g => g.First());
        var regions = await _db.Regions.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var states = await _db.States.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var creators = records.SelectMany(x => new[] { x.A.CreatedBy, x.C.ValidateBy, x.C.ApprovedBy }).Where(x => x != null).Distinct().ToArray();
        var logins = await _db.Set<Employeelogin>().AsNoTracking().Where(x => creators.Contains(x.UserId)).ToListAsync(ct);
        using var wb = new XLWorkbook();
        var summary = wb.AddWorksheet("Field Prog Summary");
        var detail = wb.AddWorksheet("Field Prog Highlights");
        var consolidated = wb.AddWorksheet("Field Prog Consolidated report");
        for (int i = 0; i < ReportHeaders.Length; i++) detail.Cell(1, i + 1).Value = ReportHeaders[i];
        var result = new List<ReportRow>();
        var row = 2;
        foreach (var item in records)
        {
            ct.ThrowIfCancellationRequested();
            var c = reports[item.C.Id]; var a = item.A;
            programs.TryGetValue(a.ProgramId, out var program);
            var name = program?.Name ?? $"Unknown program #{a.ProgramId}"; var type = program?.Type ?? "Unknown program type";
            var date = c.ActualEventDate!.Value.Date;
            var hqId = a.HeadquarterId ?? 0;
            var scopes = logins.Where(x => x.UserId == a.CreatedBy).Select(x => new { x.StateId, x.RegionId, x.HeadquartersId }).Distinct().ToList();
            var scope = scopes.Count == 1 ? scopes[0] : null;
            hqs.TryGetValue(hqId, out var hq);
            var regionId = hq == null ? Convert.ToInt32(scope?.RegionId) : ImportInt(hq, "RegionId");
            regions.TryGetValue(regionId, out var region);
            var stateId = region == null ? Convert.ToInt32(scope?.StateId) : ImportInt(region, "StateId");
            states.TryGetValue(stateId, out var state);
            string H(object? o, string prop) => o == null ? "" : ImportValue(o, prop);
            void T(int col, string? value) => detail.Cell(row, col).Value = value ?? "";
            void N(int col, decimal value) => detail.Cell(row, col).Value = value;
            void D(int col, DateTime? value) { if (value.HasValue) { detail.Cell(row, col).Value = value.Value; detail.Cell(row, col).Style.DateFormat.Format = "dd-mm-yyyy"; } }
            int? farmers = c.Participants.Count(x => string.Equals(x.Role, "Farmer", StringComparison.OrdinalIgnoreCase));
            int? dealers = c.Participants.Count(x => string.Equals(x.Role, "Dealer", StringComparison.OrdinalIgnoreCase));
            int? officials = c.Employees.Select(x => x.EmployeeInformationId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            // Historical importer saved aggregate attendance in Remarks, not child rows.
            if ((c.Remarks ?? "").StartsWith("Historical CSR-2; source SlNo=", StringComparison.Ordinal) && c.Participants.Count == 0 && c.Employees.Count == 0)
            {
                var m = Regex.Match(c.Remarks!, @"; source attendance: farmers=(\d+), dealers=(\d+), officials=(\d+); original actors, attendance identities and proofs not verified\.");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var f) && int.TryParse(m.Groups[2].Value, out var d) && int.TryParse(m.Groups[3].Value, out var o)) { farmers = f; dealers = d; officials = o; }
                else { farmers = null; dealers = null; officials = null; }
            }
            result.Add(new ReportRow(type, name, date, farmers, dealers));
            N(1, row - 1); T(2, H(state, "StateName")); T(3, H(region, "RegionName")); T(4, H(hq, "HeadquarterName")); T(5, date.ToString("MMM-yy", CultureInfo.InvariantCulture)); T(6, a.SanctionNo); T(7, type); T(8, name); T(9, c.Status.ToString()); D(10, date); D(11, c.IsMultiDayEvent ? c.EventEndDate : date); T(12, c.ActualLocation);
            string Lookup(Dictionary<int, string> map, int id) => map.TryGetValue(id, out var v) ? v : $"Unknown ID {id}";
            void Focus(int group, IEnumerable<int> cropIds, IEnumerable<int> productIds) { T(13 + group, string.Join(", ", cropIds.Distinct().Select(id => Lookup(crops, id)))); var pp = productIds.Distinct().Select(id => Lookup(products, id)).ToArray(); for (int i = 0; i < Math.Min(3, pp.Length); i++) T(17 + (group - 1) * 3 + i, pp[i]); if (pp.Length > 3) T(19 + (group - 1) * 3, string.Join(", ", pp.Skip(2))); }
            Focus(1, c.Products1.Where(x => x.IsActive).SelectMany(x => x.CropId), c.Products1.Where(x => x.IsActive).SelectMany(x => x.ProductId));
            Focus(2, c.Products2.Where(x => x.IsActive).SelectMany(x => x.CropId), c.Products2.Where(x => x.IsActive).SelectMany(x => x.ProductId));
            Focus(3, c.Products3.Where(x => x.IsActive).SelectMany(x => x.CropId), c.Products3.Where(x => x.IsActive).SelectMany(x => x.ProductId));
            if (farmers.HasValue) N(27, farmers.Value); if (dealers.HasValue) N(28, dealers.Value); if (officials.HasValue) N(29, officials.Value);
            var expenseNames = new[] { "Printing And Stationary", "Publicity Material", "Stage Arrangements", "Service Charges LCA", "Transport Rent", "Jeep Running Expenses", "Refreshments", "Inputs", "Photography", "Compliments", "Others" };
            string ExpenseKey(string? s) => Key(s).Replace("STATIONERY", "STATIONARY");
            var matched = new HashSet<int>();
            for (int i = 0; i < expenseNames.Length; i++)
            {
                var lines = c.Expenses.Where(x => ExpenseKey(x.ExpenseInformation?.Name) == ExpenseKey(expenseNames[i])).OrderBy(x => x.Id).ToList();
                foreach (var line in lines) matched.Add(line.Id);
                int col = 30 + i * 3;
                N(i == 10 ? 63 : col, lines.Sum(x => x.ActualAmount ?? 0));
                T(col + 1, string.Join("; ", lines.Select(x => x.BillNo ?? "(not recorded)")));
                T(col + 2, string.Join("; ", lines.Select(x => x.ExpenseDate?.ToString("dd-MM-yyyy") ?? "(not recorded)")));
            }
            var other = c.Expenses.Where(x => !matched.Contains(x.Id)).OrderBy(x => x.Id).ToList();
            T(64, string.Join("; ", other.Select(x => $"{x.ExpenseInformation?.Name ?? ("ID " + x.ExpenseInformationId)}: {x.ActualAmount ?? 0m}; Bill {x.BillNo}; Date {x.ExpenseDate:dd-MM-yyyy}")));
            N(65, other.Sum(x => x.ActualAmount ?? 0)); N(66, c.Expenses.Sum(x => x.ActualAmount ?? 0));
            // Note approval details are stored on CSR2; retain blank cells when absent.
            T(67, c.NoteApprovalFileName);
            D(68, c.NoteApprovalDate);
            if (c.NoteApprovalAmount.HasValue) N(69, c.NoteApprovalAmount.Value);
            // Column 70 (NoteApprovalDescription) has no confirmed persisted source.
            // Legacy workflow fields not equivalent to current audit fields remain blank.
            // MO fields only when validator's actual recorded role is known to be MO.
            if (!string.IsNullOrWhiteSpace(c.ValidateBy) && logins.Any(x => x.UserId == c.ValidateBy && string.Equals(x.Role.ToString(), "MO", StringComparison.OrdinalIgnoreCase)))
            { T(75, c.ValidateBy); T(76, "Validated"); D(77, c.ValidateAt); }
            row++;
        }
        summary.Cell(1, 2).Value = $"Period: {startDate:dd MMM yyyy} to {to:dd MMM yyyy}";
        string[] sh = { "Program Name", "No of Programs", "No of Farmers", "No of Dealers" }; for (int i = 0; i < 4; i++) summary.Cell(2, i + 1).Value = sh[i];
        string ProgramKey(string s) => Regex.Replace(Key(s), @"\bPROGRAMMES?\b", "PROGRAM").Replace("DEALERS MEET", "DEALER MEET").Replace(" - ", "-").Replace("- ", "-").Replace(" -", "-");
        var names = SummaryPrograms.Concat(result.Select(x => x.Name)).GroupBy(ProgramKey).Select(g => g.First());
        int sr = 3;
        foreach (var name in names) { var rr = result.Where(x => ProgramKey(x.Name) == ProgramKey(name)).ToList(); summary.Cell(sr, 1).Value = name; summary.Cell(sr, 2).Value = rr.Count; if (rr.All(x => x.Farmers.HasValue)) summary.Cell(sr, 3).Value = rr.Sum(x => x.Farmers ?? 0); if (rr.All(x => x.Dealers.HasValue)) summary.Cell(sr, 4).Value = rr.Sum(x => x.Dealers ?? 0); sr++; }
        summary.Cell(sr, 1).Value = "Grand Total"; summary.Cell(sr, 2).Value = result.Count; if (result.All(x => x.Farmers.HasValue)) summary.Cell(sr, 3).Value = result.Sum(x => x.Farmers ?? 0); if (result.All(x => x.Dealers.HasValue)) summary.Cell(sr, 4).Value = result.Sum(x => x.Dealers ?? 0);
        var months = new List<DateTime>(); for (var m = new DateTime(startDate.Year, startDate.Month, 1); m <= to; m = m.AddMonths(1)) { months.Add(m); if (m.Year == 9999 && m.Month == 12) break; }
        consolidated.Cell(1, 1).Value = "Count of Program"; consolidated.Cell(2, 1).Value = "Program Type"; consolidated.Cell(2, 2).Value = "Program Name";
        for (int i = 0; i < months.Count; i++) consolidated.Cell(2, i + 3).Value = months[i].ToString("MMM-yy", CultureInfo.InvariantCulture);
        int last = months.Count + 3; consolidated.Cell(2, last).Value = "Grand Total"; int cr = 3;
        var pairs = ConsolidatedPrograms.Concat(result.Select(x => (x.Type, x.Name))).GroupBy(x => (Key(x.Type), ProgramKey(x.Name))).Select(g => g.First()).GroupBy(x => Key(x.Type));
        int MonthCount(IEnumerable<ReportRow> rr, DateTime m) => rr.Count(x => x.Date.Year == m.Year && x.Date.Month == m.Month);
        void Counts(int r, IEnumerable<ReportRow> rr) { var list = rr.ToList(); for (int i = 0; i < months.Count; i++) consolidated.Cell(r, i + 3).Value = MonthCount(list, months[i]); consolidated.Cell(r, last).Value = list.Count; }
        foreach (var g in pairs) { foreach (var pair in g) { consolidated.Cell(cr, 1).Value = pair.Type; consolidated.Cell(cr, 2).Value = pair.Name; Counts(cr, result.Where(x => Key(x.Type) == g.Key && ProgramKey(x.Name) == ProgramKey(pair.Name))); cr++; } consolidated.Cell(cr, 1).Value = g.First().Type + " Total"; Counts(cr, result.Where(x => Key(x.Type) == g.Key)); consolidated.Range(cr, 1, cr, last).Style.Font.Bold = true; cr++; }
        consolidated.Cell(cr, 1).Value = "Grand Total"; Counts(cr, result);
        void Style(IXLWorksheet sheet, int header, int cols) { var range = sheet.Range(header, 1, header, cols); range.Style.Font.Bold = true; range.Style.Font.FontColor = XLColor.White; range.Style.Fill.BackgroundColor = XLColor.FromHtml("#176B45"); range.Style.Alignment.WrapText = true; sheet.Row(header).Height = 32; sheet.SheetView.FreezeRows(header); sheet.Columns(1, cols).Width = 19; }
        Style(summary, 2, 4); summary.Column(1).Width = 48; summary.Range(sr, 1, sr, 4).Style.Font.Bold = true;
        Style(detail, 1, 78); detail.Column(8).Width = 40; detail.Column(12).Width = 32; detail.Range(1, 1, Math.Max(1, row - 1), 78).SetAutoFilter();
        Style(consolidated, 2, last); consolidated.Column(1).Width = 32; consolidated.Column(2).Width = 52; consolidated.Range(cr, 1, cr, last).Style.Font.Bold = true;
        if (preview)
        {
            object Table(IXLWorksheet sheet, int header, int columns, int lastRow) => new
            {
                Name = sheet.Name,
                Headers = Enumerable.Range(1, columns).Select(i => sheet.Cell(header, i).GetString()).ToArray(),
                Rows = Enumerable.Range(header + 1, lastRow - header).Select(r =>
                    Enumerable.Range(1, columns).Select(i => sheet.Cell(r, i).GetFormattedString(CultureInfo.InvariantCulture)).ToArray()).ToArray()
            };
            return Ok(new { Tables = new[] { Table(summary, 2, 4, sr), Table(detail, 1, 78, row - 1), Table(consolidated, 2, last, cr) } });
        }
        using var stream = new MemoryStream(); wb.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"CSR_Field_Programs_{startDate:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

}
