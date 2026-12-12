using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using SPIC.Core.DTOs;

namespace SpicAPI.Controllers
{
    // CSR-1 only. Existing BudgetController routes and other roles are not changed.
    public partial class CSR1Controller
    {
        private static bool IsCsr1RmdoRole(string? value) =>
            string.Equals(value?.Trim(), "RMD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value?.Trim(), "RMDO", StringComparison.OrdinalIgnoreCase);

        private bool IsCsr1RmdoCaller => User.FindAll(ClaimTypes.Role).Any(x => IsCsr1RmdoRole(x.Value));

        private sealed class Csr1RmdoTargetContext
        {
            public int StateId { get; init; }
            public int RegionId { get; init; }
            public string State { get; init; } = "";
            public string Region { get; init; } = "";
            public List<Csr1RmdoTargetOption> Targets { get; init; } = new();
            public List<Csr1RmdoTargetOption> EventHeadquarters { get; init; } = new();
        }

        private sealed class Csr1RmdoTargetOption
        {
            public int Id { get; init; }
            public string Name { get; init; } = "";
        }

        private async Task<Csr1RmdoTargetContext?> ResolveCsr1RmdoTargetsAsync()
        {
            if (!IsCsr1RmdoCaller || CurrentUserId == "System") return null;
            if (!int.TryParse(User.FindFirst("spic:state_id")?.Value, out var stateId) || stateId <= 0 ||
                !int.TryParse(User.FindFirst("spic:region_id")?.Value, out var regionId) || regionId <= 0) return null;

            // Use the current employee assignment as the authority, not client-supplied HQs.
            var caller = await _db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == CurrentUserId);
            if (caller == null || !IsCsr1RmdoRole(caller.Role.ToString())) return null;
            var assignments = await _db.Employeelogins.AsNoTracking()
                .Where(x => x.UserId == CurrentUserId).Take(2).ToListAsync();
            if (assignments.Count != 1) return null;
            var assignment = assignments[0];
            if (Convert.ToInt32(assignment.StateId) != stateId || Convert.ToInt32(assignment.RegionId) != regionId) return null;

            var state = await _db.States.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == stateId && x.IsActive);
            var region = await _db.Regions.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == regionId && x.StateId == stateId && x.IsActive);
            if (state == null || region == null) return null;

            // Preserve the existing three-state assignment rule. An explicitly empty
            // multi-HQ array does NOT fall back to a stale primary HQ.
            var assigned = assignment.HeadquartersIds ?? new[] { Convert.ToInt32(assignment.HeadquartersId) };
            var allowedIds = assigned.Where(x => x > 0).Distinct().ToArray();
            var regionHqs = await _headquarterRepo.GetAll().AsNoTracking()
                .Where(x => x.IsActive && x.RegionId == regionId)
                .OrderBy(x => x.HeadquarterName)
                .Select(x => new Csr1RmdoTargetOption { Id = x.Id, Name = x.HeadquarterName })
                .ToListAsync();

            // Only assigned HQs may be budget targets. Actual event HQ for the office
            // is separate, and is used by the unchanged sanction generator.
            var hqs = regionHqs.Where(x => allowedIds.Contains(x.Id)).ToList();
            hqs.Insert(0, new Csr1RmdoTargetOption { Id = 0, Name = "Region MDO" });
            return new Csr1RmdoTargetContext
            {
                StateId = stateId,
                RegionId = regionId,
                State = state.StateName,
                Region = region.RegionName,
                Targets = hqs,
                EventHeadquarters = regionHqs
            };
        }

        private static bool IsAllowedCsr1RmdoTarget(Csr1RmdoTargetContext? context, int? target) =>
            target.HasValue && context != null && context.Targets.Any(x => x.Id == target.Value);

        [HttpGet("rmdo-targets")]
        public async Task<IActionResult> GetCsr1RmdoTargets()
        {
            var context = await ResolveCsr1RmdoTargetsAsync();
            if (context == null) return Forbid();
            return Ok(context);
        }

        private async Task<DateTime> GetCsr1RmdoTargetMonthAsync()
        {
            var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));
            return AllowedProgramMonth(now, await GetCSR1CutoffDayAsync());
        }

        private async Task<int?> GetCsr1RmdoFinancialYearAsync(DateTime month)
        {
            var start = month.Month >= 4 ? month.Year : month.Year - 1;
            var name = $"FY {start % 100:D2}-{(start + 1) % 100:D2}";
            var ids = await _db.Set<FinancialYear>().AsNoTracking()
                .Where(x => x.Name != null && x.Name.Trim() == name)
                .Select(x => x.Id).Take(2).ToListAsync();
            return ids.Count == 1 ? ids[0] : null;
        }

        private IQueryable<BudgetProgramMains> Csr1RmdoBudgetParents(Csr1RmdoTargetContext context, int target, int fyId)
        {
            var query = _db.Set<BudgetProgramMains>().AsNoTracking().Where(x =>
                x.StateId == context.StateId && x.RegionId == context.RegionId &&
                x.FinancialYearId == fyId && x.Status == BudgetProgramStatus.Approved);
            return target == 0 ? query.Where(x => x.HeadQuartersId == null || x.HeadQuartersId == 0)
                : query.Where(x => x.HeadQuartersId == target);
        }

        [HttpGet("rmdo-approved-programs")]
        public async Task<IActionResult> GetCsr1RmdoApprovedPrograms([FromQuery] int? targetHeadquarterId)
        {
            var context = await ResolveCsr1RmdoTargetsAsync();
            if (!IsAllowedCsr1RmdoTarget(context, targetHeadquarterId)) return Forbid();
            var targetMonth = await GetCsr1RmdoTargetMonthAsync();
            var fyId = await GetCsr1RmdoFinancialYearAsync(targetMonth);
            if (!fyId.HasValue) return BadRequest(new { message = "CSR-1 financial year is missing or ambiguous." });
            int month = targetMonth.Month, year = targetMonth.Year;
            var query = Csr1RmdoBudgetParents(context!, targetHeadquarterId!.Value, fyId.Value);
            var result = await query
                .SelectMany(main =>
                    main.Programs.Select(program => new
                    {
                        Id = program.Id,
                        ProgramId = program.ProgramId,
                        ProgramTypeId = program.Program != null
                            ? program.Program.ProgramTypeId
                            : 0,
                        ProgramType = program.Program != null && program.Program.ProgramType != null
                            ? program.Program.ProgramType.Name
                            : "",
                        ProgramName = program.Program != null
                            ? program.Program.Name
                            : "",

                        // Latest BudgetProgram persisted field.
                        TotalBudget = program.ProgramBudget,

                        // Keep as enum. Razor DTO also uses BudgetProgramStatus.
                        Status = main.Status,

                        FinancialYearId = main.FinancialYearId,
                        FinancialYear = main.FinancialYear != null
                            ? main.FinancialYear.Name
                            : "",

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

                        NumberOfPrograms =
                            month == 1 ? program.JanuaryCount :
                            month == 2 ? program.FebruaryCount :
                            month == 3 ? program.MarchCount :
                            month == 4 ? program.AprilCount :
                            month == 5 ? program.MayCount :
                            month == 6 ? program.JuneCount :
                            month == 7 ? program.JulyCount :
                            month == 8 ? program.AugustCount :
                            month == 9 ? program.SeptemberCount :
                            month == 10 ? program.OctoberCount :
                            month == 11 ? program.NovemberCount :
                            program.DecemberCount,

                        CompletedPrograms = _db.Set<CSR1>()
                            .Count(c =>
                                c.BudgetProgramId == program.Id &&
                                c.ProgramMonth == month &&
                                c.ProgramYear == year &&
                                c.IsActive),

                        Beneficiaries = ""
                    }))
                .OrderBy(x => x.ProgramType)
                .ThenBy(x => x.ProgramName)
                .ToListAsync();

            var response = result.Where(x => x.TotalBudget > 0 && x.NumberOfPrograms > 0).Select(x => new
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

                RemainingPrograms = Math.Max(
                    0m,
                    x.NumberOfPrograms - x.CompletedPrograms),

                x.Beneficiaries
            }).ToList();

            return Ok(response);
        }

        private sealed class Csr1RmdoManualMaster
        {
            public int ProgramId { get; init; }
            public int ProgramTypeId { get; init; }
            public string ProgramType { get; init; } = "";
            public string ProgramName { get; init; } = "";
            public decimal BudgetAmount { get; init; }
            public bool IsChangeAmount { get; init; }
        }

        private async Task<List<Csr1RmdoManualMaster>> LoadCsr1RmdoManualMastersAsync(Csr1RmdoTargetContext context, int target)
        {
            // Regional-office programs use IsRMDO; physical HQ programs use IsMO.
            // State applicability and fixed/changeable rate rules are retained.
            var stateBudgets = _db.Set<ProgramStateBudget>().AsNoTracking()
                .Where(x => x.StateId == context.StateId && x.IsApplicable);
            var rows = await (from program in _programMasterRepo.GetAll().AsNoTracking()
                              join budget in stateBudgets on program.Id equals budget.ProgramId
                              where program.ProgramType != null &&
                                    ((target == 0 && program.IsRMDO == true) || (target > 0 && program.IsMO == true))
                              select new Csr1RmdoManualMaster
                              {
                                  ProgramId = program.Id,
                                  ProgramTypeId = program.ProgramTypeId,
                                  ProgramType = program.ProgramType.Name,
                                  ProgramName = program.Name,
                                  BudgetAmount = budget.BudgetAmount,
                                  IsChangeAmount = program.ProgramType.IsChangeAmount
                              }).ToListAsync();
            // Do not arbitrarily choose between duplicate applicable state master rows.
            return rows.GroupBy(x => x.ProgramId).Where(g => g.Count() == 1).Select(g => g.Single())
                .OrderBy(x => x.ProgramType).ThenBy(x => x.ProgramName).ToList();
        }

        [HttpGet("rmdo-manual-masters")]
        public async Task<IActionResult> GetCsr1RmdoManualMasters([FromQuery] int? targetHeadquarterId)
        {
            var context = await ResolveCsr1RmdoTargetsAsync();
            if (!IsAllowedCsr1RmdoTarget(context, targetHeadquarterId)) return Forbid();
            return Ok(await LoadCsr1RmdoManualMastersAsync(context!, targetHeadquarterId!.Value));
        }

        public sealed class Csr1RmdoManualRequest
        {
            public int? TargetHeadquarterId { get; set; }
            public int ProgramId { get; set; }
            public int Count { get; set; }
            public decimal ProgramBudget { get; set; }
            public int Month { get; set; }
            public int Year { get; set; }
        }

        [HttpPost("rmdo-manual-program")]
        public async Task<IActionResult> SaveCsr1RmdoManualProgram([FromBody] Csr1RmdoManualRequest request)
        {
            if (request == null || request.Count <= 0 || request.ProgramBudget <= 0 || request.ProgramId <= 0 ||
                request.ProgramBudget != Math.Round(request.ProgramBudget, 2))
                return BadRequest(new { message = "Enter a valid program, count and budget (maximum two decimals)." });
            try
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var context = await ResolveCsr1RmdoTargetsAsync();
                if (!IsAllowedCsr1RmdoTarget(context, request.TargetHeadquarterId)) return Forbid();
                var target = request.TargetHeadquarterId!.Value;
                var targetMonth = await GetCsr1RmdoTargetMonthAsync();
                if (targetMonth.Month != request.Month || targetMonth.Year != request.Year)
                    return BadRequest(new { message = "Target CSR-1 month changed. Reopen Add Program." });
                var fyId = await GetCsr1RmdoFinancialYearAsync(targetMonth);
                if (!fyId.HasValue) return BadRequest(new { message = "CSR-1 financial year is missing or ambiguous." });
                var masters = await LoadCsr1RmdoManualMastersAsync(context!, target);
                var master = masters.SingleOrDefault(x => x.ProgramId == request.ProgramId);
                if (master == null) return BadRequest(new { message = "Program is not applicable to the selected budget target." });
                if (!master.IsChangeAmount && request.ProgramBudget != master.BudgetAmount)
                    return BadRequest(new { message = "Budget must match the state program master amount." });
                // Same emergency allocation path/status as BudgetController.SaveManualProgram.
                // No change to annual budget allocation or existing approved plans.
                var main = new BudgetProgramMains
                {
                    StateId = context!.StateId,
                    RegionId = context.RegionId,
                    HeadQuartersId = target == 0 ? (int?)null : target,
                    FinancialYearId = fyId.Value,
                    Status = BudgetProgramStatus.Approved,
                    ApprovedAmount = 0m,
                    CreatedBy = CurrentUserId,
                    CreatedAt = DateTime.Now
                };
                var amount = request.ProgramBudget * request.Count;
                main.AllocatedAmount = amount;
                var item = new BudgetProgram { BudgetProgramMain = main, ProgramId = request.ProgramId, ProgramBudget = request.ProgramBudget };
                switch (request.Month)
                {
                    case 1: item.JanuaryCount = request.Count; break;
                    case 2: item.FebruaryCount = request.Count; break;
                    case 3: item.MarchCount = request.Count; break;
                    case 4: item.AprilCount = request.Count; break;
                    case 5: item.MayCount = request.Count; break;
                    case 6: item.JuneCount = request.Count; break;
                    case 7: item.JulyCount = request.Count; break;
                    case 8: item.AugustCount = request.Count; break;
                    case 9: item.SeptemberCount = request.Count; break;
                    case 10: item.OctoberCount = request.Count; break;
                    case 11: item.NovemberCount = request.Count; break;
                    case 12: item.DecemberCount = request.Count; break;
                    default: return BadRequest();
                }
                main.Programs.Add(item);
                _db.Set<BudgetProgramMains>().Add(main);
                await _db.SaveChangesAsync();
                // Audit the emergency allocation without fabricating an approver.
                _db.Set<BudgetProgramHistory>().Add(new BudgetProgramHistory
                {
                    BudgetProgramMainId = main.Id,
                    BudgetProgramId = item.Id,
                    ProgramId = item.ProgramId,
                    ProgramBudget = item.ProgramBudget,
                    AprilCount = item.AprilCount,
                    MayCount = item.MayCount,
                    JuneCount = item.JuneCount,
                    JulyCount = item.JulyCount,
                    AugustCount = item.AugustCount,
                    SeptemberCount = item.SeptemberCount,
                    OctoberCount = item.OctoberCount,
                    NovemberCount = item.NovemberCount,
                    DecemberCount = item.DecemberCount,
                    JanuaryCount = item.JanuaryCount,
                    FebruaryCount = item.FebruaryCount,
                    MarchCount = item.MarchCount,
                    Status = main.Status,
                    ActionBy = CurrentUserId,
                    ActionAt = DateTime.UtcNow
                });
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { id = item.Id, message = "Program saved successfully." });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return Conflict(new { message = "Save could not be confirmed. Reload the budget list before retrying." });
            }
        }

        // New route ONLY. Existing POST api/CSR1 and all edit/approval routes are unchanged.
        [HttpPost("rmdo-submit")]
        public async Task<IActionResult> SubmitCsr1ForRmdoTarget(
            [FromQuery] int? targetHeadquarterId,
            [FromBody] CSR1SaveRequestWithExpenses request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (request == null || request.CSR1 == null)
                return BadRequest(new { message = "Invalid CSR1 data." });
            if (request.CSR1.Id != 0)
                return BadRequest(new { message = "Use the existing edit flow for existing CSR-1 records." });
            var context = await ResolveCsr1RmdoTargetsAsync();
            if (!IsAllowedCsr1RmdoTarget(context, targetHeadquarterId)) return Forbid();
            var model = request.CSR1;
            int target = targetHeadquarterId!.Value;
            int eventHq = model.HeadquarterId.GetValueOrDefault();
            // Office budget target 0 does not mean a physical HQ. Keep the actual
            // event HQ separate so the original approval/sanction code works unchanged.
            if (eventHq <= 0 || !context!.EventHeadquarters.Any(x => x.Id == eventHq) ||
                (target > 0 && eventHq != target) || !(model.BudgetProgramId > 0))
                return BadRequest(new { message = "Select the correct event HQ and budget for your RMDO target." });
            var month = await GetCsr1RmdoTargetMonthAsync();
            if (model.ProgramMonth != month.Month || model.ProgramYear != month.Year)
                return BadRequest(new { message = "CSR-1 target month changed. Reopen the selected program." });
            var fyId = await GetCsr1RmdoFinancialYearAsync(month);
            if (!fyId.HasValue) return BadRequest(new { message = "CSR-1 financial year is missing or ambiguous." });
            var allocation = await Csr1RmdoBudgetParents(context, target, fyId.Value)
                .SelectMany(x => x.Programs)
                .SingleOrDefaultAsync(x => x.Id == model.BudgetProgramId && x.ProgramId == model.ProgramId);
            if (allocation == null) return Forbid();
            decimal count = month.Month switch
            {
                1 => allocation.JanuaryCount,
                2 => allocation.FebruaryCount,
                3 => allocation.MarchCount,
                4 => allocation.AprilCount,
                5 => allocation.MayCount,
                6 => allocation.JuneCount,
                7 => allocation.JulyCount,
                8 => allocation.AugustCount,
                9 => allocation.SeptemberCount,
                10 => allocation.OctoberCount,
                11 => allocation.NovemberCount,
                12 => allocation.DecemberCount,
                _ => 0m
            };
            if (count <= 0 || allocation.ProgramBudget <= 0)
                return BadRequest(new { message = "The selected allocation has no positive budget for the target month." });
            // Reuse the exact existing validations, persistence and status workflow.
            return await SaveCSR1(request);
        }
    }
}
