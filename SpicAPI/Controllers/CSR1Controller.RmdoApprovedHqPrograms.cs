using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    public partial class CSR1Controller
    {
        // Physical HQ only. The existing RMDO office, submit, manual and import
        // endpoints in the other partial controller remain unchanged.
        [Authorize]
        [HttpGet("rmdo-approved-hq-programs")]
        public async Task<IActionResult> GetRmdoSelectedPhysicalHqApprovedPrograms([FromQuery] int targetHeadquarterId)
        {
            if (targetHeadquarterId <= 0)
                return BadRequest(new { message = "Select a valid headquarters." });

            // Same authenticated assignment checks as BudgetController's working
            // ResolveRmdoBudgetTargetsAsync. Never use the creator or primary HQ
            // as the selected budget's ownership boundary.
            if (!string.Equals(User.FindFirst(ClaimTypes.Role)?.Value, AppRole.RMD.ToString(),
                    StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(CurrentUserId, out _) ||
                !int.TryParse(User.FindFirst("spic:state_id")?.Value, out var stateId) || stateId <= 0 ||
                !int.TryParse(User.FindFirst("spic:region_id")?.Value, out var regionId) || regionId <= 0)
                return Forbid();

            var logins = await _db.Set<Employeelogin>().AsNoTracking()
                .Where(x => x.UserId == CurrentUserId && x.IsActive && x.Role == AppRole.RMD &&
                            x.StateId == stateId && x.RegionId == regionId)
                .Select(x => new { x.HeadquartersIds, x.HeadquartersId, x.RegionIds })
                .Take(2).ToListAsync();

            if (logins.Count != 1 || (logins[0].RegionIds != null &&
                (logins[0].RegionIds.Length != 1 || logins[0].RegionIds[0] != regionId)))
                return Forbid();

            var login = logins[0];
            var assignedIds = (login.HeadquartersIds ?? new[] { login.HeadquartersId })
                .Where(x => x > 0).Distinct().ToArray();
            if (!assignedIds.Contains(targetHeadquarterId)) return Forbid();

            if (!await _db.Set<Region>().AsNoTracking().AnyAsync(x =>
                    x.Id == regionId && x.StateId == stateId && x.IsActive) ||
                !await _headquarterRepo.GetAll().AsNoTracking().AnyAsync(x =>
                    x.Id == targetHeadquarterId && x.RegionId == regionId && x.IsActive))
                return Forbid();

            // Reuse CSR1's actual configured cutoff, not BudgetController's
            // historical fixed day 26. Determine the FY from the target month.
            var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
                TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));
            int cutoffDay;
            try { cutoffDay = await GetCSR1CutoffDayAsync(); }
            catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
            var targetMonth = AllowedProgramMonth(now, cutoffDay);
            var month = targetMonth.Month;
            var year = targetMonth.Year;
            int fyStartYear = month >= 4 ? year : year - 1;
            var targetFinancialYear = $"FY {fyStartYear % 100:D2}-{(fyStartYear + 1) % 100:D2}";
            var financialYearIds = await _db.Set<FinancialYear>().AsNoTracking()
                .Where(x => x.Name != null && x.Name.Trim() == targetFinancialYear)
                .Select(x => x.Id).Take(2).ToListAsync();
            if (financialYearIds.Count != 1)
                return BadRequest(new { message = $"A unique Financial Year '{targetFinancialYear}' is required." });
            int fyId = financialYearIds[0];

            // Budget scope comes from the persisted parent. This includes plans
            // prepared by RMDO or MDO and approved by the normal workflow.
            // Do NOT filter by the creator or the user's primary headquarters.
            var rows = await _db.Set<BudgetProgramMains>().AsNoTracking()
                .Where(main => main.StateId == stateId && main.RegionId == regionId &&
                    main.HeadQuartersId == targetHeadquarterId &&
                    main.Status == BudgetProgramStatus.Approved)
                .SelectMany(main => main.Programs.Where(program => program.ProgramBudget > 0)
                    .Select(program => new
                    {
                        Id = program.Id,
                        ProgramId = program.ProgramId,
                        ProgramTypeId = program.Program != null ? program.Program.ProgramTypeId : 0,
                        ProgramType = program.Program != null && program.Program.ProgramType != null
                            ? program.Program.ProgramType.Name : "",
                        ProgramName = program.Program != null ? program.Program.Name : "",
                        TotalBudget = program.ProgramBudget,
                        Status = main.Status,
                        FinancialYearId = main.FinancialYearId,
                        FinancialYear = main.FinancialYear != null ? main.FinancialYear.Name : "",
                        StateId = main.StateId,
                        RegionId = main.RegionId,
                        HeadQuartersId = main.HeadQuartersId,
                        AprilCount = program.AprilCount,
                        MayCount = program.MayCount,
                        JuneCount = program.JuneCount,
                        JulyCount = program.JulyCount,
                        AugustCount = program.AugustCount,
                        SeptemberCount = program.SeptemberCount,
                        OctoberCount = program.OctoberCount,
                        NovemberCount = program.NovemberCount,
                        DecemberCount = program.DecemberCount,
                        JanuaryCount = program.JanuaryCount,
                        FebruaryCount = program.FebruaryCount,
                        MarchCount = program.MarchCount,
                        AnnualPlannedCount = program.AprilCount + program.MayCount + program.JuneCount +
                            program.JulyCount + program.AugustCount + program.SeptemberCount +
                            program.OctoberCount + program.NovemberCount + program.DecemberCount +
                            program.JanuaryCount + program.FebruaryCount + program.MarchCount,
                        NumberOfPrograms = month == 1 ? program.JanuaryCount :
                            month == 2 ? program.FebruaryCount : month == 3 ? program.MarchCount :
                            month == 4 ? program.AprilCount : month == 5 ? program.MayCount :
                            month == 6 ? program.JuneCount : month == 7 ? program.JulyCount :
                            month == 8 ? program.AugustCount : month == 9 ? program.SeptemberCount :
                            month == 10 ? program.OctoberCount : month == 11 ? program.NovemberCount :
                            program.DecemberCount,
                        // Preserve the existing active CSR1 record-count convention.
                        CompletedPrograms = _db.Set<CSR1>().Count(c =>
                            c.BudgetProgramId == program.Id && c.ProgramMonth == month &&
                            c.ProgramYear == year && c.IsActive),
                        Beneficiaries = ""
                    }))
                .OrderBy(x => x.FinancialYearId).ThenBy(x => x.ProgramType).ThenBy(x => x.ProgramName)
                .ToListAsync();

            var eligiblePrograms = rows.Where(x => x.FinancialYearId == fyId &&
                    x.NumberOfPrograms > 0 && x.NumberOfPrograms > x.CompletedPrograms)
                .Select(x => new
                {
                    x.Id,
                    x.ProgramId,
                    x.ProgramTypeId,
                    x.ProgramType,
                    x.ProgramName,
                    x.TotalBudget,
                    x.Status,
                    x.FinancialYearId,
                    x.FinancialYear,
                    x.StateId,
                    x.RegionId,
                    x.HeadQuartersId,
                    x.AprilCount,
                    x.MayCount,
                    x.JuneCount,
                    x.JulyCount,
                    x.AugustCount,
                    x.SeptemberCount,
                    x.OctoberCount,
                    x.NovemberCount,
                    x.DecemberCount,
                    x.JanuaryCount,
                    x.FebruaryCount,
                    x.MarchCount,
                    x.NumberOfPrograms,
                    x.CompletedPrograms,
                    RemainingPrograms = Math.Max(0m, (decimal)x.NumberOfPrograms - x.CompletedPrograms),
                    x.Beneficiaries
                }).ToList();

            // Read-only context for an empty eligibility list. This data is never
            // bound to the Apply button or used as an application budget ID.
            var approvedPlans = rows.Where(x => eligiblePrograms.Count == 0 && x.AnnualPlannedCount > 0)
                .Select(x => new
                {
                    x.FinancialYearId,
                    x.FinancialYear,
                    x.ProgramType,
                    x.ProgramName,
                    BudgetPerProgram = x.TotalBudget,
                    x.AnnualPlannedCount,
                    TargetMonthPlannedCount = x.FinancialYearId == fyId ? (decimal?)x.NumberOfPrograms : null,
                    TargetMonthUsedCount = x.FinancialYearId == fyId ? (int?)x.CompletedPrograms : null
                }).ToList();

            return Ok(new
            {
                targetHeadquarterId,
                stateId,
                regionId,
                targetMonth,
                targetFinancialYear,
                targetFinancialYearId = fyId,
                eligiblePrograms,
                approvedPlans
            });
        }
    }
}
