using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;
using SpicAPI.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SpicAPI.Controllers;

// Separate report; never writes registration or sales data.
// Admin access is retained. Other users require report View permission and a verified territory.
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class DealerClientReportController : ControllerBase
{
    private readonly AppDbContext _db;
    public DealerClientReportController(AppDbContext db) => _db = db;

    // Null DealerIds means the existing Admin/CorporateAdmin unrestricted access.
    // Non-admin access is fail-closed when the assigned territory cannot be verified.
    private async Task<(bool Allowed, IQueryable<int>? DealerIds)> ResolveReportAccessAsync(CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return (false, null);
        if (User.IsInRole("Admin") || User.IsInRole("CorporateAdmin")) return (true, null);

        var designation = await GuestHouseReceptionistScope.GetDesignationAsync(_db, User);
        if (!Enum.TryParse<PagePermission>("SDWADealerReport", true, out var page) ||
            !Enum.IsDefined(typeof(PagePermission), page) ||
            !GuestHouseReceptionistScope.HasAction(designation, page, "View"))
            return (false, null);

        var actorId = GuestHouseReceptionistScope.ActorId(User);
        if (actorId == null) return (false, null);
        var assignments = await _db.Employeelogins.AsNoTracking()
            .Where(x => x.UserId == actorId)
            .Select(x => new { x.StateId, x.RegionId, x.HeadquartersId })
            .Distinct().Take(2).ToListAsync(ct);
        if (assignments.Count != 1) return (false, null);
        var a = assignments[0];
        if (a.StateId <= 0 && a.RegionId <= 0 && a.HeadquartersId <= 0)
            return (false, null);

        var dealers = _db.DealerRegistrations.AsNoTracking().AsQueryable();
        if (a.StateId > 0) dealers = dealers.Where(d => d.StateId == a.StateId);
        if (a.RegionId > 0) dealers = dealers.Where(d => d.Region == a.RegionId);
        if (a.HeadquartersId > 0) dealers = dealers.Where(d => d.HQ == a.HeadquartersId);
        return (true, dealers.Select(d => d.Id));
    }


    public sealed class ExportRequest
    {
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HqId { get; set; }
        public bool UseCurrentIdForDbmemid { get; set; }
    }

    private static readonly string[] Headers =
    {
        "DBMEMID", "State", "Region", "NameFirm", "Address", "Pincode",
        "District", "HQ", "Taluk", "Mobile", "PhoneOff", "PhoneRes",
        "Email", "DealerCode", "DealerShipNature", "DealerType", "FmsIDRT", "FmsIDWS",
        "ManagingDirector", "PartnerName1", "PartnerAge1", "Nomi1", "PartnerAdd1", "PartnerShare1",
        "PartnerName2", "PartnerAge2", "Nomi2", "PartnerAdd2", "PartnerShare2", "PartnerName3",
        "PartnerAge3", "Nomi3", "PartnerAdd3", "PartnerShare3", "PartnerName4", "PartnerAge4",
        "Nomi4", "PartnerAdd4", "PartnerShare4", "PartnerName5", "PartnerAge5", "Nomi5",
        "PartnerAdd5", "PartnerShare5", "PartnerName6", "PartnerAge6", "Nomi6", "PartnerAdd6",
        "PartnerShare6", "PartnerName7", "PartnerAge7", "Nomi7", "PartnerAdd7", "PartnerShare7",
        "PartnerName8", "PartnerAge8", "Nomi8", "PartnerAdd8", "PartnerShare8", "PartnerName9",
        "PartnerAge9", "Nomi9", "PartnerAdd9", "PartnerShare9", "PartnerName10", "PartnerAge10",
        "Nomi10", "PartnerAdd10", "PartnerShare10", "DirName1", "DirAge1", "DirAdd1",
        "DirName2", "DirAge2", "DirAdd2", "DirName3", "DirAge3", "DirAdd3",
        "DirName4", "DirAge4", "DirAdd4", "DirName5", "DirAge5", "DirAdd5",
        "DirName6", "DirAge6", "DirAdd6", "DirName7", "DirAge7", "DirAdd7",
        "DirName8", "DirAge8", "DirAdd8", "DirName9", "DirAge9", "DirAdd9",
        "DirName10", "DirAge10", "DirAdd10", "SelfName", "SelfAge", "SelfAdd",
        "YearOfJoining", "Declaration", "MOComments", "MORecommendation", "RMComments", "RMRecommendation",
        "SMMComments", "SMMRecommendation", "SDWAComments", "SDWARecommendation", "MO", "RM",
        "SMM", "SDWA", "PaymentConfirmation",
    };

    [HttpGet("options")]
    public async Task<IActionResult> Options(CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        var statesQuery = _db.States.AsNoTracking().AsQueryable();
        if (dealerIds != null) statesQuery = statesQuery.Where(x => _db.DealerRegistrations.Any(d => dealerIds.Contains(d.Id) && d.StateId == x.Id));
        var states = await statesQuery.OrderBy(x => x.StateName)
            .Select(x => new { x.Id, Name = x.StateName }).ToListAsync(ct);
        var regionsQuery = _db.Regions.AsNoTracking().AsQueryable();
        if (dealerIds != null) regionsQuery = regionsQuery.Where(x => _db.DealerRegistrations.Any(d => dealerIds.Contains(d.Id) && d.Region == x.Id));
        var regions = await regionsQuery.OrderBy(x => x.RegionName)
            .Select(x => new { x.Id, Name = x.RegionName, x.StateId }).ToListAsync(ct);
        var headquartersQuery = _db.Headquarters.AsNoTracking().AsQueryable();
        if (dealerIds != null) headquartersQuery = headquartersQuery.Where(x => _db.DealerRegistrations.Any(d => dealerIds.Contains(d.Id) && d.HQ == x.Id));
        var headquarters = await headquartersQuery.OrderBy(x => x.HeadquarterName)
            .Select(x => new { x.Id, Name = x.HeadquarterName, x.RegionId }).ToListAsync(ct);
        return Ok(new { states, regions, headquarters });
    }

    public sealed class BeneficiaryExportRequest
    {
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HqId { get; set; }
    }

    [HttpPost("export-proprietor-beneficiaries")]
    public async Task<IActionResult> ExportProprietorBeneficiaries(
        [FromBody] BeneficiaryExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0)
            return BadRequest("Invalid location filter.");

        var dealers = _db.DealerRegistrations.AsNoTracking()
            .Where(d => d.EntityType == EntityType.soleProprietor);
        if (dealerIds != null) dealers = dealers.Where(d => dealerIds.Contains(d.Id));
        if (request.StateId > 0) dealers = dealers.Where(d => d.StateId == request.StateId);
        if (request.RegionId > 0) dealers = dealers.Where(d => d.Region == request.RegionId);
        if (request.HqId > 0) dealers = dealers.Where(d => d.HQ == request.HqId);

        var records = await (
            from d in dealers
            join o in _db.DealerOwnershipInfos.AsNoTracking() on d.Id equals o.DealerId
            join f in _db.PartnerFamilyDetails.AsNoTracking() on o.Id equals f.OwnershipPartnerId
            orderby f.Id descending
            select new
            {
                BeneficiaryID = f.Id,
                d.DealerCode,
                NomineeName = o.Name,
                BeneficiaryName = f.FamilyMemberName,
                DOB = f.DateOfBirth,
                f.RelationshipId,
                f.MaritalStatus,
                f.EducationalQualification,
                f.Occupation
            }).ToListAsync(ct);
        if (records.Count == 0) return NotFound("No data available for the selected filters.");
        var relationships = await _db.Relationships.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Proprietor Beneficiary Report");
        string[] headers = { "BeneficiaryID", "DealerCode", "NomineeName",
            "BeneficiaryName", "DOB", "Relationship", "MaritalStatus", "EducationalQualification", "Occupation" };
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        int row = 2;
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            sheet.Cell(row, 1).Value = record.BeneficiaryID;
            sheet.Cell(row, 2).Value = record.DealerCode ?? "";
            sheet.Cell(row, 3).Value = record.NomineeName ?? "";
            sheet.Cell(row, 4).Value = record.BeneficiaryName ?? "";
            if (record.DOB.Year > 1)
                sheet.Cell(row, 5).Value = record.DOB.Date;
            sheet.Cell(row, 6).Value = Lookup(relationships, record.RelationshipId) ?? "";
            sheet.Cell(row, 7).Value = record.MaritalStatus?.ToString() ?? "";
            sheet.Cell(row, 8).Value = record.EducationalQualification ?? "";
            sheet.Cell(row, 9).Value = Convert.ToString(record.Occupation) ?? "";
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        sheet.Column(5).Style.DateFormat.Format = "dd-MM-yyyy";
        double[] widths = { 18, 18, 36, 36, 16, 20, 20, 45, 28 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Proprietor_Beneficiary_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    [HttpPost("export-partner-beneficiaries")]
    public async Task<IActionResult> ExportPartnerBeneficiaries(
        [FromBody] BeneficiaryExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0)
            return BadRequest("Invalid location filter.");

        var dealers = _db.DealerRegistrations.AsNoTracking()
            .Where(d => d.EntityType == EntityType.Partnership ||
                d.EntityType == EntityType.LLP || d.EntityType == EntityType.PvtLtd ||
                d.EntityType == EntityType.PubLtd || d.EntityType == EntityType.Society);
        if (dealerIds != null) dealers = dealers.Where(d => dealerIds.Contains(d.Id));
        if (request.StateId > 0) dealers = dealers.Where(d => d.StateId == request.StateId);
        if (request.RegionId > 0) dealers = dealers.Where(d => d.Region == request.RegionId);
        if (request.HqId > 0) dealers = dealers.Where(d => d.HQ == request.HqId);

        var records = await (
            from d in dealers
            join o in _db.DealerOwnershipInfos.AsNoTracking() on d.Id equals o.DealerId
            join f in _db.PartnerFamilyDetails.AsNoTracking() on o.Id equals f.OwnershipPartnerId
            orderby f.Id descending
            select new
            {
                BeneficiaryID = f.Id,
                d.DealerCode,
                NomineeName = o.Name,
                BeneficiaryName = f.FamilyMemberName,
                DOB = f.DateOfBirth,
                f.RelationshipId,
                f.MaritalStatus,
                f.EducationalQualification
            }).ToListAsync(ct);
        if (records.Count > 1048575) return BadRequest("Excel row limit exceeded.");
        if (records.Count == 0) return NotFound("No data available for the selected filters.");
        var relationships = await _db.Relationships.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Partner Beneficiary Report");
        string[] headers = { "BeneficiaryID", "DealerCode", "NomineeName",
            "BeneficiaryName", "DOB", "Relationship", "MaritalStatus", "EducationalQualification" };
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        int row = 2;
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            sheet.Cell(row, 1).Value = record.BeneficiaryID;
            sheet.Cell(row, 2).Value = record.DealerCode ?? "";
            sheet.Cell(row, 3).Value = record.NomineeName ?? "";
            sheet.Cell(row, 4).Value = record.BeneficiaryName ?? "";
            if (record.DOB.Year > 1)
                sheet.Cell(row, 5).Value = record.DOB.Date;
            sheet.Cell(row, 6).Value = Lookup(relationships, record.RelationshipId) ?? "";
            sheet.Cell(row, 7).Value = record.MaritalStatus?.ToString() ?? "";
            sheet.Cell(row, 8).Value = record.EducationalQualification ?? "";
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        sheet.Column(5).Style.DateFormat.Format = "dd-MM-yyyy";
        double[] widths = { 18, 18, 36, 36, 16, 20, 20, 45 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Partner_Beneficiary_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    public sealed class SubDealerReportRow
    {
        public long? BeneficiaryId { get; set; }
        public string? DealerCode { get; set; }
        public string? MainDealerFirmName { get; set; }
        public string? HQ { get; set; }
        public string? BranchDistrict { get; set; }
        public string? SubDealerCode { get; set; }
        public string? SubDealerName { get; set; }
        public string? SubDealerDistrict { get; set; }
        public string? NomineeName { get; set; }
        public string? BeneficiaryName { get; set; }
        public DateTime? DOB { get; set; }
        public string? Relationship { get; set; }
    }

    public sealed class SubDealerExportRequest
    {
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HqId { get; set; }
        public List<SubDealerReportRow> Rows { get; set; } = new();
    }

    // Formatting-only endpoint: rows originate from the existing list API in the UI.
    // Does not query or expose new sub dealer data, or persist supplied rows.
    [HttpPost("export-subdealer-beneficiaries")]
    public async Task<IActionResult> ExportSubDealerBeneficiaries(
        [FromBody] SubDealerExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0 || request.Rows == null)
            return BadRequest("Invalid report request.");
        if (request.Rows.Any(x => x == null) || request.Rows.Count > 1048575)
            return BadRequest("Invalid rows or Excel row limit exceeded.");
        IEnumerable<SubDealerReportRow> rows = request.Rows;
        if (dealerIds != null || request.StateId > 0 || request.RegionId > 0 || request.HqId > 0)
        {
            // Match exact stored dealer codes; do not infer location from free text.
            var scopedIds = dealerIds == null ? null : (await dealerIds.ToListAsync(ct)).ToHashSet();
            var master = await _db.DealerRegistrations.AsNoTracking()
                .Where(d => d.DealerCode != null && d.DealerCode != "")
                .Select(d => new { d.Id, d.DealerCode, d.StateId, d.Region, d.HQ })
                .ToListAsync(ct);
            var allowed = master.GroupBy(d => d.DealerCode!.Trim(), StringComparer.Ordinal)
                .Where(g => g.All(d => (scopedIds == null || scopedIds.Contains(d.Id)) &&
                    (request.StateId == 0 || d.StateId == request.StateId) &&
                    (request.RegionId == 0 || d.Region == request.RegionId) &&
                    (request.HqId == 0 || d.HQ == request.HqId)))
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            rows = rows.Where(x => !string.IsNullOrWhiteSpace(x.DealerCode) && allowed.Contains(x.DealerCode.Trim()));
        }
        if (!rows.Any()) return NotFound("No data available for the selected filters.");
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Sub Dealer Beneficiary Report");
        string[] headers = { "BeneficiaryID", "DealerCode", "MainDealerFirmName", "HQ",
            "Branch&District", "SubDealerCode", "SubDealerName", "SubDealerDistrict",
            "NomineeName", "BeneficiaryName", "DOB", "Relationship" };
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        int row = 2;
        foreach (var item in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (item.BeneficiaryId.HasValue)
                sheet.Cell(row, 1).Value = item.BeneficiaryId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sheet.Cell(row, 2).Value = item.DealerCode ?? "";
            sheet.Cell(row, 3).Value = item.MainDealerFirmName ?? "";
            sheet.Cell(row, 4).Value = item.HQ ?? "";
            sheet.Cell(row, 5).Value = item.BranchDistrict ?? "";
            sheet.Cell(row, 6).Value = item.SubDealerCode ?? "";
            sheet.Cell(row, 7).Value = item.SubDealerName ?? "";
            sheet.Cell(row, 8).Value = item.SubDealerDistrict ?? "";
            sheet.Cell(row, 9).Value = item.NomineeName ?? "";
            sheet.Cell(row, 10).Value = item.BeneficiaryName ?? "";
            if (item.DOB.HasValue && item.DOB.Value.Year > 1)
                sheet.Cell(row, 11).Value = item.DOB.Value.Date;
            sheet.Cell(row, 12).Value = item.Relationship ?? "";
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        sheet.Column(11).Style.DateFormat.Format = "dd-MM-yyyy";
        double[] widths = { 18, 18, 36, 24, 36, 18, 36, 26, 34, 34, 16, 20 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Sub_Dealer_Beneficiary_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    public sealed class EmployeeReportRow
    {
        public long? BeneficiaryId { get; set; }
        public string? DealerCode { get; set; }
        public string? EmployeeName { get; set; }
        public string? BeneficiaryName { get; set; }
        public DateTime? DOB { get; set; }
        public string? Relationship { get; set; }
        public string? MaritalStatus { get; set; }
        public string? EducationalQualification { get; set; }
    }

    public sealed class EmployeeExportRequest
    {
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HqId { get; set; }
        public List<EmployeeReportRow> Rows { get; set; } = new();
    }

    // Formatting-only endpoint: rows originate from the existing list API in the UI.
    // Does not query or expose new employee data, or persist supplied rows.
    [HttpPost("export-employee-beneficiaries")]
    public async Task<IActionResult> ExportEmployeeBeneficiaries(
        [FromBody] EmployeeExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0 || request.Rows == null)
            return BadRequest("Invalid report request.");
        if (request.Rows.Any(x => x == null) || request.Rows.Count > 1048575)
            return BadRequest("Invalid rows or Excel row limit exceeded.");
        IEnumerable<EmployeeReportRow> rows = request.Rows;
        if (dealerIds != null || request.StateId > 0 || request.RegionId > 0 || request.HqId > 0)
        {
            // Match exact stored dealer codes; do not infer location from free text.
            var scopedIds = dealerIds == null ? null : (await dealerIds.ToListAsync(ct)).ToHashSet();
            var master = await _db.DealerRegistrations.AsNoTracking()
                .Where(d => d.DealerCode != null && d.DealerCode != "")
                .Select(d => new { d.Id, d.DealerCode, d.StateId, d.Region, d.HQ })
                .ToListAsync(ct);
            var allowed = master.GroupBy(d => d.DealerCode!.Trim(), StringComparer.Ordinal)
                .Where(g => g.All(d => (scopedIds == null || scopedIds.Contains(d.Id)) &&
                    (request.StateId == 0 || d.StateId == request.StateId) &&
                    (request.RegionId == 0 || d.Region == request.RegionId) &&
                    (request.HqId == 0 || d.HQ == request.HqId)))
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            rows = rows.Where(x => !string.IsNullOrWhiteSpace(x.DealerCode) && allowed.Contains(x.DealerCode.Trim()));
        }
        if (!rows.Any()) return NotFound("No data available for the selected filters.");
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Employee Beneficiary Report");
        string[] headers = { "BeneficiaryID", "DealerCode", "EmployeeName", "BeneficiaryName", "DOB", "Relationship", "MaritalStatus", "EducationalQualification" };
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        int row = 2;
        foreach (var item in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (item.BeneficiaryId.HasValue)
                sheet.Cell(row, 1).Value = item.BeneficiaryId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sheet.Cell(row, 2).Value = item.DealerCode ?? "";
            sheet.Cell(row, 3).Value = item.EmployeeName ?? "";
            sheet.Cell(row, 4).Value = item.BeneficiaryName ?? "";
            if (item.DOB.HasValue && item.DOB.Value.Year > 1)
                sheet.Cell(row, 5).Value = item.DOB.Value.Date;
            sheet.Cell(row, 6).Value = item.Relationship ?? "";
            sheet.Cell(row, 7).Value = item.MaritalStatus ?? "";
            sheet.Cell(row, 8).Value = item.EducationalQualification ?? "";
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        sheet.Column(5).Style.DateFormat.Format = "dd-MM-yyyy";
        double[] widths = { 18, 18, 36, 36, 16, 20, 20, 45 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Employee_Beneficiary_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    [HttpPost("export-welfare-schemes")]
    public async Task<IActionResult> ExportWelfareSchemes(
        [FromBody] BeneficiaryExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0)
            return BadRequest("Invalid location filter.");
        var dealers = _db.DealerRegistrations.AsNoTracking().AsQueryable();
        if (dealerIds != null) dealers = dealers.Where(d => dealerIds.Contains(d.Id));
        if (request.StateId > 0) dealers = dealers.Where(d => d.StateId == request.StateId);
        if (request.RegionId > 0) dealers = dealers.Where(d => d.Region == request.RegionId);
        if (request.HqId > 0) dealers = dealers.Where(d => d.HQ == request.HqId);
        var applications = await _db.WelfareApplications.AsNoTracking()
            .Include(a => a.Approvals).Include(a => a.Documents)
            .Where(a => a.Status != WelfareApplicationStatus.Draft && a.Status != WelfareApplicationStatus.Cancelled)
            .Where(a => dealers.Any(d => d.Id == a.DealerId))
            .OrderByDescending(a => a.ApplicationDate).ThenByDescending(a => a.Id).ToListAsync(ct);
        var master = await dealers.ToDictionaryAsync(d => d.Id, ct);
        var states = await _db.States.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.StateName, ct);
        var regions = await _db.Regions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.RegionName, ct);
        var districts = await _db.Districts.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.DistrictName, ct);
        var hqs = await _db.Headquarters.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.HeadquarterName, ct);
        var emails = (await _db.DealerOwnershipInfos.AsNoTracking()
            .Where(o => dealers.Any(d => d.Id == o.DealerId)).OrderBy(o => o.Id)
            .Select(o => new { o.DealerId, o.Email }).ToListAsync(ct)).ToLookup(o => o.DealerId);
        if (applications.Count == 0) return NotFound("No data available for the selected filters.");
        if (applications.Count > 1048575) return BadRequest("Excel row limit exceeded.");
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Welfare Scheme Report");
        string[] headers = { "WelfareRequistitionFormID", "State", "Region", "District", "HQ", "Name",
            "Address", "Email", "Phone", "DLRCode", "DealershipNature", "QuantityLifted",
            "BeneficiaryGroup", "SubDealerName", "SubDealerID", "Nominee", "NameofBeneficiary", "BeneficiaryAge",
            "BeneficiaryDOB", "WelfareScheme", "Course", "Year", "CollegeName", "RelationShip",
            "DateOfMarriage", "FilePath", "CandidateName", "CandidateFather", "ExamninationAppeared", "NameOfBoard",
            "MaximumMarks", "MarksObtained", "Percentage", "Year1", "Urea1", "DAP1",
            "Twenty1", "SSP1", "Total1", "Average1", "SPTurnover1", "Year2",
            "Urea2", "DAP2", "Twenty2", "SSP2", "Total2", "Average2",
            "SPTurnover2", "Year3", "Urea3", "DAP3", "Twenty3", "SSP3",
            "Total3", "Average3", "SPTurnover3", "FinalAverage", "MOComments", "MORecommendation",
            "RMComments", "RMRecommendation", "SMMComments", "SMMRecommendation", "SDWAComments", "SDWARecommendation",
            "SDWAFinalComments", "SDWAFinalRecommendation", "MO", "RM", "SMM", "SDWA",
            "ChequeNumber", "MOApproval", "RMApproval", "SMMApproval", "SDWAApproval", "SDWAFinalApproval",
            "WSInTime", "Status" };
        var columns = headers.Select((name, index) => new { name, index }).ToDictionary(x => x.name, x => x.index + 1);
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        int row = 2;
        foreach (var a in applications)
        {
            ct.ThrowIfCancellationRequested();
            var d = master[a.DealerId];
            void Put(string key, object? value)
            {
                if (value == null) return;
                var cell = sheet.Cell(row, columns[key]);
                switch (value)
                {
                    case DateTime date when date.Year > 1:
                        cell.Value = date; cell.Style.DateFormat.Format = key.EndsWith("Approval", StringComparison.Ordinal) || key == "WSInTime" ? "dd-MM-yyyy HH:mm" : "dd-MM-yyyy"; break;
                    case DateTime _: break;
                    case int n: cell.Value = n; break;
                    case decimal n: cell.Value = n; break;
                    case double n: cell.Value = n; break;
                    default: cell.Value = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""; break;
                }
            }
            Put("WelfareRequistitionFormID", a.Id);
            Put("State", Lookup(states, d.StateId)); Put("Region", a.Region ?? Lookup(regions, d.Region));
            Put("District", a.District ?? Lookup(districts, d.DistrictId)); Put("HQ", Lookup(hqs, d.HQ));
            Put("Name", a.DealerName); Put("Address", Address(d.ShopNoORRoomNoOrBlockNo, d.Street, d.SubVillage, d.Village, d.Block));
            Put("Email", emails[d.Id].FirstOrDefault()?.Email); Put("Phone", a.MobileNumber); Put("DLRCode", a.DealerCode);
            Put("DealershipNature", a.DealershipNature); Put("QuantityLifted", a.QuantityLifted);
            Put("BeneficiaryGroup", a.BeneficiaryGroup); Put("SubDealerName", a.SubDealerName);
            Put("Nominee", a.NomineeName); Put("NameofBeneficiary", a.BeneficiaryName);
            if ((object?)a.BeneficiaryDateOfBirth is DateTime dob) Put("BeneficiaryAge", Age(dob, a.ApplicationDate));
            Put("BeneficiaryDOB", a.BeneficiaryDateOfBirth);
            Put("WelfareScheme", SDWAWelfareApplicationController.GetSchemeDisplayName(a.SchemeName));
            Put("Course", a.Course); Put("Year", a.EduYear); Put("CollegeName", a.CollegeName);
            Put("RelationShip", a.NomineeRelationship); Put("DateOfMarriage", a.MarriageDate);
            Put("FilePath", string.Join("; ", a.Documents.OrderBy(x => x.UploadedAt).Select(x => "api/WelfareSchemeApproval/document/" + x.Id)));
            Put("CandidateName", a.MeritCandidateName); Put("CandidateFather", a.MeritFatherName);
            Put("ExamninationAppeared", a.ExaminationAppeared); Put("NameOfBoard", a.BoardName);
            Put("MaximumMarks", a.MaximumMarks); Put("MarksObtained", a.MarksObtained); Put("Percentage", a.MeritPercentage);
            foreach (var stage in new[] { (AppRole.MO, "MO"), (AppRole.RM, "RM"), (AppRole.SMM, "SMM"), (AppRole.AVP, "SDWA"), (AppRole.RMD, "SDWAFinal") })
            {
                var step = a.Approvals.Where(x => x.ApprovalLevel == stage.Item1).OrderByDescending(x => x.ApprovedAt).ThenByDescending(x => x.CreatedAt).FirstOrDefault();
                if (step == null) continue;
                Put(stage.Item2 + "Comments", string.Join("; ", new[] { step.Remarks, step.Comment }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()));
                Put(stage.Item2 + "Recommendation", string.IsNullOrWhiteSpace(step.Recommendation) ? step.ApprovalStatus.ToString() : step.Recommendation);
                Put(stage.Item2 + "Approval", step.ApprovedAt);
                // Legacy officer ID columns intentionally blank: ApprovedBy stores display name, not legacy ID.
            }
            Put("ChequeNumber", a.ChequeNumber);
            Put("WSInTime", a.ApplicationDate); Put("Status", WelfareSchemeApprovalController.GetStatusDisplayName(a.Status));
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true; header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White; sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        for (int i = 1; i <= headers.Length; i++) sheet.Column(i).Width = 20;
        foreach (var key in new[] { "Name", "Address", "Email", "Nominee", "NameofBeneficiary", "FilePath", "Course", "CollegeName", "MOComments", "RMComments", "SMMComments", "SDWAComments", "SDWAFinalComments" }) sheet.Column(columns[key]).Width = 40;
        using var stream = new MemoryStream(); workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Welfare_Scheme_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    [HttpPost("export")]
    public async Task<IActionResult> Export([FromBody] ExportRequest request, CancellationToken ct)
    {
        var (allowedAccess, dealerIds) = await ResolveReportAccessAsync(ct);
        if (!allowedAccess) return Forbid();
        if (request.StateId < 0 || request.RegionId < 0 || request.HqId < 0)
            return BadRequest("Invalid location filter.");
        var today = DateTime.Today;

        var query = _db.DealerRegistrations.AsNoTracking().AsQueryable();
        if (dealerIds != null) query = query.Where(x => dealerIds.Contains(x.Id));
        if (request.StateId > 0) query = query.Where(x => x.StateId == request.StateId);
        if (request.RegionId > 0) query = query.Where(x => x.Region == request.RegionId);
        if (request.HqId > 0) query = query.Where(x => x.HQ == request.HqId);
        var dealers = await query.OrderBy(x => x.StateId).ThenBy(x => x.Region)
            .ThenBy(x => x.HQ).ThenBy(x => x.Id).ToListAsync(ct);
        if (dealers.Count == 0) return NotFound("No dealer records match the filters.");
        var ids = dealers.Select(x => x.Id).ToArray();
        var states = await _db.States.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.StateName, ct);
        var regions = await _db.Regions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.RegionName, ct);
        var districts = await _db.Districts.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.DistrictName, ct);
        var hqs = await _db.Headquarters.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.HeadquarterName, ct);
        var relationships = await _db.Relationships.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var owners = (await _db.DealerOwnershipInfos.AsNoTracking().Where(x => ids.Contains(x.DealerId))
            .OrderBy(x => x.Id).ToListAsync(ct)).ToLookup(x => x.DealerId);
        var ownerIds = owners.SelectMany(x => x).Select(x => x.Id).ToArray();
        var families = (await _db.PartnerFamilyDetails.AsNoTracking()
            .Where(x => ownerIds.Contains(x.OwnershipPartnerId)).OrderBy(x => x.Id).ToListAsync(ct))
            .ToLookup(x => x.OwnershipPartnerId);
        var histories = (await _db.DealerApprovalHistories.AsNoTracking().Where(x => ids.Contains(x.DealerId))
            .OrderByDescending(x => x.ApprovedAt).ThenByDescending(x => x.Id).ToListAsync(ct))
            .ToLookup(x => x.DealerId);
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Dealer Report");
        var columns = Headers.Select((name, index) => new { name, index })
            .ToDictionary(x => x.name, x => x.index + 1, StringComparer.Ordinal);
        for (int c = 0; c < Headers.Length; c++) sheet.Cell(1, c + 1).Value = Headers[c];
        var notes = workbook.Worksheets.Add("Export Notes");
        notes.Cell(1, 1).Value = "Reporting assumptions / unavailable fields";
        var noteRows = new List<string>
     {
         "MD is first ownership by ascending Id; partners/directors limited to 10.",
         "Email uses first ownership record. Entity types determine partner/director columns.",
         "Approval remarks are latest recorded per role, not guaranteed to be in the current approval cycle.",
         "RM/SMM recommendations use current registration flags. MO recommendation uses latest MO history.",
         "Legacy MO/RM/SMM/SDWA status columns, PhoneOff/PhoneRes, partner shares, declaration and payment confirmation are blank without verified mapping.",
         "Sole proprietor: PartnerName/PartnerAge contain family beneficiaries; Nomi contains proprietor name. Beneficiary address/share are blank. Partnership/LLP retain existing mapping.",
         request.UseCurrentIdForDbmemid ? "DBMEMID uses current registration Id by operator selection (not legacy ID)." : "DBMEMID is blank because the legacy ID is not mapped."
     };
        int row = 2;
        int truncatedOwners = 0;
        int truncatedBeneficiaries = 0;
        foreach (var d in dealers)
        {
            ct.ThrowIfCancellationRequested();
            void Text(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) sheet.Cell(row, columns[key]).Value = value; }
            void Num(string key, decimal? value) { if (value.HasValue) sheet.Cell(row, columns[key]).Value = value.Value; }
            var people = owners[d.Id].ToList();
            var first = people.FirstOrDefault();
            if (request.UseCurrentIdForDbmemid) Num("DBMEMID", d.Id);
            Text("State", Lookup(states, d.StateId));
            Text("Region", Lookup(regions, d.Region));
            Text("NameFirm", d.FirmName);
            Text("Address", Address(d.ShopNoORRoomNoOrBlockNo, d.Street, d.SubVillage, d.Village, d.Block));
            Text("Pincode", d.PinCode);
            Text("District", Lookup(districts, d.DistrictId));
            Text("HQ", Lookup(hqs, d.HQ));
            Text("Taluk", d.Taluk);
            Text("Mobile", d.OfficialContactNumber);
            Text("Email", first?.Email);
            Text("DealerCode", d.DealerCode);
            Text("DealerShipNature", d.EntityType switch
            {
                EntityType.soleProprietor => "Proprietorship",
                EntityType.Partnership => "Partnership",
                EntityType.LLP => "LLP",
                EntityType.PvtLtd => "Private Limited",
                EntityType.PubLtd => "Public Limited",
                EntityType.Society => "Society",
                _ => ""
            });
            bool retail = !string.IsNullOrWhiteSpace(d.RetailFertilizerLicenseNumber);
            bool wholesale = !string.IsNullOrWhiteSpace(d.WholeSaleFertilizerLicenseNumber);
            Text("DealerType", retail && wholesale ? "Both" : retail ? "Retailer" : wholesale ? "Wholesaler" : "");
            Text("FmsIDRT", d.RetailmFMSCode); Text("FmsIDWS", d.WholesalemFMSCode);
            Text("ManagingDirector", first?.Name);
            string OwnerAddress(DealerOwnershipInfo o) => Address(o.ShopNoORRoomNoOrBlockNo, o.Street,
                o.SubVillage, o.Village, o.Block, o.Taluk, Lookup(districts, o.DistrictId), Lookup(states, o.StateId), o.PinCode);
            if (d.EntityType == EntityType.soleProprietor && first != null)
            {
                Text("SelfName", first.Name); Num("SelfAge", Age(first.DOB, today)); Text("SelfAdd", OwnerAddress(first));
                // Client format: proprietor is nominee; family members are beneficiaries.
                var beneficiaries = families[first.Id].ToList();
                if (beneficiaries.Count > 10) truncatedBeneficiaries++;
                for (int i = 0; i < Math.Min(10, beneficiaries.Count); i++)
                {
                    var beneficiary = beneficiaries[i];
                    int n = i + 1;
                    Text("PartnerName" + n, beneficiary.FamilyMemberName);
                    Num("PartnerAge" + n, Age(beneficiary.DateOfBirth, today));
                    Text("Nomi" + n, first.Name);
                    // Family entity has no verified address or share fields.
                }
            }
            if (d.EntityType == EntityType.Partnership || d.EntityType == EntityType.LLP)
            {
                if (people.Count > 10) truncatedOwners++;
                for (int i = 0; i < Math.Min(10, people.Count); i++)
                {
                    var o = people[i]; int n = i + 1;
                    Text("PartnerName" + n, o.Name); Num("PartnerAge" + n, Age(o.DOB, today));
                    Text("PartnerAdd" + n, OwnerAddress(o));
                    var nominees = families[o.Id].Where(f => string.Equals(Lookup(relationships, f.RelationshipId)?.Trim(), "Nominee", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (nominees.Count == 1) Text("Nomi" + n, nominees[0].FamilyMemberName);
                }
            }
            if (d.EntityType == EntityType.PvtLtd || d.EntityType == EntityType.PubLtd)
            {
                if (people.Count > 10) truncatedOwners++;
                for (int i = 0; i < Math.Min(10, people.Count); i++)
                {
                    var o = people[i]; int n = i + 1;
                    Text("DirName" + n, o.Name); Num("DirAge" + n, Age(o.DOB, today)); Text("DirAdd" + n, OwnerAddress(o));
                }
            }
            if (d.DateOfAppointment.Year > 1) Num("YearOfJoining", d.DateOfAppointment.Year);
            DealerApprovalHistory? Latest(params string[] roles) => histories[d.Id].FirstOrDefault(h => roles.Contains(h.Role, StringComparer.OrdinalIgnoreCase));
            var mo = Latest("MO"); var rm = Latest("RM", "RMD"); var sm = Latest("SMM", "SMD");
            Text("MOComments", mo?.Remarks); if (mo != null) Text("MORecommendation", Approval(mo.IsApproved));
            Text("RMComments", rm?.Remarks); Text("RMRecommendation", Approval(d.RMApproved));
            Text("SMMComments", sm?.Remarks); Text("SMMRecommendation", Approval(d.SMApproved));
            row++;
        }
        noteRows.Add("Dealers exceeding 10 partner/director slots: " + truncatedOwners);
        noteRows.Add("Sole proprietors exceeding 10 beneficiary slots: " + truncatedBeneficiaries);
        for (int i = 0; i < noteRows.Count; i++) notes.Cell(i + 2, 1).Value = noteRows[i];
        notes.Column(1).Width = 110; notes.Column(1).Style.Alignment.WrapText = true;
        notes.RowsUsed().AdjustToContents();
        var header = sheet.Range(1, 1, 1, Headers.Length);
        header.Style.Font.Bold = true; header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        header.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, row - 1, Headers.Length).SetAutoFilter();
        for (int c = 1; c <= Headers.Length; c++) sheet.Column(c).Width = 18;
        foreach (var key in new[] { "NameFirm", "Address", "Email", "ManagingDirector", "SelfAdd" }) sheet.Column(columns[key]).Width = 35;
        using var stream = new MemoryStream(); workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Dealer_Client_Report_{today:yyyyMMdd}.xlsx");
    }

    private static string? Lookup(Dictionary<int, string> map, int? id) => id.HasValue && map.TryGetValue(id.Value, out var value) ? value : null;
    private static string Address(params string?[] parts) => string.Join(", ", parts.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));
    private static int? Age(DateTime dob, DateTime today) => dob.Year <= 1 || dob.Date > today.Date ? null : today.Year - dob.Year - (dob.Date > today.AddYears(-(today.Year - dob.Year)).Date ? 1 : 0);
    private static string Approval(bool? value) => value == true ? "Approved" : value == false ? "Send Back / Rejected" : "Pending";
}
