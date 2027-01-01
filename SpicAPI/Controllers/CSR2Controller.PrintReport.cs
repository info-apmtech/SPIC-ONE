using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    public partial class CSR2Controller
    {
        // Printed completion report; only for an approved CSR-2 the caller can already see.
        [HttpGet("{id:int}/print-report")]
        public async Task<IActionResult> GetPrintReport(int id)
        {
            var ct = HttpContext.RequestAborted;
            var report = await _db.Set<CSR2>().AsNoTracking()
                .Include(x => x.Participants)
                .Include(x => x.Employees)
                .Include(x => x.Products1)
                .Include(x => x.Products2)
                .Include(x => x.Products3)
                .Include(x => x.Expenses)
                .AsSplitQuery()
                .FirstOrDefaultAsync(x => x.Id == id, ct);
            if (report == null) return NotFound();

            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound("Approved CSR1 not available or access denied.");
            if (report.Status != CSR2Status.Approved)
                return BadRequest("Only an approved CSR-2 can be printed.");

            // Location: the CSR-1 headquarters, else the applicant's login assignment.
            var applicant = await _db.Set<Employeelogin>().AsNoTracking()
                .Where(x => x.UserId == csr1.CreatedBy && x.IsActive)
                .FirstOrDefaultAsync(ct);
            var hqId = csr1.HeadquarterId.GetValueOrDefault();
            var hq = await _db.Headquarters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == hqId, ct);
            var regionId = hq?.RegionId ?? applicant?.RegionId ?? 0;
            var region = await _db.Regions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == regionId, ct);
            var stateId = region?.StateId ?? applicant?.StateId ?? 0;
            var state = await _db.States.AsNoTracking().FirstOrDefaultAsync(x => x.Id == stateId, ct);
            var district = await _db.Districts.AsNoTracking()
                .Where(x => x.Id == csr1.LocationId).Select(x => x.DistrictName).FirstOrDefaultAsync(ct);
            var programName = await _db.Set<ProgramMaster>().AsNoTracking()
                .Where(x => x.Id == csr1.ProgramId).Select(x => x.Name).FirstOrDefaultAsync(ct);

            // Villages are those of the participating registered farmers.
            var farmerIds = report.Participants
                .Where(x => x.ParticipantSource == "SasFarmers" && x.ParticipantSourceId.HasValue)
                .Select(x => x.ParticipantSourceId!.Value).ToList();
            var villages = await _db.Set<SasFarmer>().AsNoTracking()
                .Where(x => farmerIds.Contains(x.Id) && x.Village != null)
                .Select(x => x.Village!).ToListAsync(ct);

            // One row per crop, listing the products of every focus group it belongs to.
            var groups = report.Products1.Select(x => (x.CropId, x.ProductId))
                .Concat(report.Products2.Select(x => (x.CropId, x.ProductId)))
                .Concat(report.Products3.Select(x => (x.CropId, x.ProductId)))
                .ToList();
            var cropIds = groups.SelectMany(x => x.CropId).Distinct().ToList();
            var productIds = groups.SelectMany(x => x.ProductId).Distinct().ToList();
            var cropNames = await _db.Crops.AsNoTracking()
                .Where(x => cropIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            var productNames = await _db.Products.AsNoTracking()
                .Where(x => productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);

            var expenseIds = report.Expenses.Select(x => x.ExpenseInformationId).Distinct().ToList();
            var expenseNames = await _db.Set<ExpenseInformation>().AsNoTracking()
                .Where(x => expenseIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);

            async Task<string> PersonAsync(string? userId)
            {
                if (string.IsNullOrWhiteSpace(userId)) return "-";
                var person = await (
                    from login in _db.Set<Employeelogin>().AsNoTracking()
                    join employee in _db.Set<EmployeeInformation>().AsNoTracking()
                        on login.EmployeeInformationID equals employee.Id
                    where login.UserId == userId
                    orderby login.IsActive descending
                    select new { employee.Name, employee.EmployeeCode, login.Role }
                ).FirstOrDefaultAsync(ct);
                return person == null ? "-" : $"{person.Name}, {person.EmployeeCode}, {person.Role}";
            }

            return Ok(new CSR2PrintReportDto
            {
                State = state?.StateName ?? "",
                Region = region?.RegionName ?? "",
                Headquarters = hq?.HeadquarterName ?? "",
                SanctionNo = csr1.SanctionNo ?? "",
                ProgramName = programName ?? "",
                District = district ?? "",
                ProgramStart = report.ActualEventDate,
                ProgramEnd = report.IsMultiDayEvent ? report.EventEndDate : report.ActualEventDate,
                VillagesCovered = villages.Select(x => x.Trim().ToUpperInvariant())
                    .Where(x => x.Length > 0).Distinct().Count(),
                Farmers = report.Participants.Count(x => string.Equals(x.Role, "Farmer", StringComparison.OrdinalIgnoreCase)),
                Dealers = report.Participants.Count(x => string.Equals(x.Role, "Dealer", StringComparison.OrdinalIgnoreCase)),
                SpicOfficials = report.Employees.Count,
                Crops = cropIds.Where(cropNames.ContainsKey).Select(cropId => new CSR2PrintCropDto
                {
                    Crop = cropNames[cropId],
                    Products = string.Join(", ", groups.Where(g => g.CropId.Contains(cropId))
                        .SelectMany(g => g.ProductId).Distinct()
                        .Where(productNames.ContainsKey).Select(p => productNames[p]))
                }).ToList(),
                Expenses = report.Expenses.Where(x => x.ActualAmount > 0)
                    .OrderBy(x => x.ExpenseInformationId).ThenBy(x => x.Id)
                    .Select(x => new CSR2PrintExpenseDto
                    {
                        Name = expenseNames.GetValueOrDefault(x.ExpenseInformationId) ?? "",
                        VoucherNumber = x.BillNo ?? "",
                        VoucherDate = x.ExpenseDate,
                        Amount = x.ActualAmount ?? 0
                    }).ToList(),
                Outcome = report.Remarks ?? "",
                GeneratedBy = await PersonAsync(report.CreatedBy),
                // The final approver: single-level, or the last stage of a late record.
                ApprovedBy = await PersonAsync(report.ApprovedBy),
                ReimbursementTo = await PersonAsync(report.ValidateBy)
            });
        }
    }
}
