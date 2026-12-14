using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MimeKit.Cryptography;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using System.Security.Claims;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class BudgetController : ControllerBase
    {
        private readonly IGenericRepository<BudgetProgram> _budgetRepo;
        private readonly IGenericRepository<ProgramMaster> _programRepo;
        private readonly IGenericRepository<Headquarter> _headquarterRepo;
        private readonly IGenericRepository<Zone> _zoneRepo;
        private readonly IGenericRepository<EmployeeInformation> _employeeRepo;
        private readonly IGenericRepository<Crop> _cropRepo;
        private readonly IGenericRepository<Product> _productRepo;
        private readonly IGenericRepository<State> _stateRepo;
        private readonly IGenericRepository<AnnualBudgeting> _annualBudgetingRepo;
        private readonly AppDbContext _db;

        private readonly IGenericRepository<ProgramStateBudget> _programStateBudgetRepo;
        private readonly IGenericRepository<StateBudgetAllocation> _stateBudgetAllocationRepo;
        private string CurrentUserId =>
            User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value
            ?? User.FindFirst("id")?.Value
            ?? User.Identity?.Name
            ?? "System";

        private string CurrentUser => CurrentUserId;

        // Budget allocation APIs continue accepting the existing FY text contract.
        // Internally the summary tables store FinancialYears.Id in their FY column.
        private async Task<int?> ResolveFinancialYearIdAsync(string? fy)
        {
            var value = fy?.Trim();
            if (string.IsNullOrWhiteSpace(value))
                return null;

            if (int.TryParse(value, out var parsedId) && parsedId > 0)
            {
                var exists = await _db.Set<FinancialYear>()
                    .AsNoTracking()
                    .AnyAsync(x => x.Id == parsedId);
                return exists ? parsedId : null;
            }

            return await _db.Set<FinancialYear>()
                .AsNoTracking()
                .Where(x => x.Name != null && x.Name.Trim() == value)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// True for the "Admin" role group used throughout the app (mirrors LoginState.IsAdmin):
        /// Admin/SuperAdmin/CorporateAdmin/Director/AVP. Same role-claim pattern already used by
        /// GetProgramMasterList above. Level 1 (State) budget summary access.
        /// </summary>
        private bool IsAdminUser()
        {
            var roleClaim = User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
            return roleClaim == AppRole.Admin.ToString()
                || roleClaim == AppRole.SuperAdmin.ToString()
                || roleClaim == AppRole.CorporateAdmin.ToString()
                || roleClaim == AppRole.Director.ToString()
                || roleClaim == AppRole.AVP.ToString();
        }

        /// <summary>True for the "SM" role group (mirrors LoginState.IsStateRole: SMD/SMM). Level 2 (Region) budget summary access.</summary>
        private bool IsSmUser()
        {
            var roleClaim = User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
            return roleClaim == AppRole.SMD.ToString() || roleClaim == AppRole.SMM.ToString();
        }

        /// <summary>True for the "RM" role group (mirrors LoginState.IsRegionRole: RM/RMD). Level 3 (Headquarters) budget summary access.</summary>
        private bool IsRmUser()
        {
            var roleClaim = User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
            return roleClaim == AppRole.RM.ToString() || roleClaim == AppRole.RMD.ToString();
        }

        /// <summary>
        /// Single authoritative rule set shared by every level's Save AND Submit endpoint for the
        /// Total Budget / Allocated / Remaining Amount summary - Save and Submit must never apply
        /// different rules, since that mismatch previously let an unreconciled row (e.g. Total=100,
        /// Allocated=20, Remaining=2) get written to the database by Save despite being rejected by
        /// Submit. TotalBudget/AllocatedAmount must be strictly positive, RemainingAmount may be
        /// zero but never negative, and the three must reconcile exactly.
        /// </summary>
        private static bool TryValidateSummaryAmounts(
            decimal totalBudget, decimal allocatedAmount, decimal remainingAmount, out string error)
        {
            if (totalBudget <= 0)
            {
                error = "Total Budget must be greater than 0.";
                return false;
            }

            if (allocatedAmount <= 0)
            {
                error = "Allocated Amount must be greater than 0.";
                return false;
            }

            if (remainingAmount < 0)
            {
                error = "Remaining Amount cannot be negative.";
                return false;
            }

            if (totalBudget != allocatedAmount + remainingAmount)
            {
                var expectedRemaining = totalBudget - allocatedAmount;
                error = expectedRemaining >= 0
                    ? $"Remaining Amount must be ₹{expectedRemaining:N0}. Current entered amount is ₹{remainingAmount:N0}."
                    : $"Allocated Amount (₹{allocatedAmount:N0}) cannot exceed Total Budget (₹{totalBudget:N0}).";
                return false;
            }

            error = "";
            return true;
        }

        /// <summary>
        /// Validation rule for State Budget Summary (Admin-only).
        /// All budget must be allocated to states: RemainingAmount must be 0, and TotalBudget must equal AllocatedAmount.
        /// </summary>
        private static bool TryValidateStateSummaryAmounts(
            decimal totalBudget, decimal allocatedAmount, decimal remainingAmount, out string error)
        {
            if (remainingAmount != 0)
            {
                error = "Remaining Amount is not allowed for state budget allocation. All budget must be allocated to states.";
                return false;
            }

            if (totalBudget <= 0)
            {
                error = "Total Budget must be greater than 0.";
                return false;
            }

            if (allocatedAmount <= 0)
            {
                error = "Allocated Amount must be greater than 0.";
                return false;
            }

            if (totalBudget != allocatedAmount)
            {
                var diff = totalBudget - allocatedAmount;
                error = diff > 0
                    ? $"All budget must be allocated to states. ₹{diff:N0} remaining to be allocated."
                    : $"Allocated Amount (₹{allocatedAmount:N0}) cannot exceed Total Budget (₹{totalBudget:N0}).";
                return false;
            }

            error = "";
            return true;
        }

        public BudgetController(
    IGenericRepository<BudgetProgram> budgetRepo,
    IGenericRepository<ProgramMaster> programRepo,
    IGenericRepository<Headquarter> headquarterRepo,
    IGenericRepository<Zone> zoneRepo,
   IGenericRepository<EmployeeInformation> employeeRepo,
   IGenericRepository<Crop> cropRepo,
   IGenericRepository<Product> productRepo,
   IGenericRepository<ProgramStateBudget> programStateBudgetRepo,
   IGenericRepository<StateBudgetAllocation> stateBudgetAllocationRepo,
   IGenericRepository<State> stateRepo,
   IGenericRepository<AnnualBudgeting> annualBudgetingRepo,
   AppDbContext db)
        {
            _budgetRepo = budgetRepo;
            _programRepo = programRepo;
            _headquarterRepo = headquarterRepo;
            _zoneRepo = zoneRepo;
            _employeeRepo = employeeRepo;
            _cropRepo = cropRepo;
            _productRepo = productRepo;
            _stateRepo = stateRepo;
            _programStateBudgetRepo = programStateBudgetRepo;
            _stateBudgetAllocationRepo = stateBudgetAllocationRepo;
            _annualBudgetingRepo = annualBudgetingRepo;
            _db = db;
        }


        [Authorize]
        [HttpPost]
        public async Task<IActionResult> SaveBudget(
     [FromBody] SaveProgramBudgetRequest request)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (request == null ||
                request.Programs == null ||
                request.Programs.Count == 0)
            {
                return BadRequest(new
                {
                    message = "At least one program is required."
                });
            }

            if (request.FinancialYearId <= 0)
            {
                return BadRequest(new
                {
                    message = "Financial year is required."
                });
            }

            var financialYear = await _db.Set<FinancialYear>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == request.FinancialYearId);

            if (financialYear == null)
            {
                return BadRequest(new
                {
                    message = $"Financial year id '{request.FinancialYearId}' was not found."
                });
            }

            if (request.Programs.Any(x =>
                x == null ||
                x.ProgramId <= 0))
            {
                return BadRequest(new
                {
                    message = "One or more programs are invalid."
                });
            }

            var programIds = request.Programs
                .Select(x => x.ProgramId)
                .ToList();

            if (programIds.Distinct().Count() != programIds.Count)
            {
                return BadRequest(new
                {
                    message = "Duplicate programs are not allowed."
                });
            }

            // =====================================================
            // LOGGED-IN USER LOCATION
            // =====================================================

            var stateClaim =
                User.FindFirst("spic:state_id")?.Value;

            var regionClaim =
                User.FindFirst("spic:region_id")?.Value;

            var headquarterClaim =
               User.FindFirst("spic:hq_id")?.Value;

            if (!int.TryParse(
                    stateClaim,
                    out int stateId)
                ||
                stateId <= 0)
            {
                return Unauthorized(new
                {
                    message = "State not assigned for user."
                });
            }

            int? regionId = null;

            if (int.TryParse(
                    regionClaim,
                    out int parsedRegionId)
                &&
                parsedRegionId > 0)
            {
                regionId = parsedRegionId;
            }

            int? headquartersId = null;

            if (int.TryParse(
                    headquarterClaim,
                    out int parsedheadquartersId)
                &&
                parsedheadquartersId > 0)
            {
                headquartersId = parsedheadquartersId;
            }

            // =====================================================
            // LOGGED-IN USER ROLE
            // =====================================================

            var roleClaim =
                User.FindFirst(ClaimTypes.Role)?.Value;

            if (string.IsNullOrWhiteSpace(roleClaim))
            {
                return Forbid();
            }

            bool isSMMUser =
                roleClaim == AppRole.SMM.ToString();

            bool isSMDUser =
                roleClaim == AppRole.SMD.ToString();

            bool isRMUser =
                roleClaim == AppRole.RM.ToString();

            bool isRMDUser =
                roleClaim == AppRole.RMD.ToString();

            // HQ budget flow: MDO / RMDO create, MO validates, RM approves.
            // MO is the HQ validator and no longer creates a budget plan.
            bool isMOUser =
                roleClaim == AppRole.MDO.ToString() ||
                roleClaim == AppRole.JMDO.ToString();

            bool isStateRole =
                isSMMUser ||
                isSMDUser;

            bool isRegionRole =
                isRMUser ||
                isRMDUser;

            if (!isStateRole &&
                !isRegionRole &&
                !isMOUser)
            {
                return Forbid();
            }

            // Region roles must have RegionId.
            if (isRegionRole &&
                !regionId.HasValue)
            {
                return Unauthorized(new
                {
                    message = "Region not assigned for user."
                });
            }

            if (isMOUser &&
    !headquartersId.HasValue)
            {
                return Unauthorized(new
                {
                    message = "Headquarter not assigned for user."
                });
            }
            if (request.TargetHeadquarterId.HasValue && !isRMDUser)
                return Forbid();

            var selectedRmdoHq = request.TargetHeadquarterId.GetValueOrDefault();
            if (selectedRmdoHq < 0) return BadRequest(new { message = "Invalid budget target." });
            bool planningForHq = isRMDUser && selectedRmdoHq > 0;
            // Own regional plans have no HQ; the primary login HQ is not their funding source.
            if (isRMDUser) headquartersId = planningForHq ? selectedRmdoHq : (int?)null;

            try
            {
                // Both paths that can consume an HQ allocation must serialize the duplicate check.
                await using var transaction = await _db.Database.BeginTransactionAsync(
                    request.FromImport || isRMDUser || isMOUser
                        ? System.Data.IsolationLevel.Serializable : System.Data.IsolationLevel.ReadCommitted);

                if (isRMDUser)
                {
                    var targets = await ResolveRmdoBudgetTargetsAsync(request.FinancialYearId);
                    var target = targets?.SingleOrDefault(x => x.Id == selectedRmdoHq);
                    if (target == null) return Forbid();
                    if (target.BudgetAmount <= 0 || target.BudgetAmount != request.ApprovedAmount)
                        return BadRequest(new { message = "Selected budget changed. Reload before submitting." });
                    if (!planningForHq)
                    {
                        // Legacy RMD own plans may have stored the primary HQ ID. Conservatively
                        // reject a same-ceiling positive legacy candidate rather than spend twice.
                        // Review pre-existing RMD rows before deploying (see README).
                        var ownExists = await _db.Set<BudgetProgramMains>().AsNoTracking().AnyAsync(x =>
                            x.FinancialYearId == request.FinancialYearId && x.StateId == stateId &&
                            x.RegionId == regionId && x.CreatedBy == CurrentUserId && x.ApprovedAmount > 0 &&
                            (!x.HeadQuartersId.HasValue || x.HeadQuartersId <= 0 || x.ApprovedAmount == target.BudgetAmount) &&
                            x.Status != BudgetProgramStatus.Rejected && x.Status != BudgetProgramStatus.Draft);
                        if (ownExists) return Conflict(new { message = "An active RMDO budget (or a possible legacy RMDO plan) already exists for this FY. Check saved budgets." });
                    }
                }

                if ((planningForHq || isMOUser) && headquartersId.HasValue)
                {
                    // One funded HQ plan per FY/location, regardless of which employee prepared it.
                    // Zero-ceiling emergency CSR1 records are not annual plan submissions.
                    var hqExists = await _db.Set<BudgetProgramMains>().AsNoTracking().AnyAsync(x =>
                        x.FinancialYearId == request.FinancialYearId && x.StateId == stateId &&
                        x.HeadQuartersId == headquartersId && x.ApprovedAmount > 0 &&
                        x.Status != BudgetProgramStatus.Rejected && x.Status != BudgetProgramStatus.Draft);
                    if (hqExists) return Conflict(new { message = "An active budget already exists for this HQ and FY. Check saved budgets." });
                }

                if (request.FromImport)
                {
                    // Never trust the available amount posted by the import client.
                    var budgetResult = await GetRoleBudget(request.FinancialYearId.ToString(),
                        isRMDUser ? selectedRmdoHq : (int?)null);
                    if (budgetResult is not OkObjectResult { Value: RoleBudgetDto currentBudget } ||
                        currentBudget.BudgetAmount <= 0 || currentBudget.BudgetAmount != request.ApprovedAmount)
                        return BadRequest(new { message = "Available budget changed. Reload and check import again." });

                    // An imported plan cannot create a second active submission for this user and FY/location.
                    var existingSubmission = await _db.Set<BudgetProgramMains>().AsNoTracking().AnyAsync(x =>
                        x.FinancialYearId == request.FinancialYearId && x.CreatedBy == CurrentUserId &&
                        x.StateId == stateId && x.RegionId == regionId && x.HeadQuartersId == headquartersId &&
                        x.Status != BudgetProgramStatus.Rejected && x.Status != BudgetProgramStatus.Draft);
                    if (existingSubmission)
                        return Conflict(new { message = "An active budget submission already exists for this FY and location." });
                }
                // =================================================
                // VALIDATE PROGRAMS AGAINST STATE + ROLE
                // =================================================

                var stateBudgets =
                    _programStateBudgetRepo.GetAll();

                var allowedProgramCount =
                    await _programRepo
                        .GetAll()

                        .Where(x =>
                            programIds.Contains(x.Id))

                        .Where(x =>
                            stateBudgets.Any(psb =>
                                psb.ProgramId == x.Id &&
                                psb.StateId == stateId &&
                                psb.IsApplicable
                            ))

                        .Where(x =>
                            (
                                (isMOUser || planningForHq) &&
                                x.IsMO == true
                            )
                            ||
                            (
                                isRegionRole && !planningForHq &&
                                x.IsRMDO == true
                            )
                            ||
                            (
                                isStateRole &&
                                x.IsSMDO == true
                            )
                        )

                        .CountAsync();

                if (allowedProgramCount != programIds.Count)
                {
                    return BadRequest(new
                    {
                        message =
                            "One or more programs are invalid or are not " +
                            "allocated to your state and role."
                    });
                }

                // =================================================
                // VALIDATE PROGRAM VALUES
                // =================================================

                foreach (var item in request.Programs)
                {
                    if (item.ProgramBudget < 0)
                    {
                        return BadRequest(new
                        {
                            message =
                                $"Budget amount cannot be negative " +
                                $"for program {item.ProgramId}."
                        });
                    }

                    var monthlyCounts = new[]
                    {
                item.AprilCount,
                item.MayCount,
                item.JuneCount,
                item.JulyCount,
                item.AugustCount,
                item.SeptemberCount,
                item.OctoberCount,
                item.NovemberCount,
                item.DecemberCount,
                item.JanuaryCount,
                item.FebruaryCount,
                item.MarchCount
            };

                    if (monthlyCounts.Any(x => x < 0))
                    {
                        return BadRequest(new
                        {
                            message =
                                $"Monthly counts cannot be negative " +
                                $"for program {item.ProgramId}."
                        });
                    }

                }

                // The new HQ path also validates fixed rates from the state master.
                if (planningForHq)
                {
                    var fixedRates = await _db.Set<ProgramMaster>().AsNoTracking()
                        .Where(p => programIds.Contains(p.Id) && p.ProgramType != null && !p.ProgramType.IsChangeAmount)
                        .Select(p => p.Id).ToListAsync();
                    var rates = await stateBudgets.AsNoTracking()
                        .Where(p => p.StateId == stateId && p.IsApplicable && fixedRates.Contains(p.ProgramId))
                        .Select(p => new { p.ProgramId, p.BudgetAmount }).ToListAsync();
                    foreach (var item in request.Programs.Where(p => fixedRates.Contains(p.ProgramId)))
                    {
                        var matches = rates.Where(p => p.ProgramId == item.ProgramId).ToList();
                        if (matches.Count != 1 || matches[0].BudgetAmount != item.ProgramBudget)
                            return BadRequest(new { message = $"Fixed rate is invalid for program {item.ProgramId}." });
                    }
                    if (request.Programs.Any(p => new[] { p.AprilCount, p.MayCount, p.JuneCount,
                        p.JulyCount, p.AugustCount, p.SeptemberCount, p.OctoberCount, p.NovemberCount,
                        p.DecemberCount, p.JanuaryCount, p.FebruaryCount, p.MarchCount }
                        .Any(c => c != decimal.Truncate(c) || c > int.MaxValue)))
                        return BadRequest(new { message = "Monthly counts must be whole numbers within range." });
                }

                // =================================================
                // BUILD PROGRAM DETAIL RECORDS
                // =================================================

                var programDetails =
                    request.Programs
                        .Select(item =>
                            new BudgetProgram
                            {
                                ProgramId =
                                    item.ProgramId,

                                ProgramBudget =
                                    item.ProgramBudget,

                                AprilCount =
                                    item.AprilCount,

                                MayCount =
                                    item.MayCount,

                                JuneCount =
                                    item.JuneCount,

                                JulyCount =
                                    item.JulyCount,

                                AugustCount =
                                    item.AugustCount,

                                SeptemberCount =
                                    item.SeptemberCount,

                                OctoberCount =
                                    item.OctoberCount,

                                NovemberCount =
                                    item.NovemberCount,

                                DecemberCount =
                                    item.DecemberCount,

                                JanuaryCount =
                                    item.JanuaryCount,

                                FebruaryCount =
                                    item.FebruaryCount,

                                MarchCount =
                                    item.MarchCount
                            })
                        .ToList();

                // =================================================
                // CALCULATE TOTAL PROGRAM ALLOCATION
                // =================================================

                decimal allocatedAmount =
                    programDetails.Sum(x =>
                        x.April +
                        x.May +
                        x.June +
                        x.July +
                        x.August +
                        x.September +
                        x.October +
                        x.November +
                        x.December +
                        x.January +
                        x.February +
                        x.March
                    );

                // =================================================
                // VALIDATE AVAILABLE ROLE BUDGET
                // =================================================

                if (request.ApprovedAmount <= 0)
                {
                    return BadRequest(new
                    {
                        message =
                            "Available budget must be greater than 0."
                    });
                }

                if (allocatedAmount <= 0)
                {
                    return BadRequest(new
                    {
                        message =
                            "Please allocate budget for at least one program."
                    });
                }

                /*
                 * IMPORTANT:
                 *
                 * User does NOT have to consume the full budget.
                 *
                 * Example:
                 * Available = 20L
                 * Allocated = 15L
                 * Remaining = 5L
                 *
                 * This is valid.
                 */
                if (allocatedAmount > request.ApprovedAmount)
                {
                    return BadRequest(new
                    {
                        message =
                            $"Allocated Budget ₹{allocatedAmount:N0} " +
                            $"cannot exceed Available Budget " +
                            $"₹{request.ApprovedAmount:N0}."
                    });
                }

                if ((request.FromImport || planningForHq || (isRMDUser && request.TargetHeadquarterId.HasValue)) &&
                    allocatedAmount != request.ApprovedAmount)
                    return BadRequest(new { message = "Program budget must equal the selected available budget." });

                decimal remainingAmount =
                    request.ApprovedAmount -
                    allocatedAmount;

                // =================================================
                // CREATE PARENT BUDGET RECORD
                // =================================================

                var main =
                    new BudgetProgramMains
                    {
                        Status = BudgetProgramStatus.Submitted,

                        StateId =
                            stateId,

                        /*
                         * RegionId:
                         *
                         * RM / RMD -> actual RegionId
                         * SMM / SMD / MO -> nullable
                         *
                         * If you want MO also tied to Region,
                         * this can simply remain regionId.
                         */
                        RegionId =
                            regionId,
                        HeadQuartersId =
                             headquartersId,

                        FinancialYearId =
                            financialYear.Id,

                        CreatedBy =
                            CurrentUserId,

                        CreatedAt =
                            DateTime.Now,

                        ValidateBy =
                            "",

                        ValidateAt =
                            null,

                        ApprovedBy =
                            "",

                        ApprovedAt =
                            null,

                        // Role's available budget
                        ApprovedAmount =
                            request.ApprovedAmount,

                        // Amount distributed into programs
                        AllocatedAmount =
                            allocatedAmount,

                        // Remaining amount is derived from ApprovedAmount - AllocatedAmount.

                        Programs =
                            programDetails
                    };

                _db.Set<BudgetProgramMains>()
                    .Add(main);

                await _db.SaveChangesAsync();

                await AddBudgetProgramHistoryAsync(
                    main,
                    BudgetProgramStatus.Submitted,
                    CurrentUserId,
                    DateTime.UtcNow);
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                // =================================================
                // RESPONSE
                // =================================================

                return Ok(new
                {
                    message =
                        "Budget created successfully.",

                    data = new
                    {
                        BudgetProgramMainId =
                            main.Id,

                        main.StateId,

                        main.RegionId,
                        main.HeadQuartersId,
                        Role =
                            roleClaim,

                        Status = main.Status.ToString(),

                        main.FinancialYearId,
                        FinancialYear = financialYear.Name,

                        AvailableBudget =
                            main.ApprovedAmount,

                        main.AllocatedAmount,

                        RemainingAmount =
                            main.RemainingAmount,

                        ProgramCount =
                            programDetails.Count
                    }
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                // PostgreSQL serializable conflict; the transaction has been disposed/rolled back.
                for (Exception? cause = ex; cause != null; cause = cause.InnerException)
                    if (cause is Npgsql.PostgresException pg && pg.SqlState == "40001")
                        return Conflict(new { message = "Another budget was submitted concurrently. Reload and check saved budgets." });

                return StatusCode(
                    500,
                    new
                    {
                        message =
                            "Budget save could not be confirmed. " +
                            "Check the saved budget list and " +
                            "server logs before retrying."
                    });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var items = await _budgetRepo
                .GetAll()
                .ToListAsync();

            return Ok(items);
        }


        [HttpGet("all")]
        public async Task<IActionResult> GetAllWithInactive()
        {
            var items = await _budgetRepo
                .GetAllWithInactive()
                .ToListAsync();

            return Ok(items);
        }


        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(int id)
        {
            var item = await _budgetRepo.GetByIdAsync(id);

            if (item == null)
                return NotFound();

            return Ok(item);
        }


        [HttpPut("{id}")]
        public async Task<IActionResult> Update(
            int id,
            [FromBody] BudgetProgram entity)
        {

            //entity.UpdatedBy = CurrentUser;
            //entity.UpdatedAt = DateTime.Now;

            var updated = await _budgetRepo
                .PatchAsync(id, entity);

            if (updated == null)
                return NotFound();

            return Ok(new
            {
                message = "Budget updated successfully",
                data = updated
            });
        }


        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            var deleted = await _budgetRepo
                .DeleteAsync(id);

            if (!deleted)
                return NotFound();

            return Ok(new
            {
                message = "Budget deleted successfully"
            });
        }

        [HttpGet("dashboard")]
        public async Task<IActionResult> GetDashboard()
        {
            var budgets = await _budgetRepo.GetAll().Include(x => x.Program).ToListAsync();

            return Ok(new
            {
                ApprovedBudget = budgets.Sum(x => x.TotalBudget),
                AllocatedBudget = budgets.Sum(x => x.April + x.May + x.June + x.July + x.August + x.September + x.October + x.November + x.December + x.January + x.February + x.March),
                ProgramCount = budgets.Count(),
                ProgramBudgets = budgets
            });
        }


        [HttpGet("programs")]
        public async Task<IActionResult> GetProgramWise()
        {
            var items = await _budgetRepo
                .GetAll()
                .Include(x => x.Program)
                .ThenInclude(x => x.ProgramType)
                .Where(x => x.Program != null)
                .Select(x => new ProgramWiseBudgetDto
                {
                    Id = x.Id,

                    ProgramType = x.Program!.ProgramType != null
                        ? x.Program.ProgramType.Name
                        : "",

                    ProgramName = x.Program.Name,

                    TotalBudget = x.ProgramBudget,

                    AprilBudget = x.ProgramBudget * x.AprilCount,
                    MayBudget = x.ProgramBudget * x.MayCount,
                    JuneBudget = x.ProgramBudget * x.JuneCount,
                    JulyBudget = x.ProgramBudget * x.JulyCount,
                    AugustBudget = x.ProgramBudget * x.AugustCount,
                    SeptemberBudget = x.ProgramBudget * x.SeptemberCount,
                    OctoberBudget = x.ProgramBudget * x.OctoberCount,
                    NovemberBudget = x.ProgramBudget * x.NovemberCount,
                    DecemberBudget = x.ProgramBudget * x.DecemberCount,
                    JanuaryBudget = x.ProgramBudget * x.JanuaryCount,
                    FebruaryBudget = x.ProgramBudget * x.FebruaryCount,
                    MarchBudget = x.ProgramBudget * x.MarchCount

                })
                .ToListAsync();


            return Ok(items);
        }


        [Authorize]
        [HttpGet("program-master-list")]
        public async Task<IActionResult> GetProgramMasterList([FromQuery] int? targetHeadquarterId = null, [FromQuery] string? fy = null)
        {
            // Get the logged-in user's state.
            var stateClaim = User.FindFirst("spic:state_id")?.Value;

            if (!int.TryParse(stateClaim, out int stateId))
            {
                return Unauthorized("State not assigned for user");
            }

            // Get the logged-in user's role name.
            var roleClaim = User.FindFirst(
                System.Security.Claims.ClaimTypes.Role
            )?.Value;

            // Do not allow access when the role is missing.
            if (string.IsNullOrWhiteSpace(roleClaim))
            {
                return Forbid();
            }

            // SMM / SMD users: check ProgramMasters.IsSMDO.
            bool isSMDOUser =
                roleClaim == AppRole.SMM.ToString() ||
                roleClaim == AppRole.SMD.ToString();

            // RM / RMD users: check ProgramMasters.IsRMDO.
            bool isRMDOUser =
                roleClaim == AppRole.RM.ToString() ||
                roleClaim == AppRole.RMD.ToString();

            // MO / MDO / JMDO users: check ProgramMasters.IsMO.
            bool isMOUser =
                roleClaim == AppRole.MO.ToString() ||
                roleClaim == AppRole.MDO.ToString() ||
                roleClaim == AppRole.JMDO.ToString();

            if (targetHeadquarterId.HasValue)
            {
                if (!IsRmdoBudgetUser) return Forbid();
                var fyId = await ResolveFinancialYearIdAsync(fy);
                if (!fyId.HasValue) return BadRequest(new { message = "Invalid financial year." });
                var targets = await ResolveRmdoBudgetTargetsAsync(fyId.Value);
                if (targets == null || !targets.Any(x => x.Id == targetHeadquarterId.Value)) return Forbid();
                if (targetHeadquarterId.Value > 0)
                {
                    isMOUser = true;
                    isRMDOUser = false;
                }
            }

            // No automatic access for other roles.
            if (!isSMDOUser && !isRMDOUser && !isMOUser)
            {
                return Forbid();
            }

            var stateBudgets = _programStateBudgetRepo.GetAll();
            var existingBudgets = _budgetRepo.GetAll();

            var programs = await _programRepo
                .GetAll()
                .Include(x => x.ProgramType)

                // 1. Only programs allocated to the logged-in user's state.
                .Where(x => stateBudgets.Any(psb =>
                    psb.ProgramId == x.Id &&
                    psb.StateId == stateId &&
                    psb.IsApplicable
                ))

                // 2. Only programs enabled for the logged-in user's role.
                .Where(x =>
                    (isMOUser && x.IsMO == true) ||
                    (isRMDOUser && x.IsRMDO == true) ||
                    (isSMDOUser && x.IsSMDO == true)
                )

                .Select(x => new
                {
                    Program = x,

                    // State-wise program budget.
                    StateBudget = stateBudgets
                        .FirstOrDefault(psb =>
                            psb.ProgramId == x.Id &&
                            psb.StateId == stateId &&
                            psb.IsApplicable
                        ),

                    // Existing monthly budget selection: unchanged.
                    Budget = existingBudgets
                        .Where(b => b.ProgramId == x.Id)
                        //.OrderByDescending(b => b.UpdatedAt)
                        .FirstOrDefault()
                })

                .Select(x => new ProgramWiseBudgetDto
                {
                    ProgramId = x.Program.Id,

                    ProgramTypeId = x.Program.ProgramTypeId,

                    ProgramType = x.Program.ProgramType != null
                        ? x.Program.ProgramType.Name
                        : "",

                    ProgramName = x.Program.Name,

                    // State-wise program budget.
                    BudgetAmount = x.StateBudget != null
                        ? x.StateBudget.BudgetAmount
                        : 0,

                    IsChangeAmount = x.Program.ProgramType.IsChangeAmount,

                    // Existing total budget logic.
                    TotalBudget = x.Budget != null
                        ? x.Budget.ProgramBudget
                        : (x.StateBudget != null
                            ? x.StateBudget.BudgetAmount
                            : 0),

                    // Monthly counts.
                    AprilCount = x.Budget != null ? x.Budget.AprilCount : 0,
                    MayCount = x.Budget != null ? x.Budget.MayCount : 0,
                    JuneCount = x.Budget != null ? x.Budget.JuneCount : 0,
                    JulyCount = x.Budget != null ? x.Budget.JulyCount : 0,
                    AugustCount = x.Budget != null ? x.Budget.AugustCount : 0,
                    SeptemberCount = x.Budget != null ? x.Budget.SeptemberCount : 0,
                    OctoberCount = x.Budget != null ? x.Budget.OctoberCount : 0,
                    NovemberCount = x.Budget != null ? x.Budget.NovemberCount : 0,
                    DecemberCount = x.Budget != null ? x.Budget.DecemberCount : 0,
                    JanuaryCount = x.Budget != null ? x.Budget.JanuaryCount : 0,
                    FebruaryCount = x.Budget != null ? x.Budget.FebruaryCount : 0,
                    MarchCount = x.Budget != null ? x.Budget.MarchCount : 0,

                    // Monthly budget amounts.
                    AprilBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.AprilCount : 0,
                    MayBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.MayCount : 0,
                    JuneBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.JuneCount : 0,
                    JulyBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.JulyCount : 0,
                    AugustBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.AugustCount : 0,
                    SeptemberBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.SeptemberCount : 0,
                    OctoberBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.OctoberCount : 0,
                    NovemberBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.NovemberCount : 0,
                    DecemberBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.DecemberCount : 0,
                    JanuaryBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.JanuaryCount : 0,
                    FebruaryBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.FebruaryCount : 0,
                    MarchBudget = x.Budget != null ? x.Budget.ProgramBudget * x.Budget.MarchCount : 0
                })
                .OrderBy(x => x.ProgramType)
                .ToListAsync();

            return Ok(programs);
        }

        [HttpPost("draft")]
        public async Task<IActionResult> SaveDraft(
    [FromBody] BudgetProgram model)
        {


            var existing = await _budgetRepo
                .GetAll()
                .FirstOrDefaultAsync(x =>
                    x.ProgramId == model.ProgramId //&&
                                                   //x.FinancialYear == model.FinancialYear &&
                                                   //x.Status == "Draft"
                );


            if (existing != null)
            {
                existing.ProgramBudget = model.ProgramBudget;

                existing.AprilCount = model.AprilCount;
                existing.MayCount = model.MayCount;
                existing.JuneCount = model.JuneCount;
                existing.JulyCount = model.JulyCount;
                existing.AugustCount = model.AugustCount;
                existing.SeptemberCount = model.SeptemberCount;
                existing.OctoberCount = model.OctoberCount;
                existing.NovemberCount = model.NovemberCount;
                existing.DecemberCount = model.DecemberCount;
                existing.JanuaryCount = model.JanuaryCount;
                existing.FebruaryCount = model.FebruaryCount;
                existing.MarchCount = model.MarchCount;

                //existing.UpdatedBy = CurrentUser;
                // existing.UpdatedAt = DateTime.Now;


                await _budgetRepo.UpdateAsync(existing);
            }
            else
            {
                //model.Status = "Draft";
                //model.CreatedBy = CurrentUser;
                await _budgetRepo.CreateAsync(model);
            }


            return Ok(new
            {
                message = "Budget draft saved successfully"
            });
        }

        [HttpGet("drafts")]
        public async Task<IActionResult> GetDrafts()
        {
            var drafts = await _budgetRepo
                .GetAll()
                .Where(x => x.BudgetProgramMain == null || x.BudgetProgramMain.Status == BudgetProgramStatus.Draft)
                .ToListAsync();

            return Ok(drafts);
        }

        private async Task NormalizeBudgetProgramMainUserIdsAsync()
        {
            try
            {
                var mains = await _db.Set<BudgetProgramMains>()
                    .Where(m => (!string.IsNullOrEmpty(m.CreatedBy) && !m.CreatedBy.Contains("-"))
                             || (!string.IsNullOrEmpty(m.ApprovedBy) && !m.ApprovedBy.Contains("-")))
                    .ToListAsync();

                if (mains.Count > 0)
                {
                    var users = await _db.Users.AsNoTracking().ToListAsync();
                    var changed = false;

                    foreach (var m in mains)
                    {
                        if (!string.IsNullOrEmpty(m.CreatedBy) && !m.CreatedBy.Contains("-"))
                        {
                            var user = users.FirstOrDefault(u =>
                                string.Equals(u.UserName, m.CreatedBy, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(u.Name, m.CreatedBy, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(u.Email, m.CreatedBy, StringComparison.OrdinalIgnoreCase));
                            if (user != null)
                            {
                                m.CreatedBy = user.Id;
                                changed = true;
                            }
                        }

                        if (!string.IsNullOrEmpty(m.ApprovedBy) && !m.ApprovedBy.Contains("-"))
                        {
                            var user = users.FirstOrDefault(u =>
                                string.Equals(u.UserName, m.ApprovedBy, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(u.Name, m.ApprovedBy, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(u.Email, m.ApprovedBy, StringComparison.OrdinalIgnoreCase));
                            if (user != null)
                            {
                                m.ApprovedBy = user.Id;
                                changed = true;
                            }
                        }
                    }

                    if (changed)
                    {
                        await _db.SaveChangesAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Budget] NormalizeBudgetProgramMainUserIds error: {ex.Message}");
            }
        }

        [HttpGet("submissions")]
        public async Task<IActionResult> GetBudgetSubmissions()
        {
            await NormalizeBudgetProgramMainUserIdsAsync();

            var data = await _budgetRepo
                .GetAll()
                .AsNoTracking()
                .Include(x => x.Program)
                    .ThenInclude(x => x.ProgramType)
                .Include(x => x.BudgetProgramMain)
                .Select(x => new
                {
                    x.Id,

                    ProgramType =
                        x.Program != null &&
                        x.Program.ProgramType != null
                            ? x.Program.ProgramType.Name
                            : "",

                    ProgramName =
                        x.Program != null
                            ? x.Program.Name
                            : "",

                    TotalBudget = x.ProgramBudget,

                    SubmittedDate =
                        x.BudgetProgramMain != null
                            ? x.BudgetProgramMain.CreatedAt
                            : DateTime.Now,

                    Status =
                        x.BudgetProgramMain != null
                            ? x.BudgetProgramMain.Status
                            : BudgetProgramStatus.Submitted,

                    ValidationDue =
                        x.BudgetProgramMain != null
                            ? x.BudgetProgramMain.ValidateAt
                            : null
                })
                .ToListAsync();

            var result = data.Select(x => new BudgetSubmissionDto
            {
                Id = x.Id,
                ProgramType = x.ProgramType,
                ProgramName = x.ProgramName,
                TotalBudget = x.TotalBudget,
                SubmittedDate = x.SubmittedDate,

                // Enum -> string for existing UI
                Status = x.Status.ToString(),

                ValidationDue = x.ValidationDue
            })
            .ToList();

            return Ok(result);
        }

        [HttpGet("submission-summary")]
        public async Task<IActionResult> GetSubmissionSummary()
        {
            var result = await _budgetRepo
                .GetAll()
                .AsNoTracking()
                .GroupBy(x => 1)
                .Select(x => new BudgetSubmissionSummaryDto
                {
                    Total = x.Count(),

                    Approved = x.Count(a =>
                        a.BudgetProgramMain != null &&
                        a.BudgetProgramMain.Status == BudgetProgramStatus.Approved),

                    Pending = x.Count(a =>
                        a.BudgetProgramMain != null &&
                        (
                            a.BudgetProgramMain.Status == BudgetProgramStatus.Submitted ||
                            a.BudgetProgramMain.Status == BudgetProgramStatus.Validated
                        )),

                    Rejected = x.Count(a =>
                        a.BudgetProgramMain != null &&
                        a.BudgetProgramMain.Status == BudgetProgramStatus.Rejected),

                    Draft = x.Count(a =>
                        a.BudgetProgramMain == null ||
                        a.BudgetProgramMain.Status == BudgetProgramStatus.Draft)
                })
                .FirstOrDefaultAsync();

            return Ok(result ?? new BudgetSubmissionSummaryDto());
        }

        [HttpGet("headquarters")]
        public async Task<IActionResult> GetHeadquarters()
        {
            var headquarters = await _headquarterRepo
                .GetAll()
                .Where(x => x.IsActive)
                .Select(x => new
                {
                    x.Id,
                    x.HeadquarterName,
                    x.IsActive
                })
                .OrderBy(x => x.HeadquarterName)
                .ToListAsync();


            return Ok(headquarters);
        }

        [HttpGet("zones")]
        public async Task<IActionResult> GetZones()
        {
            var zones = await _zoneRepo
                .GetAll()
                .Where(x => x.IsActive)
                .Select(x => new
                {
                    x.Id,
                    x.ZoneName,
                    x.IsActive
                })
                .OrderBy(x => x.ZoneName)
                .ToListAsync();


            return Ok(zones);
        }

        [HttpGet("employees")]
        public async Task<IActionResult> GetEmployees()
        {
            var allowedRoles = new[]
            {
        AppRole.SMD,
        AppRole.RMD,
        AppRole.MO,
        AppRole.JMDO
    };

            var employees = await _employeeRepo
                .GetAll()
                .AsNoTracking()
                .Select(x => new
                {
                    x.Id,
                    x.Name,

                    Login = _db.Employeelogins
                        .Where(el =>
                            el.EmployeeInformationID == x.Id)
                        .Join(
                            _db.Users,
                            el => el.UserId,
                            u => u.Id,
                            (el, u) => new
                            {
                                el.UserId,     // ADD THIS
                                u.UserName,
                                u.Role
                            }
                        )
                        .FirstOrDefault()
                })
                .Where(x =>
                    x.Login != null &&
                    allowedRoles.Contains(x.Login.Role))
                .Select(x => new
                {
                    // EmployeeInformation.Id
                    x.Id,

                    x.Name,

                    // Employeelogins.UserId
                    UserId = x.Login!.UserId,

                    UserName = x.Login.UserName ?? ""
                })
                .OrderBy(x => x.Name)
                .ToListAsync();

            return Ok(employees);
        }


        [HttpGet("crops")]
        public async Task<IActionResult> GetCrops()
        {
            var crops = await _cropRepo
                .GetAll()
                .Where(x => x.IsActive)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.IsActive
                })
                .OrderBy(x => x.Name)
                .ToListAsync();

            return Ok(crops);
        }

        [HttpGet("products")]
        public async Task<IActionResult> GetProducts()
        {
            var products = await _productRepo
                .GetAll()
                .Where(x => x.IsActive)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.IsActive
                })
                .OrderBy(x => x.Name)
                .ToListAsync();

            return Ok(products);
        }

        /// <summary>
        /// State-wise budget rows for State Budget Management. Amount for each state is its
        /// persisted StateBudgetAllocation for the given FY (0 if none saved yet), so a page
        /// reload always reflects what was actually saved to the database.
        /// </summary>
        [HttpGet("states-budget")]
        public async Task<IActionResult> GetStatesBudget([FromQuery] string? fy)
        {
            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            var allocations = !resolvedFinancialYearId.HasValue
                ? new Dictionary<int, decimal>()
                : await _db.Set<StateBudgetAllocation>()
                    .Where(a => a.StateBudgetSummary != null && a.StateBudgetSummary.FY == resolvedFinancialYearId.Value)
                    .ToDictionaryAsync(a => a.StateId, a => a.Amount);

            var states = await _stateRepo
                .GetAll()
                .Where(x => x.IsActive)
                .OrderBy(x => x.StateName)
                .Select(x => new { x.Id, x.StateName })
                .ToListAsync();

            var result = states.Select(x => new StateBudgetDto
            {
                StateId = x.Id,
                StateName = x.StateName,
                BudgetAmount = allocations.TryGetValue(x.Id, out var amount) ? amount : 0m
            }).ToList();

            return Ok(result);
        }

        /// <summary>
        /// Full replace of every state's allocation for one FY (the client always submits every
        /// state's current amount, not just the changed row, so double-counting an edited row
        /// against its own previous value can't happen). Validated against the AnnualBudgeting
        /// amount for that FY before anything is written; one DB transaction so a State Budget
        /// Management save can never partially apply.
        /// </summary>
        [HttpPut("state-budget")]
        public async Task<IActionResult> SaveStateBudget(
    [FromBody] SaveStateBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();

            if (fy.Length == 0)
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });

            // FY now contains FinancialYears.Id, e.g. "4"
            var resolvedFinancialYearId =
                await ResolveFinancialYearIdAsync(fy);

            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new
                {
                    message = $"Financial Year '{fy}' was not found."
                });

            var fyId = resolvedFinancialYearId.Value;

            var financialYear = await _db.Set<FinancialYear>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == fyId);

            if (financialYear == null)
                return BadRequest(new
                {
                    message = "Financial Year was not found."
                });

            if (request.Allocations == null ||
                request.Allocations.Count == 0)
            {
                return BadRequest(new
                {
                    message = "No state allocations to save."
                });
            }

            if (request.Allocations.Any(a => a.Amount < 0))
            {
                return BadRequest(new
                {
                    message = "Allocation amount cannot be negative."
                });
            }

            if (request.Allocations
                .Select(a => a.StateId)
                .Distinct()
                .Count() != request.Allocations.Count)
            {
                return BadRequest(new
                {
                    message = "Duplicate state entries in the request."
                });
            }

            // AnnualBudgeting already stores FinancialYearId.
            var annualBudget = await _annualBudgetingRepo
                .GetAll()
                .FirstOrDefaultAsync(b =>
                    b.FinancialYearId == fyId);

            if (annualBudget == null)
            {
                return BadRequest(new
                {
                    message =
                        $"No Annual Budget is defined for {financialYear.Name}."
                });
            }

            if (annualBudget.Amount <= 0)
            {
                return BadRequest(new
                {
                    message = "Total Budget must be greater than 0."
                });
            }

            var totalRequested =
                request.Allocations.Sum(a => a.Amount);

            if (totalRequested != annualBudget.Amount)
            {
                var diff =
                    annualBudget.Amount - totalRequested;

                var msg = diff > 0
                    ? $"All budget must be allocated to states. ₹{diff:N0} remaining to be allocated."
                    : $"Allocated Amount (₹{totalRequested:N0}) cannot exceed Total Budget (₹{annualBudget.Amount:N0}).";

                return BadRequest(new
                {
                    message = msg
                });
            }

            var stateIds =
                request.Allocations
                    .Select(a => a.StateId)
                    .ToList();

            var validStateIds = await _stateRepo
                .GetAll()
                .Where(s => stateIds.Contains(s.Id))
                .Select(s => s.Id)
                .ToListAsync();

            if (validStateIds.Count != stateIds.Distinct().Count())
            {
                return BadRequest(new
                {
                    message =
                        "One or more states are invalid or inactive."
                });
            }

            await using var transaction =
                await _db.Database.BeginTransactionAsync();

            // Summary owns the Financial Year.
            var stateSummaryForLink =
                await _db.Set<StateBudgetSummary>()
                    .FirstOrDefaultAsync(s =>
                        s.FY == fyId);

            if (stateSummaryForLink == null)
            {
                stateSummaryForLink =
                    new StateBudgetSummary
                    {
                        FY = fyId,

                        TotalBudget = annualBudget.Amount,

                        AllocatedAmount = totalRequested,

                        RemainingAmount =
                            annualBudget.Amount - totalRequested,

                        Status = "Draft",

                        CreatedBy = CurrentUser,
                        CreatedAt = DateTime.Now,

                        UpdatedBy = CurrentUser,
                        UpdatedAt = DateTime.Now
                    };

                _db.Set<StateBudgetSummary>()
                    .Add(stateSummaryForLink);

                // Need ID before linking details.
                await _db.SaveChangesAsync();
            }
            else
            {
                stateSummaryForLink.TotalBudget =
                    annualBudget.Amount;

                stateSummaryForLink.AllocatedAmount =
                    totalRequested;

                stateSummaryForLink.RemainingAmount =
                    annualBudget.Amount - totalRequested;

                stateSummaryForLink.UpdatedBy =
                    CurrentUser;

                stateSummaryForLink.UpdatedAt =
                    DateTime.Now;
            }

            var existing =
                await _db.Set<StateBudgetAllocation>()
                    .Where(a =>
                        a.StateBudgetSummaryId ==
                            stateSummaryForLink.Id &&
                        stateIds.Contains(a.StateId))
                    .ToListAsync();

            var existingByStateId =
                existing.ToDictionary(a => a.StateId);

            foreach (var alloc in request.Allocations)
            {
                // Do not create allocation records for unallocated states.
                // Existing rows must still be updated to avoid stale positive amounts.
                if (alloc.Amount == 0m && !existingByStateId.ContainsKey(alloc.StateId))
                    continue;

                if (existingByStateId.TryGetValue(
                        alloc.StateId,
                        out var row))
                {
                    row.Amount =
                        alloc.Amount;

                    row.StateBudgetSummaryId =
                        stateSummaryForLink.Id;

                    row.UpdatedBy =
                        CurrentUser;

                    row.UpdatedAt =
                        DateTime.Now;
                }
                else
                {
                    _db.Set<StateBudgetAllocation>()
                        .Add(
                            new StateBudgetAllocation
                            {
                                StateId =
                                    alloc.StateId,

                                Amount =
                                    alloc.Amount,

                                StateBudgetSummaryId =
                                    stateSummaryForLink.Id,

                                Status =
                                    "Draft",

                                CreatedBy =
                                    CurrentUser,

                                CreatedAt =
                                    DateTime.Now,

                                UpdatedBy =
                                    CurrentUser,

                                UpdatedAt =
                                    DateTime.Now
                            });
                }
            }

            await _db.SaveChangesAsync();

            await transaction.CommitAsync();

            return Ok(new
            {
                message =
                    $"State budget allocation for {financialYear.Name} saved successfully.",

                financialYearId = fyId,

                totalAllocated =
                    totalRequested,

                remaining =
                    annualBudget.Amount - totalRequested
            });
        }

        /// <summary>
        /// Current submission status for one FY's state allocations, so the page can disable
        /// Submit For Validation once it has already been submitted (no separate wiring
        /// needed elsewhere - every row for an FY is always kept in sync with the same status).
        /// </summary>
        [HttpGet("state-budget/status")]
        public async Task<IActionResult> GetStateBudgetStatus([FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var status = await _db.Set<StateBudgetAllocation>()
                .Where(a => a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId)
                .Select(a => a.Status)
                .FirstOrDefaultAsync();

            return Ok(new StateBudgetStatusDto { Status = status ?? "Draft" });
        }

        /// <summary>
        /// Submit For Validation: marks every saved state allocation for the FY as "Submitted",
        /// and cascades the same submission to every saved Region and Headquarters allocation
        /// for that FY (the existing lifecycle is reused as-is - there is no separate Region or
        /// Headquarters submission action). Reuses BudgetProgram.Status's existing string-status
        /// convention - no new workflow, no new status values. Re-validates against the
        /// AnnualBudgeting amount independently of Save Draft (defense in depth) and refuses a
        /// second submission for the same FY.
        /// </summary>
        [HttpPut("state-budget/submit")]
        public async Task<IActionResult> SubmitStateBudget(
       [FromBody] SubmitStateBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();

            if (fy.Length == 0)
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            // FY now comes from Razor as FinancialYears.Id, e.g. "4".
            var resolvedFinancialYearId =
                await ResolveFinancialYearIdAsync(fy);

            if (!resolvedFinancialYearId.HasValue)
            {
                return BadRequest(new
                {
                    message = $"Financial Year '{fy}' was not found."
                });
            }

            var fyId = resolvedFinancialYearId.Value;

            var financialYear = await _db.Set<FinancialYear>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == fyId);

            if (financialYear == null)
            {
                return BadRequest(new
                {
                    message = "Financial Year was not found."
                });
            }

            // AnnualBudgeting uses FinancialYearId.
            var annualBudget = await _annualBudgetingRepo
                .GetAll()
                .FirstOrDefaultAsync(x =>
                    x.FinancialYearId == fyId);

            if (annualBudget == null)
            {
                return BadRequest(new
                {
                    message =
                        $"No Annual Budget is defined for {financialYear.Name}."
                });
            }

            // StateBudgetAllocation no longer has FY.
            // The FY belongs to StateBudgetSummary.
            var rows = await _db.Set<StateBudgetAllocation>()
                .Where(x =>
                    x.StateBudgetSummary != null &&
                    x.StateBudgetSummary.FY == fyId)
                .ToListAsync();

            if (rows.Count == 0)
            {
                return BadRequest(new
                {
                    message =
                        "Save the state allocation before submitting for validation."
                });
            }

            if (rows.Any(x => x.Status == "Submitted"))
            {
                return BadRequest(new
                {
                    message =
                        $"The allocation for {financialYear.Name} has already been submitted for validation."
                });
            }

            var total = rows.Sum(x => x.Amount);

            if (total > annualBudget.Amount)
            {
                return BadRequest(new
                {
                    message =
                        $"Allocation amount cannot exceed the annual budget of ₹{annualBudget.Amount:N0}."
                });
            }

            await using var transaction =
                await _db.Database.BeginTransactionAsync();

            foreach (var row in rows)
            {
                row.Status = "Submitted";
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = DateTime.Now;

                _db.Set<StateBudgetAllocationHistory>()
                    .Add(ToStateHistory(row, "Submitted"));
            }

            // Region allocation FY is inherited from RegionBudgetSummary.
            var regionRows = await _db.Set<RegionBudgetAllocation>()
                .Where(x =>
                    x.RegionBudgetSummary != null &&
                    x.RegionBudgetSummary.FY == fyId &&
                    x.Status != "Submitted")
                .ToListAsync();

            foreach (var row in regionRows)
            {
                row.Status = "Submitted";
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = DateTime.Now;

                _db.Set<RegionBudgetAllocationHistory>()
                    .Add(ToRegionHistory(row, "Submitted"));
            }

            // Headquarters allocation FY is inherited from HeadquarterBudgetSummary.
            var hqRows = await _db.Set<HeadquarterBudgetAllocation>()
                .Where(x =>
                    x.HeadquarterBudgetSummary != null &&
                    x.HeadquarterBudgetSummary.FY == fyId &&
                    x.Status != "Submitted")
                .ToListAsync();

            foreach (var row in hqRows)
            {
                row.Status = "Submitted";
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = DateTime.Now;

                _db.Set<HeadquarterBudgetAllocationHistory>()
                    .Add(ToHeadquarterHistory(row, "Submitted"));
            }

            await _db.SaveChangesAsync();

            await transaction.CommitAsync();

            return Ok(new
            {
                message =
                    $"State budget allocation for {financialYear.Name} submitted for validation successfully."
            });
        }

        /// <summary>
        /// Validate: moves every "Submitted" State/Region/Headquarters allocation for the FY to
        /// "Validated" (same State-level cascade convention as Submit For Validation - there is
        /// no separate Region or Headquarters validation action). Writes one history snapshot per
        /// row transitioned, preserving the complete approval trail.
        /// </summary>
        [HttpPut("state-budget/validate")]
        public async Task<IActionResult> ValidateStateBudget([FromBody] ValidateStateBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;
            var fyMasterName = await _db.Set<FinancialYear>()
                .AsNoTracking()
                .Where(x => x.Id == fyId)
                .Select(x => x.Name)
                .FirstAsync();

            var rows = await _db.Set<StateBudgetAllocation>()
                .Where(a => a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId && a.Status == "Submitted")
                .ToListAsync();

            if (rows.Count == 0)
                return BadRequest(new { message = $"No submitted allocation found for FY {fy} to validate." });

            await using var transaction = await _db.Database.BeginTransactionAsync();

            var now = DateTime.Now;

            foreach (var row in rows)
            {
                row.Status = "Validated";
                row.ValidatedBy = CurrentUser;
                row.ValidatedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<StateBudgetAllocationHistory>().Add(ToStateHistory(row, "Validated"));
            }

            var regionRows = await _db.Set<RegionBudgetAllocation>()
                .Where(a => a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId && a.Status == "Submitted")
                .ToListAsync();

            foreach (var row in regionRows)
            {
                row.Status = "Validated";
                row.ValidatedBy = CurrentUser;
                row.ValidatedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<RegionBudgetAllocationHistory>().Add(ToRegionHistory(row, "Validated"));
            }

            var hqRows = await _db.Set<HeadquarterBudgetAllocation>()
                .Where(a => a.HeadquarterBudgetSummary != null && a.HeadquarterBudgetSummary.FY == fyId && a.Status == "Submitted")
                .ToListAsync();

            foreach (var row in hqRows)
            {
                row.Status = "Validated";
                row.ValidatedBy = CurrentUser;
                row.ValidatedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<HeadquarterBudgetAllocationHistory>().Add(ToHeadquarterHistory(row, "Validated"));
            }

            // Same FY-wide cascade, applied to the Total Budget / Allocated / Remaining
            // summary rows alongside the detail allocation rows above - no separate
            // approval workflow, just the existing one reaching the summary records too.
            var stateSummary = await _db.Set<StateBudgetSummary>()
                .FirstOrDefaultAsync(s => s.FY == fyId && s.Status == "Submitted");
            if (stateSummary != null)
            {
                stateSummary.Status = "Validated";
                stateSummary.ValidatedBy = CurrentUser;
                stateSummary.ValidatedDate = now;
                stateSummary.UpdatedBy = CurrentUser;
                stateSummary.UpdatedAt = now;
                _db.Set<StateBudgetSummaryHistory>().Add(ToStateSummaryHistory(stateSummary, "Validated"));
            }

            var regionSummaries = await _db.Set<RegionBudgetSummary>()
                .Where(s => s.FY == fyId && s.Status == "Submitted")
                .ToListAsync();
            foreach (var row in regionSummaries)
            {
                row.Status = "Validated";
                row.ValidatedBy = CurrentUser;
                row.ValidatedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<RegionBudgetSummaryHistory>().Add(ToRegionSummaryHistory(row, "Validated"));
            }

            var hqSummaries = await _db.Set<HeadquarterBudgetSummary>()
                .Where(s => s.FY == fyId && s.Status == "Submitted")
                .ToListAsync();
            foreach (var row in hqSummaries)
            {
                row.Status = "Validated";
                row.ValidatedBy = CurrentUser;
                row.ValidatedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<HeadquarterBudgetSummaryHistory>().Add(ToHeadquarterSummaryHistory(row, "Validated"));
            }

            var programMains = await _db.Set<BudgetProgramMains>()
                .Where(m => m.FinancialYearId == fyId && m.Status == BudgetProgramStatus.Submitted)
                .ToListAsync();
            foreach (var pm in programMains)
            {
                pm.Status = BudgetProgramStatus.Validated;
                pm.ValidateBy = CurrentUserId;
                pm.ValidateAt = now;
                await AddBudgetProgramHistoryAsync(pm, BudgetProgramStatus.Validated, CurrentUserId, now);
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            return Ok(new
            {
                message = $"State budget allocation for FY {fy} validated successfully."
            });
        }

        /// <summary>
        /// Approve: moves every "Validated" State/Region/Headquarters allocation for the FY to
        /// "Approved" (same State-level cascade convention as Submit/Validate). Writes one
        /// history snapshot per row transitioned, preserving the complete approval trail.
        /// </summary>
        [HttpPut("state-budget/approve")]
        public async Task<IActionResult> ApproveStateBudget([FromBody] ApproveStateBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;
            var fyMasterName = await _db.Set<FinancialYear>()
                .AsNoTracking()
                .Where(x => x.Id == fyId)
                .Select(x => x.Name)
                .FirstAsync();

            var rows = await _db.Set<StateBudgetAllocation>()
                .Where(a => a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId && a.Status == "Validated")
                .ToListAsync();

            if (rows.Count == 0)
                return BadRequest(new { message = $"No validated allocation found for FY {fy} to approve." });

            await using var transaction = await _db.Database.BeginTransactionAsync();

            var now = DateTime.Now;

            foreach (var row in rows)
            {
                row.Status = "Approved";
                row.ApprovedBy = CurrentUser;
                row.ApprovedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<StateBudgetAllocationHistory>().Add(ToStateHistory(row, "Approved"));
            }

            var regionRows = await _db.Set<RegionBudgetAllocation>()
                .Where(a => a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId && a.Status == "Validated")
                .ToListAsync();

            foreach (var row in regionRows)
            {
                row.Status = "Approved";
                row.ApprovedBy = CurrentUser;
                row.ApprovedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<RegionBudgetAllocationHistory>().Add(ToRegionHistory(row, "Approved"));
            }

            var hqRows = await _db.Set<HeadquarterBudgetAllocation>()
                .Where(a => a.HeadquarterBudgetSummary != null && a.HeadquarterBudgetSummary.FY == fyId && a.Status == "Validated")
                .ToListAsync();

            foreach (var row in hqRows)
            {
                row.Status = "Approved";
                row.ApprovedBy = CurrentUser;
                row.ApprovedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<HeadquarterBudgetAllocationHistory>().Add(ToHeadquarterHistory(row, "Approved"));
            }

            // Same FY-wide cascade, applied to the Total Budget / Allocated / Remaining
            // summary rows alongside the detail allocation rows above - no separate
            // approval workflow, just the existing one reaching the summary records too.
            var stateSummary = await _db.Set<StateBudgetSummary>()
                .FirstOrDefaultAsync(s => s.FY == fyId && s.Status == "Validated");
            if (stateSummary != null)
            {
                stateSummary.Status = "Approved";
                stateSummary.ApprovedBy = CurrentUser;
                stateSummary.ApprovedDate = now;
                stateSummary.UpdatedBy = CurrentUser;
                stateSummary.UpdatedAt = now;
                _db.Set<StateBudgetSummaryHistory>().Add(ToStateSummaryHistory(stateSummary, "Approved"));
            }

            var regionSummaries = await _db.Set<RegionBudgetSummary>()
                .Where(s => s.FY == fyId && s.Status == "Validated")
                .ToListAsync();
            foreach (var row in regionSummaries)
            {
                row.Status = "Approved";
                row.ApprovedBy = CurrentUser;
                row.ApprovedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<RegionBudgetSummaryHistory>().Add(ToRegionSummaryHistory(row, "Approved"));
            }

            var hqSummaries = await _db.Set<HeadquarterBudgetSummary>()
                .Where(s => s.FY == fyId && s.Status == "Validated")
                .ToListAsync();
            foreach (var row in hqSummaries)
            {
                row.Status = "Approved";
                row.ApprovedBy = CurrentUser;
                row.ApprovedDate = now;
                row.UpdatedBy = CurrentUser;
                row.UpdatedAt = now;
                _db.Set<HeadquarterBudgetSummaryHistory>().Add(ToHeadquarterSummaryHistory(row, "Approved"));
            }

            // Also cascade approval to BudgetProgramMains for this FY
            var programMains = await _db.Set<BudgetProgramMains>()
                .Where(m => m.FinancialYearId == fyId &&
                    (m.Status == BudgetProgramStatus.Validated || m.Status == BudgetProgramStatus.Submitted))
                .ToListAsync();
            foreach (var pm in programMains)
            {
                pm.Status = BudgetProgramStatus.Approved;
                pm.ApprovedBy = CurrentUserId;
                pm.ApprovedAt = now;
                await AddBudgetProgramHistoryAsync(pm, BudgetProgramStatus.Approved, CurrentUserId, now);
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            return Ok(new
            {
                message = $"State budget allocation for FY {fy} approved successfully."
            });
        }

        [HttpPut("main/{id}/approve")]
        public async Task<IActionResult> ApproveBudgetProgramMain(int id)
        {
            var main = await _db.Set<BudgetProgramMains>().FindAsync(id);
            if (main == null)
            {
                return NotFound(new { message = $"Budget submission #{id} not found." });
            }

            var approvedAt = DateTime.UtcNow;
            main.Status = BudgetProgramStatus.Approved;
            main.ApprovedBy = CurrentUserId;
            main.ApprovedAt = approvedAt;
            await AddBudgetProgramHistoryAsync(main, BudgetProgramStatus.Approved, CurrentUserId, approvedAt);
            await _db.SaveChangesAsync();

            return Ok(new
            {
                message = $"Budget #{id} approved successfully.",
                data = main
            });
        }

        [HttpPut("main/{id}/validate")]
        public async Task<IActionResult> ValidateBudgetProgramMain(int id)
        {
            var main = await _db.Set<BudgetProgramMains>().FindAsync(id);
            if (main == null)
            {
                return NotFound(new { message = $"Budget submission #{id} not found." });
            }

            var validatedAt = DateTime.UtcNow;
            main.Status = BudgetProgramStatus.Validated;
            main.ValidateBy = CurrentUserId;
            main.ValidateAt = validatedAt;
            await AddBudgetProgramHistoryAsync(main, BudgetProgramStatus.Validated, CurrentUserId, validatedAt);
            await _db.SaveChangesAsync();

            return Ok(new
            {
                message = $"Budget #{id} validated successfully.",
                data = main
            });
        }

        private static StateBudgetAllocationHistory ToStateHistory(StateBudgetAllocation row, string action) => new()
        {
            StateBudgetAllocationId = row.Id,
            StateId = row.StateId,
            Amount = row.Amount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        private static RegionBudgetAllocationHistory ToRegionHistory(RegionBudgetAllocation row, string action) => new()
        {
            RegionBudgetAllocationId = row.Id,
            StateId = row.StateId,
            RegionId = row.RegionId,
            Amount = row.Amount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        private static HeadquarterBudgetAllocationHistory ToHeadquarterHistory(HeadquarterBudgetAllocation row, string action) => new()
        {
            HeadquarterBudgetAllocationId = row.Id,
            RegionId = row.RegionId,
            HeadquarterId = row.HeadquarterId,
            Amount = row.Amount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        /// <summary>
        /// Region-wise budget rows for the State Budget Management page's Region Allocation
        /// section, scoped to one State + FY. Amount for each region is its persisted
        /// RegionBudgetAllocation for that FY (0 if none saved yet), so a page reload always
        /// reflects what was actually saved to the database.
        /// </summary>
        [HttpGet("regions-budget")]
        public async Task<IActionResult> GetRegionsBudget([FromQuery] int stateId, [FromQuery] string? fy)
        {
            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            var allocations = !resolvedFinancialYearId.HasValue
                ? new Dictionary<int, decimal>()
                : await _db.Set<RegionBudgetAllocation>()
                    .Where(a => a.StateId == stateId && a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == resolvedFinancialYearId.Value)
                    .ToDictionaryAsync(a => a.RegionId, a => a.Amount);

            var regions = await _db.Set<Region>()
                .Where(x => x.StateId == stateId && x.IsActive)
                .OrderBy(x => x.RegionName)
                .Select(x => new { x.Id, x.RegionName })
                .ToListAsync();

            var result = regions.Select(x => new RegionBudgetDto
            {
                RegionId = x.Id,
                RegionName = x.RegionName,
                BudgetAmount = allocations.TryGetValue(x.Id, out var amount) ? amount : 0m
            }).ToList();

            return Ok(result);
        }

        /// <summary>
        /// Full replace of every region's allocation for one State+FY (same full-replace
        /// convention as Save Draft for states, so an edited row's own previous value can
        /// never be double-counted). Independently validates: FY/State exist, every region
        /// is valid and belongs to the given State, no negative amounts, no duplicate region
        /// entries in the request, a State Budget Allocation exists for that FY, and the
        /// total never exceeds that State's allocated amount for the same FY.
        /// </summary>
        [HttpPut("region-budget")]
        public async Task<IActionResult> SaveRegionBudget([FromBody] SaveRegionBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.StateId <= 0)
                return BadRequest(new { message = "A State must be selected." });

            if (request.Allocations == null || request.Allocations.Count == 0)
                return BadRequest(new { message = "No region allocations to save." });

            if (request.Allocations.Any(a => a.Amount < 0))
                return BadRequest(new { message = "Allocation amount cannot be negative." });

            if (request.Allocations.Select(a => a.RegionId).Distinct().Count() != request.Allocations.Count)
                return BadRequest(new { message = "Duplicate region entries in the request." });

            var state = await _stateRepo.GetAll().FirstOrDefaultAsync(s => s.Id == request.StateId);
            if (state == null)
                return BadRequest(new { message = "Selected state is invalid or inactive." });

            var stateAllocation = await _db.Set<StateBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.StateId == request.StateId && a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId);
            if (stateAllocation == null)
                return BadRequest(new { message = $"No State Budget Allocation is saved for {state.StateName} in FY {fy}." });

            if (stateAllocation.Amount <= 0)
                return BadRequest(new { message = "Total Budget must be greater than 0." });

            var regionIds = request.Allocations.Select(a => a.RegionId).ToList();
            var regions = await _db.Set<Region>()
                .Where(r => regionIds.Contains(r.Id))
                .ToListAsync();

            if (regions.Count != regionIds.Distinct().Count())
                return BadRequest(new { message = "One or more regions are invalid." });

            if (regions.Any(r => r.StateId != request.StateId))
                return BadRequest(new { message = "One or more regions do not belong to the selected state." });

            var totalRequested = request.Allocations.Sum(a => a.Amount);
            if (totalRequested > stateAllocation.Amount)
                return BadRequest(new
                {
                    message = $"Region allocation cannot exceed the remaining state budget of ₹{stateAllocation.Amount:N0}."
                });

            await using var transaction = await _db.Database.BeginTransactionAsync();

            // The summary row owns the Financial Year. Detail rows no longer store FY,
            // so ensure the State+FY summary exists before saving Region details.
            var regionSummaryForLink = await _db.Set<RegionBudgetSummary>()
                .FirstOrDefaultAsync(s => s.StateId == request.StateId && s.FY == fyId);

            if (regionSummaryForLink == null)
            {
                regionSummaryForLink = new RegionBudgetSummary
                {
                    StateId = request.StateId,
                    FY = fyId,
                    TotalBudget = stateAllocation.Amount,
                    AllocatedAmount = 0m,
                    RemainingAmount = stateAllocation.Amount,
                    Status = "Draft",
                    CreatedBy = CurrentUser,
                    CreatedAt = DateTime.Now,
                    UpdatedBy = CurrentUser,
                    UpdatedAt = DateTime.Now
                };
                _db.Set<RegionBudgetSummary>().Add(regionSummaryForLink);
                await _db.SaveChangesAsync();
            }

            var existing = await _db.Set<RegionBudgetAllocation>()
                .Where(a => a.RegionBudgetSummaryId == regionSummaryForLink.Id && regionIds.Contains(a.RegionId))
                .ToListAsync();
            var existingByRegionId = existing.ToDictionary(a => a.RegionId);

            foreach (var alloc in request.Allocations)
            {
                // Skip new zero-budget rows; retain existing rows for history.
                // Existing positive allocations changed to zero must still be updated.
                if (alloc.Amount == 0m && !existingByRegionId.ContainsKey(alloc.RegionId))
                    continue;

                if (existingByRegionId.TryGetValue(alloc.RegionId, out var row))
                {
                    row.Amount = alloc.Amount;
                    row.UpdatedBy = CurrentUser;
                    row.UpdatedAt = DateTime.Now;
                    row.RegionBudgetSummary = regionSummaryForLink;
                }
                else
                {
                    _db.Set<RegionBudgetAllocation>().Add(new RegionBudgetAllocation
                    {
                        StateId = request.StateId,
                        RegionId = alloc.RegionId,
                        Amount = alloc.Amount,
                        RegionBudgetSummary = regionSummaryForLink,
                        CreatedBy = CurrentUser,
                        CreatedAt = DateTime.Now,
                        UpdatedBy = CurrentUser,
                        UpdatedAt = DateTime.Now
                    });
                }
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            return Ok(new
            {
                message = "Region budget allocation saved successfully",
                totalAllocated = totalRequested,
                remaining = stateAllocation.Amount - totalRequested
            });
        }

        /// <summary>
        /// Headquarters-wise budget rows for the State Budget Management page's Headquarters
        /// Allocation section, scoped to one Region + FY. Amount for each headquarter is its
        /// persisted HeadquarterBudgetAllocation for that FY (0 if none saved yet), so a page
        /// reload always reflects what was actually saved to the database.
        /// </summary>
        [HttpGet("hq-budget")]
        public async Task<IActionResult> GetHeadquartersBudget([FromQuery] int regionId, [FromQuery] string? fy)
        {
            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            var allocations = !resolvedFinancialYearId.HasValue
                ? new Dictionary<int, decimal>()
                : await _db.Set<HeadquarterBudgetAllocation>()
                    .Where(a => a.RegionId == regionId && a.HeadquarterBudgetSummary != null && a.HeadquarterBudgetSummary.FY == resolvedFinancialYearId.Value)
                    .ToDictionaryAsync(a => a.HeadquarterId, a => a.Amount);

            var headquarters = await _headquarterRepo
                .GetAll()
                .Where(x => x.RegionId == regionId && x.IsActive)
                .OrderBy(x => x.HeadquarterName)
                .Select(x => new { x.Id, x.HeadquarterName })
                .ToListAsync();

            var result = headquarters.Select(x => new HeadquarterBudgetDto
            {
                HeadquarterId = x.Id,
                HeadquarterName = x.HeadquarterName,
                BudgetAmount = allocations.TryGetValue(x.Id, out var amount) ? amount : 0m
            }).ToList();

            return Ok(result);
        }

        /// <summary>
        /// Full replace of every headquarter's allocation for one Region+FY (same full-replace
        /// convention as Save Draft for states/regions, so an edited row's own previous value
        /// can never be double-counted). Independently validates: FY/Region exist, every
        /// headquarter is valid and belongs to the given Region, no negative amounts, no
        /// duplicate headquarter entries in the request, a Region Budget Allocation exists for
        /// that FY, and the total never exceeds that Region's allocated amount for the same FY.
        /// </summary>
        [HttpPut("hq-budget")]
        public async Task<IActionResult> SaveHeadquarterBudget([FromBody] SaveHeadquarterBudgetRequest request)
        {
            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.RegionId <= 0)
                return BadRequest(new { message = "A Region must be selected." });

            if (request.Allocations == null || request.Allocations.Count == 0)
                return BadRequest(new { message = "No headquarters allocations to save." });

            if (request.Allocations.Any(a => a.Amount < 0))
                return BadRequest(new { message = "Allocation amount cannot be negative." });

            if (request.Allocations.Select(a => a.HeadquarterId).Distinct().Count() != request.Allocations.Count)
                return BadRequest(new { message = "Duplicate headquarters entries in the request." });

            var region = await _db.Set<Region>().FirstOrDefaultAsync(r => r.Id == request.RegionId);
            if (region == null)
                return BadRequest(new { message = "Selected region is invalid or inactive." });

            var regionAllocation = await _db.Set<RegionBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.RegionId == request.RegionId && a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId);
            if (regionAllocation == null)
                return BadRequest(new { message = $"No Region Budget Allocation is saved for {region.RegionName} in FY {fy}." });

            if (regionAllocation.Amount <= 0)
                return BadRequest(new { message = "Total Budget must be greater than 0." });

            var hqIds = request.Allocations.Select(a => a.HeadquarterId).ToList();
            var headquarters = await _headquarterRepo.GetAll()
                .Where(h => hqIds.Contains(h.Id))
                .ToListAsync();

            if (headquarters.Count != hqIds.Distinct().Count())
                return BadRequest(new { message = "One or more headquarters are invalid." });

            if (headquarters.Any(h => h.RegionId != request.RegionId))
                return BadRequest(new { message = "One or more headquarters do not belong to the selected region." });

            var totalRequested = request.Allocations.Sum(a => a.Amount);
            if (totalRequested > regionAllocation.Amount)
                return BadRequest(new
                {
                    message = $"Headquarters allocation cannot exceed the remaining region budget of ₹{regionAllocation.Amount:N0}."
                });

            await using var transaction = await _db.Database.BeginTransactionAsync();

            // The summary row owns the Financial Year. Detail rows no longer store FY,
            // so ensure the Region+FY summary exists before saving Headquarters details.
            var hqSummaryForLink = await _db.Set<HeadquarterBudgetSummary>()
                .FirstOrDefaultAsync(s => s.RegionId == request.RegionId && s.FY == fyId);

            if (hqSummaryForLink == null)
            {
                hqSummaryForLink = new HeadquarterBudgetSummary
                {
                    RegionId = request.RegionId,
                    FY = fyId,
                    TotalBudget = regionAllocation.Amount,
                    AllocatedAmount = 0m,
                    RemainingAmount = regionAllocation.Amount,
                    Status = "Draft",
                    CreatedBy = CurrentUser,
                    CreatedAt = DateTime.Now,
                    UpdatedBy = CurrentUser,
                    UpdatedAt = DateTime.Now
                };
                _db.Set<HeadquarterBudgetSummary>().Add(hqSummaryForLink);
                await _db.SaveChangesAsync();
            }

            var existing = await _db.Set<HeadquarterBudgetAllocation>()
                .Where(a => a.HeadquarterBudgetSummaryId == hqSummaryForLink.Id && hqIds.Contains(a.HeadquarterId))
                .ToListAsync();
            var existingByHqId = existing.ToDictionary(a => a.HeadquarterId);

            foreach (var alloc in request.Allocations)
            {
                // Skip new zero-budget HQ rows; keep existing rows synchronized.
                if (alloc.Amount == 0m && !existingByHqId.ContainsKey(alloc.HeadquarterId))
                    continue;

                if (existingByHqId.TryGetValue(alloc.HeadquarterId, out var row))
                {
                    row.Amount = alloc.Amount;
                    row.UpdatedBy = CurrentUser;
                    row.UpdatedAt = DateTime.Now;
                    row.HeadquarterBudgetSummary = hqSummaryForLink;
                }
                else
                {
                    _db.Set<HeadquarterBudgetAllocation>().Add(new HeadquarterBudgetAllocation
                    {
                        RegionId = request.RegionId,
                        HeadquarterId = alloc.HeadquarterId,
                        Amount = alloc.Amount,
                        HeadquarterBudgetSummary = hqSummaryForLink,
                        CreatedBy = CurrentUser,
                        CreatedAt = DateTime.Now,
                        UpdatedBy = CurrentUser,
                        UpdatedAt = DateTime.Now
                    });
                }
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            return Ok(new
            {
                message = "Headquarters budget allocation saved successfully",
                totalAllocated = totalRequested,
                remaining = regionAllocation.Amount - totalRequested
            });
        }

        [HttpGet("state-allocated-budget")]
        public async Task<IActionResult> GetStateAllocatedBudget(int stateId)
        {
            var amount = await _stateBudgetAllocationRepo
                .GetAll()
                .Where(x => x.StateId == stateId)
                .Select(x => x.Amount)
                .FirstOrDefaultAsync();


            return Ok(amount);
        }

        // ================================================================================
        // 3-level budget allocation SUMMARY (Total Budget / Allocated / Remaining Amount).
        // Separate from the *BudgetAllocation detail tables above (state-budget, region-budget,
        // hq-budget), which keep working unchanged for the individual State/Region/HQ rows.
        // All three values here are plain manually-entered fields - Remaining Amount is never
        // recalculated from Total - Allocated, on either the client or the server.
        // ================================================================================

        /// <summary>Level 1 (Admin) summary for one FY. Zero/"Draft" when nothing has been saved yet.</summary>
        [HttpGet("state-budget-summary")]
        public async Task<IActionResult> GetStateBudgetSummary([FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db.Set<StateBudgetSummary>().FirstOrDefaultAsync(s => s.FY == fyId);

            return Ok(new StateBudgetSummaryDto
            {
                FY = fy,
                TotalBudget = summary?.TotalBudget ?? 0m,
                AllocatedAmount = summary?.AllocatedAmount ?? 0m,
                RemainingAmount = summary?.RemainingAmount ?? 0m,
                Status = summary?.Status ?? "Draft"
            });
        }

        /// <summary>
        /// Save (Draft) the Level 1 summary for one FY. Admin-only. All three values are
        /// persisted exactly as submitted.
        /// </summary>
        [HttpPut("state-budget-summary")]
        public async Task<IActionResult> SaveStateBudgetSummary([FromBody] SaveStateBudgetSummaryRequest request)
        {
            if (!IsAdminUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            // Save is just as authoritative as Submit: a row that doesn't reconcile is never
            // written to the database at all, Draft or otherwise. For state allocation, all budget must be allocated to states.
            if (!TryValidateStateSummaryAmounts(request.TotalBudget, request.AllocatedAmount, request.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            var summary = await _db.Set<StateBudgetSummary>().FirstOrDefaultAsync(s => s.FY == fyId);
            if (summary == null)
            {
                summary = new StateBudgetSummary
                {
                    FY = fyId,
                    CreatedBy = CurrentUser,
                    CreatedAt = DateTime.Now
                };
                _db.Set<StateBudgetSummary>().Add(summary);
            }

            summary.TotalBudget = request.TotalBudget;
            summary.AllocatedAmount = request.AllocatedAmount;
            summary.RemainingAmount = request.RemainingAmount;
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;

            // Save flow: link this summary to every existing detail row for the same FY (Summary-to-
            // Detail relationship key - see StateBudgetSummaryId doc comment). Uses the navigation,
            // not summary.Id directly, so EF fixes up the FK even for a brand new summary whose Id
            // isn't assigned until SaveChangesAsync below.
            var stateDetailRows = await _db.Set<StateBudgetAllocation>().Where(a => a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId).ToListAsync();
            foreach (var detailRow in stateDetailRows)
            {
                detailRow.StateBudgetSummary = summary;
            }

            await _db.SaveChangesAsync();

            return Ok(new { message = "State budget summary saved successfully." });
        }

        /// <summary>
        /// Submit the Level 1 summary for one FY. Admin-only. Re-validates TotalBudget =
        /// AllocatedAmount + RemainingAmount server-side (mandatory - the frontend check is UX
        /// only) before marking it "Submitted" and writing a history snapshot.
        /// </summary>
        [HttpPut("state-budget-summary/submit")]
        public async Task<IActionResult> SubmitStateBudgetSummary([FromBody] SubmitStateBudgetSummaryRequest request)
        {
            if (!IsAdminUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db.Set<StateBudgetSummary>().FirstOrDefaultAsync(s => s.FY == fyId);
            if (summary == null)
                return BadRequest(new { message = $"Save the state budget summary for FY {fy} before submitting." });

            // Same rule set as Save - re-validated independently here since Submit is the
            // authoritative gate for progressing Status, regardless of what Save already enforced.
            if (!TryValidateStateSummaryAmounts(summary.TotalBudget, summary.AllocatedAmount, summary.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            summary.Status = "Submitted";
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;
            _db.Set<StateBudgetSummaryHistory>().Add(ToStateSummaryHistory(summary, "Submitted"));

            await _db.SaveChangesAsync();

            return Ok(new { message = $"State budget summary for FY {fy} submitted successfully." });
        }

        /// <summary>Level 2 (SM) summary for one State+FY. Zero/"Draft" when nothing has been saved yet.</summary>
        [HttpGet("region-budget-summary")]
        public async Task<IActionResult> GetRegionBudgetSummary([FromQuery] int stateId, [FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db.Set<RegionBudgetSummary>()
                .FirstOrDefaultAsync(s => s.StateId == stateId && s.FY == fyId);

            return Ok(new RegionBudgetSummaryDto
            {
                StateId = stateId,
                FY = fy,
                TotalBudget = summary?.TotalBudget ?? 0m,
                AllocatedAmount = summary?.AllocatedAmount ?? 0m,
                RemainingAmount = summary?.RemainingAmount ?? 0m,
                Status = summary?.Status ?? "Draft"
            });
        }

        /// <summary>
        /// Save (Draft) the Level 2 summary for one State+FY. Admin or SM. All three values are
        /// persisted exactly as submitted.
        /// </summary>
        [HttpPut("region-budget-summary")]
        public async Task<IActionResult> SaveRegionBudgetSummary([FromBody] SaveRegionBudgetSummaryRequest request)
        {
            if (!IsAdminUser() && !IsSmUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.StateId <= 0)
                return BadRequest(new { message = "A State must be selected." });

            // Save is just as authoritative as Submit: a row that doesn't reconcile is never
            // written to the database at all, Draft or otherwise.
            if (!TryValidateSummaryAmounts(request.TotalBudget, request.AllocatedAmount, request.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            var state = await _stateRepo.GetAll().FirstOrDefaultAsync(s => s.Id == request.StateId);
            if (state == null)
                return BadRequest(new { message = "Selected state is invalid or inactive." });

            var stateAllocationForSave = await _db.Set<StateBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.StateId == request.StateId && a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId);
            if (stateAllocationForSave != null && request.TotalBudget > stateAllocationForSave.Amount)
                return BadRequest(new
                {
                    message = $"Total Budget cannot exceed the applicable State budget of ₹{stateAllocationForSave.Amount:N0}."
                });

            var summary = await _db.Set<RegionBudgetSummary>()
                .FirstOrDefaultAsync(s => s.StateId == request.StateId && s.FY == fyId);
            if (summary == null)
            {
                summary = new RegionBudgetSummary
                {
                    StateId = request.StateId,
                    FY = fyId,
                    CreatedBy = CurrentUser,
                    CreatedAt = DateTime.Now
                };
                _db.Set<RegionBudgetSummary>().Add(summary);
            }

            summary.TotalBudget = request.TotalBudget;
            summary.AllocatedAmount = request.AllocatedAmount;
            summary.RemainingAmount = request.RemainingAmount;
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;

            // Save flow: link this summary to every existing detail row for the same State+FY
            // (Summary-to-Detail relationship key - see RegionBudgetSummaryId doc comment). Uses the
            // navigation, not summary.Id directly, so EF fixes up the FK even for a brand new summary
            // whose Id isn't assigned until SaveChangesAsync below.
            var regionDetailRows = await _db.Set<RegionBudgetAllocation>()
                .Where(a => a.StateId == request.StateId && a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId)
                .ToListAsync();
            foreach (var detailRow in regionDetailRows)
            {
                detailRow.RegionBudgetSummary = summary;
            }

            await _db.SaveChangesAsync();

            return Ok(new { message = "Region budget summary saved successfully." });
        }

        /// <summary>
        /// Submit the Level 2 summary for one State+FY. Admin or SM. Re-validates TotalBudget =
        /// AllocatedAmount + RemainingAmount, and that TotalBudget does not exceed the
        /// applicable State's own allocated amount (StateBudgetAllocation.Amount), before
        /// marking it "Submitted" and writing a history snapshot.
        /// </summary>
        [HttpPut("region-budget-summary/submit")]
        public async Task<IActionResult> SubmitRegionBudgetSummary([FromBody] SubmitRegionBudgetSummaryRequest request)
        {
            if (!IsAdminUser() && !IsSmUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.StateId <= 0)
                return BadRequest(new { message = "A State must be selected." });

            var summary = await _db.Set<RegionBudgetSummary>()
                .FirstOrDefaultAsync(s => s.StateId == request.StateId && s.FY == fyId);
            if (summary == null)
                return BadRequest(new { message = $"Save the region budget summary for FY {fy} before submitting." });

            // Same rule set as Save - re-validated independently here since Submit is the
            // authoritative gate for progressing Status, regardless of what Save already enforced.
            if (!TryValidateSummaryAmounts(summary.TotalBudget, summary.AllocatedAmount, summary.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            var stateAllocation = await _db.Set<StateBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.StateId == request.StateId && a.StateBudgetSummary != null && a.StateBudgetSummary.FY == fyId);
            if (stateAllocation != null && summary.TotalBudget > stateAllocation.Amount)
                return BadRequest(new
                {
                    message = $"Total Budget cannot exceed the applicable State budget of ₹{stateAllocation.Amount:N0}."
                });

            summary.Status = "Submitted";
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;
            _db.Set<RegionBudgetSummaryHistory>().Add(ToRegionSummaryHistory(summary, "Submitted"));

            await _db.SaveChangesAsync();

            return Ok(new { message = $"Region budget summary for FY {fy} submitted successfully." });
        }

        /// <summary>Level 3 (RM) summary for one Region+FY. Zero/"Draft" when nothing has been saved yet.</summary>
        [HttpGet("hq-budget-summary")]
        public async Task<IActionResult> GetHeadquarterBudgetSummary([FromQuery] int regionId, [FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db.Set<HeadquarterBudgetSummary>()
                .FirstOrDefaultAsync(s => s.RegionId == regionId && s.FY == fyId);

            return Ok(new HeadquarterBudgetSummaryDto
            {
                RegionId = regionId,
                FY = fy,
                TotalBudget = summary?.TotalBudget ?? 0m,
                AllocatedAmount = summary?.AllocatedAmount ?? 0m,
                RemainingAmount = summary?.RemainingAmount ?? 0m,
                Status = summary?.Status ?? "Draft"
            });
        }

        /// <summary>
        /// Save (Draft) the Level 3 summary for one Region+FY. Admin or RM. All three values
        /// are persisted exactly as submitted.
        /// </summary>
        [HttpPut("hq-budget-summary")]
        public async Task<IActionResult> SaveHeadquarterBudgetSummary([FromBody] SaveHeadquarterBudgetSummaryRequest request)
        {
            if (!IsAdminUser() && !IsRmUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.RegionId <= 0)
                return BadRequest(new { message = "A Region must be selected." });

            // Save is just as authoritative as Submit: a row that doesn't reconcile is never
            // written to the database at all, Draft or otherwise.
            if (!TryValidateSummaryAmounts(request.TotalBudget, request.AllocatedAmount, request.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            var region = await _db.Set<Region>().FirstOrDefaultAsync(r => r.Id == request.RegionId);
            if (region == null)
                return BadRequest(new { message = "Selected region is invalid or inactive." });

            var regionAllocationForSave = await _db.Set<RegionBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.RegionId == request.RegionId && a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId);
            if (regionAllocationForSave != null && request.TotalBudget > regionAllocationForSave.Amount)
                return BadRequest(new
                {
                    message = $"Total Budget cannot exceed the applicable Region budget of ₹{regionAllocationForSave.Amount:N0}."
                });

            var summary = await _db.Set<HeadquarterBudgetSummary>()
                .FirstOrDefaultAsync(s => s.RegionId == request.RegionId && s.FY == fyId);
            if (summary == null)
            {
                summary = new HeadquarterBudgetSummary
                {
                    RegionId = request.RegionId,
                    FY = fyId,
                    CreatedBy = CurrentUser,
                    CreatedAt = DateTime.Now
                };
                _db.Set<HeadquarterBudgetSummary>().Add(summary);
            }

            summary.TotalBudget = request.TotalBudget;
            summary.AllocatedAmount = request.AllocatedAmount;
            summary.RemainingAmount = request.RemainingAmount;
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;

            // Save flow: link this summary to every existing detail row for the same Region+FY
            // (Summary-to-Detail relationship key - see HeadquarterBudgetSummaryId doc comment). Uses
            // the navigation, not summary.Id directly, so EF fixes up the FK even for a brand new
            // summary whose Id isn't assigned until SaveChangesAsync below.
            var hqDetailRows = await _db.Set<HeadquarterBudgetAllocation>()
                .Where(a => a.RegionId == request.RegionId && a.HeadquarterBudgetSummary != null && a.HeadquarterBudgetSummary.FY == fyId)
                .ToListAsync();
            foreach (var detailRow in hqDetailRows)
            {
                detailRow.HeadquarterBudgetSummary = summary;
            }

            await _db.SaveChangesAsync();

            return Ok(new { message = "Headquarters budget summary saved successfully." });
        }

        /// <summary>
        /// Submit the Level 3 summary for one Region+FY. Admin or RM. Re-validates TotalBudget =
        /// AllocatedAmount + RemainingAmount, and that TotalBudget does not exceed the
        /// applicable Region's own allocated amount (RegionBudgetAllocation.Amount), before
        /// marking it "Submitted" and writing a history snapshot.
        /// </summary>
        [HttpPut("hq-budget-summary/submit")]
        public async Task<IActionResult> SubmitHeadquarterBudgetSummary([FromBody] SubmitHeadquarterBudgetSummaryRequest request)
        {
            if (!IsAdminUser() && !IsRmUser())
                return Forbid();

            var fy = (request.FY ?? string.Empty).Trim();
            if (fy.Length == 0)
                return BadRequest(new { message = "Financial Year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (request.RegionId <= 0)
                return BadRequest(new { message = "A Region must be selected." });

            var summary = await _db.Set<HeadquarterBudgetSummary>()
                .FirstOrDefaultAsync(s => s.RegionId == request.RegionId && s.FY == fyId);
            if (summary == null)
                return BadRequest(new { message = $"Save the headquarters budget summary for FY {fy} before submitting." });

            // Same rule set as Save - re-validated independently here since Submit is the
            // authoritative gate for progressing Status, regardless of what Save already enforced.
            if (!TryValidateSummaryAmounts(summary.TotalBudget, summary.AllocatedAmount, summary.RemainingAmount, out var validationError))
                return BadRequest(new { message = validationError });

            var regionAllocation = await _db.Set<RegionBudgetAllocation>()
                .FirstOrDefaultAsync(a => a.RegionId == request.RegionId && a.RegionBudgetSummary != null && a.RegionBudgetSummary.FY == fyId);
            if (regionAllocation != null && summary.TotalBudget > regionAllocation.Amount)
                return BadRequest(new
                {
                    message = $"Total Budget cannot exceed the applicable Region budget of ₹{regionAllocation.Amount:N0}."
                });

            summary.Status = "Submitted";
            summary.UpdatedBy = CurrentUser;
            summary.UpdatedAt = DateTime.Now;
            _db.Set<HeadquarterBudgetSummaryHistory>().Add(ToHeadquarterSummaryHistory(summary, "Submitted"));

            await _db.SaveChangesAsync();

            return Ok(new { message = $"Headquarters budget summary for FY {fy} submitted successfully." });
        }

        private static StateBudgetSummaryHistory ToStateSummaryHistory(StateBudgetSummary row, string action) => new()
        {
            StateBudgetSummaryId = row.Id,
            TotalBudget = row.TotalBudget,
            AllocatedAmount = row.AllocatedAmount,
            RemainingAmount = row.RemainingAmount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        private static RegionBudgetSummaryHistory ToRegionSummaryHistory(RegionBudgetSummary row, string action) => new()
        {
            RegionBudgetSummaryId = row.Id,
            StateId = row.StateId,
            TotalBudget = row.TotalBudget,
            AllocatedAmount = row.AllocatedAmount,
            RemainingAmount = row.RemainingAmount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        private static HeadquarterBudgetSummaryHistory ToHeadquarterSummaryHistory(HeadquarterBudgetSummary row, string action) => new()
        {
            HeadquarterBudgetSummaryId = row.Id,
            RegionId = row.RegionId,
            TotalBudget = row.TotalBudget,
            AllocatedAmount = row.AllocatedAmount,
            RemainingAmount = row.RemainingAmount,
            Status = row.Status,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ValidatedBy = row.ValidatedBy,
            ValidatedDate = row.ValidatedDate,
            ApprovedBy = row.ApprovedBy,
            ApprovedDate = row.ApprovedDate,
            Action = action,
            ActionDate = DateTime.Now
        };

        /// <summary>
        /// Read-only diagnostic for data that may already have been written while
        /// Save didn't yet enforce the full TotalBudget/AllocatedAmount/RemainingAmount rule (fixed
        /// in this change - see TryValidateSummaryAmounts). Lists every existing summary row at all
        /// three levels that fails the rule today, so it can be reviewed and corrected manually;
        /// this endpoint never modifies or deletes anything itself.
        /// </summary>
        [HttpGet("budget-summary-audit")]
        public async Task<IActionResult> GetBudgetSummaryAudit()
        {
            var badState = await _db.Set<StateBudgetSummary>()
                .Where(s => s.TotalBudget <= 0 || s.AllocatedAmount <= 0 || s.RemainingAmount != 0
                    || s.TotalBudget != s.AllocatedAmount)
                .Select(s => new { Level = "State", s.Id, s.FY, s.TotalBudget, s.AllocatedAmount, s.RemainingAmount, s.Status })
                .ToListAsync();

            var badRegion = await _db.Set<RegionBudgetSummary>()
                .Where(s => s.TotalBudget <= 0 || s.AllocatedAmount <= 0 || s.RemainingAmount < 0
                    || s.TotalBudget != s.AllocatedAmount + s.RemainingAmount)
                .Select(s => new { Level = "Region", s.Id, s.StateId, s.FY, s.TotalBudget, s.AllocatedAmount, s.RemainingAmount, s.Status })
                .ToListAsync();

            var badHq = await _db.Set<HeadquarterBudgetSummary>()
                .Where(s => s.TotalBudget <= 0 || s.AllocatedAmount <= 0 || s.RemainingAmount < 0
                    || s.TotalBudget != s.AllocatedAmount + s.RemainingAmount)
                .Select(s => new { Level = "Headquarters", s.Id, s.RegionId, s.FY, s.TotalBudget, s.AllocatedAmount, s.RemainingAmount, s.Status })
                .ToListAsync();

            return Ok(new
            {
                totalInvalidRecords = badState.Count + badRegion.Count + badHq.Count,
                state = badState,
                region = badRegion,
                headquarters = badHq
            });
        }



        [HttpGet("role-budget/state")]
        public async Task<IActionResult> GetStateRoleBudget(
    [FromQuery] int stateId,
    [FromQuery] string fy)
        {
            if (stateId <= 0)
            {
                return BadRequest(new
                {
                    message = "State is required."
                });
            }

            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var stateAllocation = await _db
                .Set<StateBudgetAllocation>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.StateId == stateId &&
                    x.StateBudgetSummary != null && x.StateBudgetSummary.FY == fyId);

            if (stateAllocation == null)
            {
                return Ok(new RoleBudgetDto
                {
                    BudgetAmount = 0,
                    Source = "StateBudgetAllocation"
                });
            }

            return Ok(new RoleBudgetDto
            {
                BudgetAmount = stateAllocation.Amount,
                Source = "StateBudgetAllocation"
            });
        }

        [HttpGet("role-budget/state-remaining")]
        public async Task<IActionResult> GetStateRemainingBudget(
    [FromQuery] int stateId,
    [FromQuery] string fy)
        {
            if (stateId <= 0)
            {
                return BadRequest(new
                {
                    message = "State is required."
                });
            }

            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db
                .Set<RegionBudgetSummary>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.StateId == stateId &&
                    x.FY == fyId);

            return Ok(new RoleBudgetDto
            {
                BudgetAmount =
                    summary?.RemainingAmount ?? 0,

                Source =
                    "RegionBudgetSummary.RemainingAmount"
            });
        }

        [HttpGet("role-budget/region")]
        public async Task<IActionResult> GetRegionRoleBudget(
    [FromQuery] int regionId,
    [FromQuery] string fy)
        {
            if (regionId <= 0)
            {
                return BadRequest(new
                {
                    message = "Region is required."
                });
            }

            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var regionAllocation = await _db
                .Set<RegionBudgetAllocation>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.RegionId == regionId &&
                    x.RegionBudgetSummary != null && x.RegionBudgetSummary.FY == fyId);

            return Ok(new RoleBudgetDto
            {
                BudgetAmount =
                    regionAllocation?.Amount ?? 0,

                Source =
                    "RegionBudgetAllocation"
            });
        }

        [HttpGet("role-budget/region-remaining")]
        public async Task<IActionResult> GetRegionRemainingBudget(
    [FromQuery] int regionId,
    [FromQuery] string fy)
        {
            if (regionId <= 0)
            {
                return BadRequest(new
                {
                    message = "Region is required."
                });
            }

            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var summary = await _db
                .Set<HeadquarterBudgetSummary>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.RegionId == regionId &&
                    x.FY == fyId);

            return Ok(new RoleBudgetDto
            {
                BudgetAmount =
                    summary?.RemainingAmount ?? 0,

                Source =
                    "HeadquarterBudgetSummary.RemainingAmount"
            });
        }

        [Authorize]
        [HttpGet("role-budgetOLD")]
        public async Task<IActionResult> GetRoleBudgetOLD(
    [FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            var role =
                User.FindFirst(ClaimTypes.Role)?.Value;

            var stateClaim =
                User.FindFirst("spic:state_id")?.Value;

            var regionClaim =
                User.FindFirst("spic:region_id")?.Value;

            if (string.IsNullOrWhiteSpace(role))
            {
                return Forbid();
            }

            if (!int.TryParse(
                    stateClaim,
                    out int stateId))
            {
                stateId = 0;
            }

            if (!int.TryParse(
                    regionClaim,
                    out int regionId))
            {
                regionId = 0;
            }

            Console.WriteLine(
                $"ROLE BUDGET API => " +
                $"Role={role}, " +
                $"StateId={stateId}, " +
                $"RegionId={regionId}, " +
                $"FY={fy}"
            );

            // ===========================================
            // SMM
            // State allocation given by Admin
            // ===========================================
            if (role == AppRole.SMM.ToString())
            {
                if (stateId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "State is not assigned."
                    });
                }

                var allocation =
                    await _db
                        .Set<StateBudgetAllocation>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.StateId == stateId &&
                            x.StateBudgetSummary != null && x.StateBudgetSummary.FY == fyId
                        );

                Console.WriteLine(
                    allocation == null
                        ? $"No StateBudgetAllocation found. StateId={stateId}, FY={fy}"
                        : $"StateBudgetAllocation found. Amount={allocation.Amount}"
                );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        allocation?.Amount ?? 0,

                    BudgetLabel =
                        "SMM Allotted Budget",

                    Source =
                        "StateBudgetAllocation.Amount"
                });
            }

            // ===========================================
            // SMD
            // State remaining amount
            // ===========================================
            if (role == AppRole.SMD.ToString())
            {
                var summary =
                    await _db
                        .Set<RegionBudgetSummary>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.StateId == stateId &&
                            x.FY == fyId
                        );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        summary?.RemainingAmount ?? 0,

                    BudgetLabel =
                        "SMDO Budget",

                    Source =
                        "RegionBudgetSummary.RemainingAmount"
                });
            }

            // ===========================================
            // RM
            // Region allocation
            // ===========================================
            if (role == AppRole.RM.ToString())
            {
                var allocation =
                    await _db
                        .Set<RegionBudgetAllocation>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.RegionId == regionId &&
                            x.RegionBudgetSummary != null && x.RegionBudgetSummary.FY == fyId
                        );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        allocation?.Amount ?? 0,

                    BudgetLabel =
                        "RM Allotted Budget",

                    Source =
                        "RegionBudgetAllocation.Amount"
                });
            }

            // ===========================================
            // RMD
            // Region remaining amount
            // ===========================================
            if (role == AppRole.RMD.ToString())
            {
                var summary =
                    await _db
                        .Set<HeadquarterBudgetSummary>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.RegionId == regionId &&
                            x.FY == fyId
                        );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        summary?.RemainingAmount ?? 0,

                    BudgetLabel =
                        "RMDO Budget",

                    Source =
                        "HeadquarterBudgetSummary.RemainingAmount"
                });
            }

            return Ok(new RoleBudgetDto
            {
                BudgetAmount = 0,
                BudgetLabel = "Available Budget",
                Source = string.Empty
            });
        }


        // RMDO budget targets are resolved from the current database login, not the
        // client-supplied list or the primary HQ claim. A null array alone permits
        // the legacy scalar fallback; an explicitly empty array grants no HQ access.
        public sealed class RmdoBudgetTarget
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public decimal BudgetAmount { get; set; }
            public string Source { get; set; } = "";
        }

        // HQ budget flow creators: MDO / RMDO. MO is kept only so plans it created
        // before the flow change can still be validated and approved.
        private static bool IsHqBudgetCreatorRole(AppRole? role) =>
            role == AppRole.MDO || role == AppRole.JMDO || role == AppRole.RMD || role == AppRole.MO;

        private bool IsRmdoBudgetUser =>
            string.Equals(User.FindFirst(ClaimTypes.Role)?.Value, AppRole.RMD.ToString(),
                StringComparison.OrdinalIgnoreCase);

        private async Task<List<RmdoBudgetTarget>?> ResolveRmdoBudgetTargetsAsync(int fyId)
        {
            if (!IsRmdoBudgetUser || !Guid.TryParse(CurrentUserId, out _) ||
                !int.TryParse(User.FindFirst("spic:state_id")?.Value, out var stateId) || stateId <= 0 ||
                !int.TryParse(User.FindFirst("spic:region_id")?.Value, out var regionId) || regionId <= 0)
                return null;

            var logins = await _db.Set<Employeelogin>().AsNoTracking()
                .Where(x => x.UserId == CurrentUserId && x.IsActive && x.Role == AppRole.RMD &&
                            x.StateId == stateId && x.RegionId == regionId)
                .Select(x => new { x.HeadquartersIds, x.HeadquartersId, x.RegionIds })
                .Take(2).ToListAsync();
            if (logins.Count != 1 || (logins[0].RegionIds != null &&
                (logins[0].RegionIds.Length != 1 || logins[0].RegionIds[0] != regionId)))
                return null;
            if (!await _db.Set<Region>().AsNoTracking().AnyAsync(x =>
                    x.Id == regionId && x.StateId == stateId && x.IsActive))
                return null;

            var login = logins[0];
            var assignedIds = (login.HeadquartersIds ?? new[] { login.HeadquartersId })
                .Where(x => x > 0).Distinct().ToArray();
            var ownAmount = await _db.Set<HeadquarterBudgetSummary>().AsNoTracking()
                .Where(x => x.RegionId == regionId && x.FY == fyId)
                .SumAsync(x => (decimal?)x.RemainingAmount) ?? 0m;
            var targets = new List<RmdoBudgetTarget>
            {
                new RmdoBudgetTarget { Id = 0, Name = "RMDO - Own Budget", BudgetAmount = ownAmount,
                    Source = "HeadquarterBudgetSummaries.RemainingAmount" }
            };
            var headquarters = await _headquarterRepo.GetAll().AsNoTracking()
                .Where(x => x.IsActive && x.RegionId == regionId && assignedIds.Contains(x.Id))
                .Select(x => new { x.Id, x.HeadquarterName }).ToListAsync();
            var allocations = await _db.Set<HeadquarterBudgetAllocation>().AsNoTracking()
                .Where(x => x.RegionId == regionId && assignedIds.Contains(x.HeadquarterId) &&
                    x.HeadquarterBudgetSummary != null && x.HeadquarterBudgetSummary.FY == fyId)
                .Select(x => new { x.HeadquarterId, x.Amount }).ToListAsync();
            // Do not guess an amount when multiple allocation records exist.
            var unique = allocations.GroupBy(x => x.HeadquarterId)
                .Where(g => g.Count() == 1 && g.First().Amount > 0)
                .ToDictionary(g => g.Key, g => g.First().Amount);
            foreach (var hq in headquarters.OrderBy(x => x.HeadquarterName))
                if (unique.TryGetValue(hq.Id, out var amount))
                    targets.Add(new RmdoBudgetTarget
                    {
                        Id = hq.Id,
                        Name = hq.HeadquarterName,
                        BudgetAmount = amount,
                        Source = "HeadquarterBudgetAllocation.Amount"
                    });
            return targets;
        }

        [HttpGet("rmdo-budget-targets")]
        public async Task<IActionResult> GetRmdoBudgetTargets([FromQuery] string fy)
        {
            if (!IsRmdoBudgetUser) return Forbid();
            var fyId = await ResolveFinancialYearIdAsync(fy);
            if (!fyId.HasValue) return BadRequest(new { message = "Invalid financial year." });
            var targets = await ResolveRmdoBudgetTargetsAsync(fyId.Value);
            if (targets == null) return Forbid();
            return Ok(targets);
        }

        [HttpGet("program-import-scope")]
        public async Task<IActionResult> GetProgramImportScope([FromQuery] int? targetHeadquarterId = null, [FromQuery] string? fy = null)
        {
            var role = (User.FindFirst(ClaimTypes.Role)?.Value ?? "").Trim().ToUpperInvariant();
            int.TryParse(User.FindFirst("spic:state_id")?.Value, out var stateId);
            int.TryParse(User.FindFirst("spic:region_id")?.Value, out var regionId);
            int.TryParse(User.FindFirst("spic:hq_id")?.Value, out var hqId);
            if (role is not ("SMD" or "SMDO" or "RMD" or "RMDO" or "MO" or "MDO")) return Forbid();
            var state = await _stateRepo.GetAll().Where(x => x.Id == stateId && x.IsActive).Select(x => x.StateName).FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(state)) return BadRequest("State not assigned.");
            string? region = null, hq = null;
            if (role is "RMD" or "RMDO" or "MO" or "MDO")
            {
                region = await _db.Set<Region>().Where(x => x.Id == regionId && x.StateId == stateId && x.IsActive).Select(x => x.RegionName).FirstOrDefaultAsync();
                if (string.IsNullOrWhiteSpace(region)) return BadRequest("Region not assigned.");
            }
            if (role is "MO" or "MDO")
            {
                hq = await _headquarterRepo.GetAll().Where(x => x.Id == hqId && x.RegionId == regionId && x.IsActive).Select(x => x.HeadquarterName).FirstOrDefaultAsync();
                if (string.IsNullOrWhiteSpace(hq)) return BadRequest("HQ not assigned.");
            }
            if (targetHeadquarterId.HasValue)
            {
                if (!IsRmdoBudgetUser) return Forbid();
                var fyId = await ResolveFinancialYearIdAsync(fy);
                if (!fyId.HasValue) return BadRequest(new { message = "Invalid financial year." });
                var targets = await ResolveRmdoBudgetTargetsAsync(fyId.Value);
                var target = targets?.SingleOrDefault(x => x.Id == targetHeadquarterId.Value);
                if (target == null) return Forbid();
                hqId = target.Id;
                hq = target.Id == 0 ? "Region MDO" : target.Name;
                return Ok(new { role, stateId, regionId, hqId, state, region, hq });
            }
            // Display optional assigned locations without changing role-based import filters.
            if (region == null && regionId > 0)
                region = await _db.Set<Region>().Where(x => x.Id == regionId && x.StateId == stateId && x.IsActive).Select(x => x.RegionName).FirstOrDefaultAsync();
            if (hq == null && hqId > 0 && !string.IsNullOrWhiteSpace(region))
                hq = await _headquarterRepo.GetAll().Where(x => x.Id == hqId && x.RegionId == regionId && x.IsActive).Select(x => x.HeadquarterName).FirstOrDefaultAsync();
            return Ok(new { role, stateId, regionId, hqId, state, region, hq });
        }

        [Authorize]
        [HttpGet("role-budget")]
        public async Task<IActionResult> GetRoleBudget(
[FromQuery] string fy, [FromQuery] int? targetHeadquarterId = null)
        {
            if (string.IsNullOrWhiteSpace(fy))
            {
                return BadRequest(new
                {
                    message = "Financial Year is required."
                });
            }

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            if (targetHeadquarterId.HasValue)
            {
                if (!IsRmdoBudgetUser) return Forbid();
                var targets = await ResolveRmdoBudgetTargetsAsync(fyId);
                var target = targets?.SingleOrDefault(x => x.Id == targetHeadquarterId.Value);
                if (target == null) return Forbid();
                return Ok(new RoleBudgetDto
                {
                    BudgetAmount = target.BudgetAmount,
                    BudgetLabel = target.Id == 0 ? "RMDO Available Budget" : target.Name + " Available Budget",
                    Source = target.Source
                });
            }


            // =========================================================
            // CLAIMS
            // =========================================================

            var role =
                User.FindFirst(ClaimTypes.Role)?.Value;

            var stateClaim =
                User.FindFirst("spic:state_id")?.Value;

            var regionClaim =
                User.FindFirst("spic:region_id")?.Value;

            var headquarterClaim =
                User.FindFirst("spic:hq_id")?.Value;

            if (string.IsNullOrWhiteSpace(role))
            {
                return Forbid();
            }

            int.TryParse(
                stateClaim,
                out int stateId);

            int.TryParse(
                regionClaim,
                out int regionId);

            int.TryParse(
                headquarterClaim,
                out int headquarterId);


            Console.WriteLine(
                $"ROLE BUDGET API => " +
                $"Role={role}, " +
                $"StateId={stateId}, " +
                $"RegionId={regionId}, " +
                $"HeadquarterId={headquarterId}, " +
                $"FY={fy}"
            );


            // =========================================================
            // SMM
            // StateBudgetAllocations
            // StateId + FY
            // Amount
            // =========================================================

            if (role == AppRole.SMM.ToString() ||
                role.Equals("SM", StringComparison.OrdinalIgnoreCase))
            {
                if (stateId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "State is not assigned."
                    });
                }

                var allocation =
                    await _db
                        .Set<StateBudgetAllocation>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.StateId == stateId &&
                            x.StateBudgetSummary != null && x.StateBudgetSummary.FY == fyId
                        );

                Console.WriteLine(
                    allocation == null
                        ? $"No StateBudgetAllocation found. StateId={stateId}, FY={fy}"
                        : $"StateBudgetAllocation found. Amount={allocation.Amount}"
                );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        allocation?.Amount ?? 0,

                    BudgetLabel =
                        "SMM Allotted Budget",

                    Source =
                        "StateBudgetAllocation.Amount"
                });
            }


            // =========================================================
            // SMD / SMDO
            // Budget source:
            // RegionBudgetSummary.RemainingAmount
            //
            // Filter:
            // StateId + FY
            // Sum remaining budget of all regions under the state.
            // =========================================================
            if (role == AppRole.SMD.ToString() ||
                role.Equals("SMDO", StringComparison.OrdinalIgnoreCase))
            {
                if (stateId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "State is not assigned."
                    });
                }

                var remainingAmount = await _db
                    .Set<RegionBudgetSummary>()
                    .AsNoTracking()
                    .Where(x =>
                        x.StateId == stateId &&
                        x.FY == fyId)
                    .SumAsync(x => (decimal?)x.RemainingAmount)
                    ?? 0m;

                Console.WriteLine(
                    $"SMDO Budget => " +
                    $"StateId={stateId}, " +
                    $"FYId={fyId}, " +
                    $"RemainingAmount={remainingAmount}"
                );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount = remainingAmount,

                    BudgetLabel =
                        "SMDO Available Budget",

                    Source =
                        "RegionBudgetSummaries.RemainingAmount"
                });
            }


            // =========================================================
            // RM
            // RegionBudgetAllocations
            // StateId + RegionId + FY
            // Amount
            // =========================================================

            if (role == AppRole.RM.ToString() ||
                role.Equals("RMM", StringComparison.OrdinalIgnoreCase))
            {
                if (stateId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "State is not assigned."
                    });
                }

                if (regionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "Region is not assigned."
                    });
                }

                var allocation =
                    await _db
                        .Set<RegionBudgetAllocation>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.StateId == stateId &&
                            x.RegionId == regionId &&
                            x.RegionBudgetSummary != null && x.RegionBudgetSummary.FY == fyId
                        );


                Console.WriteLine(
                    allocation == null
                        ? $"No RegionBudgetAllocation found. StateId={stateId}, RegionId={regionId}, FY={fy}"
                        : $"RegionBudgetAllocation found. Amount={allocation.Amount}"
                );


                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        allocation?.Amount ?? 0,

                    BudgetLabel =
                        "RM Allotted Budget",

                    Source =
                        "RegionBudgetAllocation.Amount"
                });
            }


            // =========================================================
            // RMD / RMDO
            // Budget source:
            // HeadquarterBudgetSummary.RemainingAmount
            //
            // Filter:
            // RegionId + FY
            // Sum remaining budget of all HQ summaries under the region.
            // =========================================================
            if (role == AppRole.RMD.ToString() ||
                role.Equals("RMDO", StringComparison.OrdinalIgnoreCase))
            {
                if (stateId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "State is not assigned."
                    });
                }

                if (regionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "Region is not assigned."
                    });
                }

                var remainingAmount = await _db
                    .Set<HeadquarterBudgetSummary>()
                    .AsNoTracking()
                    .Where(x =>
                        x.RegionId == regionId &&
                        x.FY == fyId)
                    .SumAsync(x => (decimal?)x.RemainingAmount)
                    ?? 0m;

                Console.WriteLine(
                    $"RMDO Budget => " +
                    $"StateId={stateId}, " +
                    $"RegionId={regionId}, " +
                    $"FYId={fyId}, " +
                    $"RemainingAmount={remainingAmount}"
                );

                return Ok(new RoleBudgetDto
                {
                    BudgetAmount = remainingAmount,

                    BudgetLabel =
                        "RMDO Available Budget",

                    Source =
                        "HeadquarterBudgetSummaries.RemainingAmount"
                });
            }


            // =========================================================
            // MO
            // HeadquarterBudgetAllocations
            // RegionId + HeadquarterId + FY
            // Amount
            // =========================================================

            if (role == AppRole.MO.ToString() ||
                role == AppRole.MDO.ToString())
            {
                if (regionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "Region is not assigned."
                    });
                }

                if (headquarterId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "Headquarter is not assigned."
                    });
                }

                var allocation =
                    await _db
                        .Set<HeadquarterBudgetAllocation>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x =>
                            x.RegionId == regionId &&
                            x.HeadquarterId == headquarterId &&
                            x.HeadquarterBudgetSummary != null && x.HeadquarterBudgetSummary.FY == fyId
                        );


                Console.WriteLine(
                    allocation == null
                        ? $"No HeadquarterBudgetAllocation found. RegionId={regionId}, HeadquarterId={headquarterId}, FY={fy}"
                        : $"HeadquarterBudgetAllocation found. Amount={allocation.Amount}"
                );


                return Ok(new RoleBudgetDto
                {
                    BudgetAmount =
                        allocation?.Amount ?? 0,

                    BudgetLabel =
                        "HQ Allotted Budget",

                    Source =
                        "HeadquarterBudgetAllocation.Amount"
                });
            }


            // =========================================================
            // OTHER ROLES
            // =========================================================

            return Ok(new RoleBudgetDto
            {
                BudgetAmount = 0,
                BudgetLabel = "Available Budget",
                Source = string.Empty
            });
        }

        [Authorize]
        [HttpGet("approved-programs")]
        public async Task<IActionResult> GetApprovedPrograms()
        {
            var role = (
                User.FindFirst(ClaimTypes.Role)?.Value
                ?? User.FindFirst("role")?.Value
                ?? string.Empty
            ).Trim().ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(role))
                return Forbid();

            var stateClaim = User.FindFirst("spic:state_id")?.Value;
            var regionClaim = User.FindFirst("spic:region_id")?.Value;
            var hqClaim = User.FindFirst("spic:hq_id")?.Value;

            int.TryParse(stateClaim, out int stateId);
            int.TryParse(regionClaim, out int regionId);
            int.TryParse(hqClaim, out int headquartersId);

            var query = _db.Set<BudgetProgramMains>()
                .AsNoTracking()
                .Include(x => x.FinancialYear)
                .AsQueryable();

            // Existing role scope logic preserved.
            if (role == AppRole.Admin.ToString().ToUpperInvariant())
            {
                // Admin sees all approved budgets.
            }
            else if (role == AppRole.SMM.ToString().ToUpperInvariant() ||
                     role == AppRole.SMD.ToString().ToUpperInvariant() ||
                     role == "SMDO")
            {
                if (stateId <= 0)
                    return BadRequest(new { message = "State not assigned for user." });

                query = query.Where(x => x.StateId == stateId);
            }
            else if (role == AppRole.RM.ToString().ToUpperInvariant() ||
                     role == AppRole.RMD.ToString().ToUpperInvariant() ||
                     role == "RMM" ||
                     role == "RMDO")
            {
                if (stateId <= 0)
                    return BadRequest(new { message = "State not assigned for user." });

                if (regionId <= 0)
                    return BadRequest(new { message = "Region not assigned for user." });

                query = query.Where(x =>
                    x.StateId == stateId &&
                    x.RegionId == regionId);
            }
            else if (role == AppRole.MO.ToString().ToUpperInvariant() ||
                     role == AppRole.MDO.ToString().ToUpperInvariant() ||
                     role == AppRole.JMDO.ToString().ToUpperInvariant())
            {
                if (stateId <= 0)
                    return BadRequest(new { message = "State not assigned for user." });

                if (regionId <= 0)
                    return BadRequest(new { message = "Region not assigned for user." });

                if (headquartersId <= 0)
                    return BadRequest(new { message = "Headquarter not assigned for user." });

                query = query.Where(x =>
                    x.StateId == stateId &&
                    x.RegionId == regionId &&
                    x.HeadQuartersId == headquartersId);
            }
            else
            {
                return Forbid();
            }

            // OLD CSR-1 month rule preserved exactly:
            // day <= 26 => next month, day >= 27 => second month.
            var indiaTime = TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.UtcNow,
                TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));

            var targetMonth = new DateTime(
                indiaTime.Year,
                indiaTime.Month,
                1
            ).AddMonths(indiaTime.Day <= 26 ? 1 : 2);

            int month = targetMonth.Month;
            int year = targetMonth.Year;

            // FinancialYears master stores values like "FY 26-27".
            // Resolve that master row once, then use its Id everywhere below.
            // Do not compare BudgetProgramMains against formatted FY strings.
            int fyStartYear =
                targetMonth.Month >= 4
                    ? targetMonth.Year
                    : targetMonth.Year - 1;

            int fyEndYear = fyStartYear + 1;

            string targetFinancialYearName =
                $"FY {fyStartYear % 100:D2}-{fyEndYear % 100:D2}";

            var targetFinancialYearId =
                await ResolveFinancialYearIdAsync(targetFinancialYearName);

            if (!targetFinancialYearId.HasValue)
            {
                return BadRequest(new
                {
                    message =
                        $"Financial Year '{targetFinancialYearName}' was not found in FinancialYears master."
                });
            }

            // Latest enum status + authoritative FinancialYear FK.
            query = query.Where(x =>
                x.Status == BudgetProgramStatus.Approved &&
                x.FinancialYearId == targetFinancialYearId.Value);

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

            var response = result.Select(x => new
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

            Console.WriteLine(
                $"[ApprovedPrograms] Role={role}, StateId={stateId}, RegionId={regionId}, " +
                $"HQId={headquartersId}, TargetMonth={targetMonth:MMMM yyyy}, " +
                $"FY={targetFinancialYearName}, FYId={targetFinancialYearId.Value}, Records={response.Count}");

            return Ok(response);
        }


        // Manual CSR-1 allocation: separate from all existing budget workflows.
        public sealed class ManualProgramRequest
        {
            public int ProgramId { get; set; }
            public int Count { get; set; }
            public decimal ProgramBudget { get; set; }
            public int Month { get; set; }
            public int Year { get; set; }
        }

        private async Task<BudgetProgramMains?> CreateEmergencyBudgetParentAsync(int month, int year)
        {
            var role = User.FindFirst(ClaimTypes.Role)?.Value;
            bool state = IsSmUser();
            bool region = IsRmUser();
            bool mo = role == AppRole.MO.ToString() || role == AppRole.MDO.ToString() || role == AppRole.JMDO.ToString();
            if ((!state && !region && !mo) || CurrentUserId == "System") return null;
            if (!int.TryParse(User.FindFirst("spic:state_id")?.Value, out var stateId) || stateId <= 0) return null;
            int.TryParse(User.FindFirst("spic:region_id")?.Value, out var r);
            int.TryParse(User.FindFirst("spic:hq_id")?.Value, out var h);
            if ((region || mo) && r <= 0 || mo && h <= 0) return null;
            int? regionId = r > 0 ? r : null;
            int? hqId = h > 0 ? h : null;
            // Match existing approved-programs API month rule; fail closed if UI differs.
            var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));
            var target = new DateTime(now.Year, now.Month, 1).AddMonths(now.Day <= 26 ? 1 : 2);
            if (target.Month != month || target.Year != year) return null;
            var start = target.Month >= 4 ? target.Year : target.Year - 1;
            var fy = await ResolveFinancialYearIdAsync($"FY {start % 100:D2}-{(start + 1) % 100:D2}");
            if (!fy.HasValue) return null;
            // Separate emergency parent: no existing approved plan or available balance required.
            // Approved is the existing CSR-1 eligibility status, not a new financial sanction.
            return new BudgetProgramMains
            {
                StateId = stateId,
                RegionId = regionId,
                HeadQuartersId = hqId,
                FinancialYearId = fy.Value,
                Status = BudgetProgramStatus.Approved,
                ApprovedAmount = 0m,
                CreatedBy = CurrentUserId,
                CreatedAt = DateTime.Now
            };
        }

        [HttpPost("manual-program")]
        public async Task<IActionResult> SaveManualProgram([FromBody] ManualProgramRequest request)
        {
            if (request.Count <= 0 || request.ProgramBudget <= 0 || request.ProgramId <= 0 ||
                request.ProgramBudget != Math.Round(request.ProgramBudget, 2))
                return BadRequest(new { message = "Enter a valid program, count and budget (maximum two decimals)." });
            try
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var main = await CreateEmergencyBudgetParentAsync(request.Month, request.Year);
                if (main == null) return BadRequest(new { message = "Invalid user scope, financial year or CSR-1 target month." });
                // Reuse master eligibility and fixed/changeable amount rules server-side.
                var masterResult = await GetProgramMasterList();
                if (masterResult is not OkObjectResult { Value: IEnumerable<ProgramWiseBudgetDto> masters }) return Forbid();
                var master = masters.SingleOrDefault(x => x.ProgramId == request.ProgramId);
                if (master == null) return BadRequest(new { message = "Program is not applicable to your state and role." });
                if (!master.IsChangeAmount && request.ProgramBudget != master.BudgetAmount)
                    return BadRequest(new { message = "Budget must match the state program master amount." });
                // Emergency allocation is intentionally not limited by remaining planned funds.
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

        public class SaveProgramBudgetRequest
        {
            public bool FromImport { get; set; }
            // Null = legacy own selection; 0 = RMDO own; positive = assigned HQ ID.
            public int? TargetHeadquarterId { get; set; }
            public int FinancialYearId { get; set; }

            public decimal ApprovedAmount { get; set; }

            public List<SaveProgramBudgetItemRequest> Programs { get; set; } = new();
        }

        public class SaveProgramBudgetItemRequest
        {
            public int ProgramId { get; set; }

            public decimal ProgramBudget { get; set; }

            public decimal AprilCount { get; set; }
            public decimal MayCount { get; set; }
            public decimal JuneCount { get; set; }
            public decimal JulyCount { get; set; }
            public decimal AugustCount { get; set; }
            public decimal SeptemberCount { get; set; }
            public decimal OctoberCount { get; set; }
            public decimal NovemberCount { get; set; }
            public decimal DecemberCount { get; set; }
            public decimal JanuaryCount { get; set; }
            public decimal FebruaryCount { get; set; }
            public decimal MarchCount { get; set; }
        }

        private async Task AddBudgetProgramHistoryAsync(
            BudgetProgramMains main,
            BudgetProgramStatus status,
            string? actionBy,
            DateTime actionAt)
        {
            var programs = main.Id > 0
                ? await _db.Set<BudgetProgram>()
                    .AsNoTracking()
                    .Where(x => x.BudgetProgramMainId == main.Id)
                    .ToListAsync()
                : (main.Programs?.ToList() ?? new List<BudgetProgram>());

            foreach (var p in programs)
            {
                _db.Set<BudgetProgramHistory>().Add(new BudgetProgramHistory
                {
                    BudgetProgramMainId = main.Id,
                    BudgetProgramId = p.Id > 0 ? p.Id : null,
                    ProgramId = p.ProgramId,
                    ProgramBudget = p.ProgramBudget,
                    AprilCount = p.AprilCount,
                    MayCount = p.MayCount,
                    JuneCount = p.JuneCount,
                    JulyCount = p.JulyCount,
                    AugustCount = p.AugustCount,
                    SeptemberCount = p.SeptemberCount,
                    OctoberCount = p.OctoberCount,
                    NovemberCount = p.NovemberCount,
                    DecemberCount = p.DecemberCount,
                    JanuaryCount = p.JanuaryCount,
                    FebruaryCount = p.FebruaryCount,
                    MarchCount = p.MarchCount,
                    Status = status,
                    ActionBy = actionBy,
                    ActionAt = actionAt
                });
            }
        }

        private sealed class CreatorRoleLookup
        {
            public string UserId { get; set; } = "";
            public string RoleName { get; set; } = "";
        }

        private async Task<AppRole?> GetBudgetCreatorRoleAsync(string? createdBy)
        {
            if (string.IsNullOrWhiteSpace(createdBy))
                return null;

            // Validate the creator UserId before querying.
            if (!Guid.TryParse(createdBy, out Guid creatorUserId))
                return null;

            var connection = _db.Database.GetDbConnection();

            bool openedHere =
                connection.State != System.Data.ConnectionState.Open;

            try
            {
                if (openedHere)
                    await _db.Database.OpenConnectionAsync();

                await using var command = connection.CreateCommand();

                command.CommandText = @"
            SELECT ""Role""::text
            FROM public.""Employeelogins""
            WHERE ""UserId""::text = @creatorUserId
            LIMIT 1";

                var parameter = command.CreateParameter();
                parameter.ParameterName = "@creatorUserId";
                parameter.Value = creatorUserId.ToString();
                command.Parameters.Add(parameter);

                var raw = await command.ExecuteScalarAsync();

                if (raw == null || raw == DBNull.Value)
                    return null;

                string? roleValue = raw.ToString()?.Trim();

                if (string.IsNullOrWhiteSpace(roleValue))
                    return null;

                // Supports enum names: SMD, SMM, RM, RMD, MO.
                // Also supports numeric enum values: 4, 5, 6, 7, etc.
                if (Enum.TryParse<AppRole>(
                        roleValue,
                        ignoreCase: true,
                        out var creatorRole)
                    && Enum.IsDefined(typeof(AppRole), creatorRole))
                {
                    return creatorRole;
                }

                return null;
            }
            finally
            {
                if (openedHere)
                    await _db.Database.CloseConnectionAsync();
            }
        }

        // Resolve budget submitters in one database round-trip using the existing
        // Employeelogins.UserId -> EmployeeInformationID -> EmployeeInformation.Id relationship.
        // This only supplies a display name; workflow ownership still uses CreatedBy/UserId.
        private async Task<Dictionary<string, string>> GetBudgetSubmitterNamesAsync(
            IEnumerable<string?> userIds)
        {
            var ids = userIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (ids.Length == 0)
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var rows = await (
                from login in _db.Set<Employeelogin>().AsNoTracking()
                join employee in _db.Set<EmployeeInformation>().AsNoTracking()
                    on login.EmployeeInformationID equals employee.Id
                where ids.Contains(login.UserId)
                select new { login.UserId, employee.Name }
            ).ToListAsync();

            return rows
                .Where(x => !string.IsNullOrWhiteSpace(x.UserId) &&
                            !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.UserId.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name.Trim(),
                    StringComparer.OrdinalIgnoreCase);
        }

        [Authorize]
        [HttpGet("pending-program-approvals")]
        public async Task<IActionResult> GetPendingProgramApprovals([FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            string role = (User.FindFirst(ClaimTypes.Role)?.Value
                ?? User.FindFirst("role")?.Value ?? "").Trim().ToUpperInvariant();

            bool isSmm = role == AppRole.SMM.ToString().ToUpperInvariant();
            bool isRmm = role == AppRole.RM.ToString().ToUpperInvariant() || role == "RMM";
            if (!isSmm && !isRmm) return Forbid();

            if (!int.TryParse(User.FindFirst("spic:state_id")?.Value, out int stateId)
                || stateId <= 0)
                return BadRequest(new { message = "Logged-in approver has no valid state claim." });

            int regionId = 0;
            if (isRmm && (!int.TryParse(User.FindFirst("spic:region_id")?.Value, out regionId)
                || regionId <= 0))
                return BadRequest(new { message = "Logged-in RMM has no valid region claim." });

            var query = _db.Set<BudgetProgramMains>()
                .AsNoTracking()
                .AsSplitQuery()
                .Include(m => m.FinancialYear)
                .Include(m => m.Programs)!
                    .ThenInclude(p => p.Program)
                    .ThenInclude(p => p.ProgramType)
                .Where(m => m.FinancialYearId == fyId
                    && m.Status == BudgetProgramStatus.Validated
                    && m.StateId == stateId);

            if (isRmm)
                query = query.Where(m => m.RegionId == regionId);

            var candidates = await query.OrderByDescending(m => m.CreatedAt).ToListAsync();
            var submitterNames = await GetBudgetSubmitterNamesAsync(candidates.Select(m => m.CreatedBy));
            var candidateHqIds = candidates.Where(m => m.HeadQuartersId.HasValue)
                .Select(m => m.HeadQuartersId!.Value).Distinct().ToArray();
            var hqNames = await _headquarterRepo.GetAll().AsNoTracking()
                .Where(h => candidateHqIds.Contains(h.Id))
                .ToDictionaryAsync(h => h.Id, h => h.HeadquarterName);
            var roleCache = new Dictionary<string, AppRole?>(StringComparer.Ordinal);
            var result = new List<object>();

            foreach (var main in candidates)
            {
                var creatorId = main.CreatedBy?.Trim();
                if (string.IsNullOrWhiteSpace(creatorId)) continue;
                if (!roleCache.TryGetValue(creatorId, out var creatorRole))
                {
                    creatorRole = await GetBudgetCreatorRoleAsync(creatorId);
                    roleCache[creatorId] = creatorRole;
                }

                // SMM approves only SMDO submissions
                if (isSmm && creatorRole != AppRole.SMD)
                    continue;

                // RM approves HQ-flow submissions: MDO / RMDO (MO kept for plans created before the flow change)
                if (isRmm && !IsHqBudgetCreatorRole(creatorRole))
                    continue;

                result.Add(new
                {
                    main.Id,
                    main.FinancialYearId,
                    FinancialYear = main.FinancialYear != null ? main.FinancialYear.Name : main.FinancialYearId.ToString(),
                    SubmittedBy = creatorId,
                    SubmittedByName = submitterNames.TryGetValue(creatorId, out var employeeName)
                        ? employeeName : "",
                    SubmittedRole = creatorRole.ToString(),
                    BudgetLocation = main.HeadQuartersId.HasValue && main.HeadQuartersId.Value > 0
                        ? (hqNames.TryGetValue(main.HeadQuartersId.Value, out var hqName) ? hqName : $"HQ #{main.HeadQuartersId.Value}")
                        : creatorRole == AppRole.RMD ? "RMDO - Own Budget" : "",
                    Status = main.Status.ToString(),
                    TotalBudget = main.AllocatedAmount,
                    Programs = (main.Programs ?? new List<BudgetProgram>())
                        .OrderBy(p => p.ProgramId)
                        .Select(p => new
                        {
                            p.ProgramId,
                            ProgramTypeId = p.Program?.ProgramTypeId ?? 0,
                            ProgramType = p.Program?.ProgramType?.Name ?? "",
                            ProgramName = p.Program?.Name ?? "",
                            // Replace with actual ProgramMaster -> ProgramType relationship once known.                            
                            BudgetAmount = p.TotalBudget,
                            p.TotalBudget,
                            IsChangeAmount = p.Program?.ProgramType?.IsChangeAmount ?? false,
                            p.AprilCount,
                            AprilBudget = p.April,
                            p.MayCount,
                            MayBudget = p.May,
                            p.JuneCount,
                            JuneBudget = p.June,
                            p.JulyCount,
                            JulyBudget = p.July,
                            p.AugustCount,
                            AugustBudget = p.August,
                            p.SeptemberCount,
                            SeptemberBudget = p.September,
                            p.OctoberCount,
                            OctoberBudget = p.October,
                            p.NovemberCount,
                            NovemberBudget = p.November,
                            p.DecemberCount,
                            DecemberBudget = p.December,
                            p.JanuaryCount,
                            JanuaryBudget = p.January,
                            p.FebruaryCount,
                            FebruaryBudget = p.February,
                            p.MarchCount,
                            MarchBudget = p.March
                        }).ToList()
                });
            }

            return Ok(result);
        }


        [Authorize]
        [HttpPost("{id:int}/approve-program")]
        public async Task<IActionResult> ApproveProgram(
      int id,
      [FromBody] ApproveProgramBudgetRequest request)
        {
            string role = (User.FindFirst(ClaimTypes.Role)?.Value
                ?? User.FindFirst("role")?.Value ?? "")
                .Trim().ToUpperInvariant();

            bool isSmm = role == AppRole.SMM.ToString().ToUpperInvariant();
            bool isRmm = role == AppRole.RM.ToString().ToUpperInvariant()
                         || role == "RMM";

            if (!isSmm && !isRmm)
                return Forbid();

            if (!int.TryParse(
                    User.FindFirst("spic:state_id")?.Value,
                    out int stateId) || stateId <= 0)
                return BadRequest(new { message = "Invalid state claim." });

            int regionId = 0;

            if (isRmm && (!int.TryParse(
                    User.FindFirst("spic:region_id")?.Value,
                    out regionId) || regionId <= 0))
                return BadRequest(new { message = "Invalid region claim." });

            if (string.IsNullOrWhiteSpace(CurrentUserId))
                return Unauthorized();

            if (request?.Programs == null || request.Programs.Count == 0)
                return BadRequest(new { message = "No programs received." });

            if (request.Programs.Any(x => x.ProgramId <= 0) ||
                request.Programs.GroupBy(x => x.ProgramId).Any(g => g.Count() > 1))
                return BadRequest(new { message = "Invalid or duplicate ProgramId." });

            var query = _db.Set<BudgetProgramMains>()
                .AsNoTracking()
                .Where(x => x.Id == id &&
                            x.StateId == stateId &&
                            x.Status == BudgetProgramStatus.Validated);

            if (isRmm)
                query = query.Where(x => x.RegionId == regionId);

            var submission = await query.FirstOrDefaultAsync();

            if (submission == null)
                return Conflict(new { message = "No pending submission found." });

            if (string.Equals(
                submission.CreatedBy,
                CurrentUserId,
                StringComparison.OrdinalIgnoreCase))
                return Forbid();

            var creatorRole =
                await GetBudgetCreatorRoleAsync(submission.CreatedBy);

            if (isSmm && creatorRole != AppRole.SMD)
                return Forbid();

            if (isRmm && !IsHqBudgetCreatorRole(creatorRole))
                return Forbid();

            await using var transaction =
                await _db.Database.BeginTransactionAsync();

            try
            {
                // Prevent another approver from processing the same submission.
                var now = DateTime.UtcNow;

                int claimed = await _db.Set<BudgetProgramMains>()
                    .Where(x => x.Id == id &&
                                x.StateId == stateId &&
                                (isSmm || x.RegionId == regionId) &&
                                x.Status == BudgetProgramStatus.Validated)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Status, BudgetProgramStatus.Approved)
                        .SetProperty(x => x.ApprovedBy, CurrentUserId)
                        .SetProperty(x => x.ApprovedAt, now));

                if (claimed != 1)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { message = "Already approved or processed." });
                }

                // Load the tracked parent and its existing children.
                var main = await _db.Set<BudgetProgramMains>()
                    .Include(x => x.Programs)
                    .FirstAsync(x => x.Id == id);

                var oldPrograms = main.Programs.ToList();

                var oldIds = oldPrograms
                    .Select(x => x.ProgramId)
                    .OrderBy(x => x)
                    .ToArray();

                var newIds = request.Programs
                    .Select(x => x.ProgramId)
                    .OrderBy(x => x)
                    .ToArray();

                // Do not allow an approver to add/remove programs.
                if (!oldIds.SequenceEqual(newIds))
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "Submitted program list does not match saved programs."
                    });
                }

                // Obtain editable flags from database, not the browser.
                var programMasters = await _db.Set<ProgramMaster>()
                    .AsNoTracking()
                    .Include(x => x.ProgramType)
                    .Where(x => newIds.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id);

                var oldByProgramId =
                    oldPrograms.ToDictionary(x => x.ProgramId);

                var revisedPrograms = new List<BudgetProgram>();
                decimal totalAllocated = 0m;

                foreach (var item in request.Programs)
                {
                    if (!programMasters.TryGetValue(item.ProgramId, out var master)
                        || master.ProgramType == null)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new
                        {
                            message = $"Program Type missing for {item.ProgramId}."
                        });
                    }

                    var counts = new[]
                    {
                item.AprilCount, item.MayCount, item.JuneCount,
                item.JulyCount, item.AugustCount, item.SeptemberCount,
                item.OctoberCount, item.NovemberCount, item.DecemberCount,
                item.JanuaryCount, item.FebruaryCount, item.MarchCount
            };

                    if (item.TotalBudget < 0 ||
                        counts.Any(c => c < 0 || c != decimal.Truncate(c)))
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new
                        {
                            message = "Budget amounts and monthly counts must be valid."
                        });
                    }

                    var old = oldByProgramId[item.ProgramId];

                    decimal baseAmount = master.ProgramType.IsChangeAmount
                        ? item.TotalBudget
                        : old.TotalBudget;

                    var revised = new BudgetProgram
                    {
                        ProgramId = item.ProgramId,
                        TotalBudget = baseAmount,

                        AprilCount = item.AprilCount,
                        April = baseAmount * item.AprilCount,

                        MayCount = item.MayCount,
                        May = baseAmount * item.MayCount,

                        JuneCount = item.JuneCount,
                        June = baseAmount * item.JuneCount,

                        JulyCount = item.JulyCount,
                        July = baseAmount * item.JulyCount,

                        AugustCount = item.AugustCount,
                        August = baseAmount * item.AugustCount,

                        SeptemberCount = item.SeptemberCount,
                        September = baseAmount * item.SeptemberCount,

                        OctoberCount = item.OctoberCount,
                        October = baseAmount * item.OctoberCount,

                        NovemberCount = item.NovemberCount,
                        November = baseAmount * item.NovemberCount,

                        DecemberCount = item.DecemberCount,
                        December = baseAmount * item.DecemberCount,

                        JanuaryCount = item.JanuaryCount,
                        January = baseAmount * item.JanuaryCount,

                        FebruaryCount = item.FebruaryCount,
                        February = baseAmount * item.FebruaryCount,

                        MarchCount = item.MarchCount,
                        March = baseAmount * item.MarchCount
                    };

                    decimal rowTotal =
                        revised.April + revised.May + revised.June +
                        revised.July + revised.August + revised.September +
                        revised.October + revised.November + revised.December +
                        revised.January + revised.February + revised.March;

                    totalAllocated += rowTotal;
                    revisedPrograms.Add(revised);
                }

                // ApprovedAmount is the ceiling stored at submission time.
                // Never compare against AllocatedAmount or a hardcoded zero.
                decimal approvedAmount = main.ApprovedAmount;

                if (approvedAmount <= 0m)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "The submission has no valid approved budget ceiling."
                    });
                }

                if (totalAllocated <= 0m)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "Allocate a positive budget to at least one program."
                    });
                }

                if (totalAllocated > approvedAmount)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = $"Total allocated budget {totalAllocated:N0} cannot exceed approved budget {approvedAmount:N0}.",
                        TotalAllocated = totalAllocated,
                        ApprovedAmount = approvedAmount,
                        ExceededAmount = totalAllocated - approvedAmount
                    });
                }

                decimal remainingAmount = approvedAmount - totalAllocated;

                // Delete children for THIS submission only.
                _db.Set<BudgetProgram>().RemoveRange(oldPrograms);

                // Flush deletes before inserting replacements.
                // The transaction will roll back these deletes if insertion fails.
                await _db.SaveChangesAsync();

                // Insert fresh children linked to the same parent.
                foreach (var revised in revisedPrograms)
                {
                    main.Programs.Add(revised);
                }

                // Existing parent is retained, including its ApprovedAmount.
                main.AllocatedAmount = totalAllocated;
                // Remaining amount is derived from ApprovedAmount - AllocatedAmount.
                // Status, ApprovedBy, ApprovedAt were set by ExecuteUpdateAsync.

                await _db.SaveChangesAsync();
                await AddBudgetProgramHistoryAsync(main, BudgetProgramStatus.Approved, CurrentUserId, now);
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    message = "Budget updated and approved successfully.",
                    BudgetProgramMainId = id,
                    Status = BudgetProgramStatus.Approved.ToString(),
                    ApprovedBy = CurrentUserId,
                    ApprovedAt = now,
                    ApprovedAmount = approvedAmount,
                    AllocatedAmount = totalAllocated,
                    RemainingAmount = remainingAmount
                });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();

                Console.WriteLine($"Approval failed: {ex}");

                return StatusCode(500, new
                {
                    message = "Budget approval failed. Changes were rolled back."
                });
            }
        }

        [Authorize]
        [HttpGet("pending-program-validations")]
        public async Task<IActionResult> GetPendingProgramValidations([FromQuery] string fy)
        {
            if (string.IsNullOrWhiteSpace(fy))
                return BadRequest(new { message = "Financial year is required." });

            var resolvedFinancialYearId = await ResolveFinancialYearIdAsync(fy);
            if (!resolvedFinancialYearId.HasValue)
                return BadRequest(new { message = $"Financial Year '{fy}' was not found." });
            var fyId = resolvedFinancialYearId.Value;

            string role = (User.FindFirst(ClaimTypes.Role)?.Value
                ?? User.FindFirst("role")?.Value ?? "").Trim().ToUpperInvariant();

            bool isSmd = role == AppRole.SMD.ToString().ToUpperInvariant();
            // HQ flow: MO validates MDO / RMDO submissions.
            bool isMo = role == AppRole.MO.ToString().ToUpperInvariant();
            if (!isSmd && !isMo) return Forbid();

            if (!int.TryParse(User.FindFirst("spic:state_id")?.Value, out int stateId)
                || stateId <= 0)
                return BadRequest(new { message = "Logged-in validator has no valid state claim." });

            int regionId = 0;
            if (isMo && (!int.TryParse(User.FindFirst("spic:region_id")?.Value, out regionId)
                || regionId <= 0))
                return BadRequest(new { message = "Logged-in MO has no valid region claim." });
            int moHqId = 0;
            if (isMo && (!int.TryParse(User.FindFirst("spic:hq_id")?.Value, out moHqId)
                || moHqId <= 0))
                return BadRequest(new { message = "Logged-in MO has no valid headquarter claim." });

            var query = _db.Set<BudgetProgramMains>()
                .AsNoTracking()
                .AsSplitQuery()
                .Include(m => m.FinancialYear)
                .Include(m => m.Programs)!
                    .ThenInclude(p => p.Program)
                    .ThenInclude(p => p.ProgramType)
                .Where(m => m.FinancialYearId == fyId
                    && m.Status == BudgetProgramStatus.Submitted
                    && m.StateId == stateId);

            // MO: plans of the MO's own HQ, plus RMDO own (no-HQ) plans of the MO's region.
            if (isMo)
                query = query.Where(m => m.RegionId == regionId &&
                    (m.HeadQuartersId == null || m.HeadQuartersId <= 0 || m.HeadQuartersId == moHqId));

            var candidates = await query.OrderByDescending(m => m.CreatedAt).ToListAsync();
            var submitterNames = await GetBudgetSubmitterNamesAsync(candidates.Select(m => m.CreatedBy));
            var candidateHqIds = candidates.Where(m => m.HeadQuartersId.HasValue)
                .Select(m => m.HeadQuartersId!.Value).Distinct().ToArray();
            var hqNames = await _headquarterRepo.GetAll().AsNoTracking()
                .Where(h => candidateHqIds.Contains(h.Id))
                .ToDictionaryAsync(h => h.Id, h => h.HeadquarterName);
            var roleCache = new Dictionary<string, AppRole?>(StringComparer.Ordinal);
            var result = new List<object>();

            foreach (var main in candidates)
            {
                var creatorId = main.CreatedBy?.Trim();
                if (string.IsNullOrWhiteSpace(creatorId)) continue;
                if (!roleCache.TryGetValue(creatorId, out var creatorRole))
                {
                    creatorRole = await GetBudgetCreatorRoleAsync(creatorId);
                    roleCache[creatorId] = creatorRole;
                }

                bool isOwnSubmission = string.Equals(
                    creatorId, CurrentUserId?.Trim(),
                    StringComparison.OrdinalIgnoreCase);

                // SMD: own submissions only. MO: MDO / RMDO submissions in scope
                // (MO-created plans from before the flow change stay validatable).
                if (isSmd && !(creatorRole == AppRole.SMD && isOwnSubmission))
                    continue;
                if (isMo && !IsHqBudgetCreatorRole(creatorRole))
                    continue;

                result.Add(new
                {
                    main.Id,
                    main.FinancialYearId,
                    FinancialYear = main.FinancialYear != null ? main.FinancialYear.Name : main.FinancialYearId.ToString(),
                    SubmittedBy = creatorId,
                    SubmittedByName = submitterNames.TryGetValue(creatorId, out var employeeName)
                        ? employeeName : "",
                    SubmittedRole = creatorRole.ToString(),
                    BudgetLocation = main.HeadQuartersId.HasValue && main.HeadQuartersId.Value > 0
                        ? (hqNames.TryGetValue(main.HeadQuartersId.Value, out var hqName) ? hqName : $"HQ #{main.HeadQuartersId.Value}")
                        : creatorRole == AppRole.RMD ? "RMDO - Own Budget" : "",
                    Status = main.Status.ToString(),
                    TotalBudget = main.AllocatedAmount,
                    Programs = (main.Programs ?? new List<BudgetProgram>())
                        .OrderBy(p => p.ProgramId)
                        .Select(p => new
                        {
                            p.ProgramId,
                            ProgramTypeId = p.Program?.ProgramTypeId ?? 0,
                            ProgramType = p.Program?.ProgramType?.Name ?? "",
                            ProgramName = p.Program?.Name ?? "",
                            // Replace with actual ProgramMaster -> ProgramType relationship once known.                            
                            BudgetAmount = p.TotalBudget,
                            p.TotalBudget,
                            IsChangeAmount = p.Program?.ProgramType?.IsChangeAmount ?? false,
                            p.AprilCount,
                            AprilBudget = p.April,
                            p.MayCount,
                            MayBudget = p.May,
                            p.JuneCount,
                            JuneBudget = p.June,
                            p.JulyCount,
                            JulyBudget = p.July,
                            p.AugustCount,
                            AugustBudget = p.August,
                            p.SeptemberCount,
                            SeptemberBudget = p.September,
                            p.OctoberCount,
                            OctoberBudget = p.October,
                            p.NovemberCount,
                            NovemberBudget = p.November,
                            p.DecemberCount,
                            DecemberBudget = p.December,
                            p.JanuaryCount,
                            JanuaryBudget = p.January,
                            p.FebruaryCount,
                            FebruaryBudget = p.February,
                            p.MarchCount,
                            MarchBudget = p.March
                        }).ToList()
                });
            }

            return Ok(result);
        }


        [Authorize]
        [HttpPost("{id:int}/validate-program")]
        public async Task<IActionResult> ValidateProgram(
      int id,
      [FromBody] ApproveProgramBudgetRequest request)
        {
            string role = (User.FindFirst(ClaimTypes.Role)?.Value
                ?? User.FindFirst("role")?.Value ?? "")
                .Trim().ToUpperInvariant();

            bool isSmd = role == AppRole.SMD.ToString().ToUpperInvariant();
            // HQ flow: MO validates MDO / RMDO submissions.
            bool isMo = role == AppRole.MO.ToString().ToUpperInvariant();

            if (!isSmd && !isMo)
                return Forbid();

            if (!int.TryParse(
                    User.FindFirst("spic:state_id")?.Value,
                    out int stateId) || stateId <= 0)
                return BadRequest(new { message = "Invalid state claim." });

            int regionId = 0;

            if (isMo && (!int.TryParse(
                    User.FindFirst("spic:region_id")?.Value,
                    out regionId) || regionId <= 0))
                return BadRequest(new { message = "Invalid region claim." });

            int moHqId = 0;

            if (isMo && (!int.TryParse(
                    User.FindFirst("spic:hq_id")?.Value,
                    out moHqId) || moHqId <= 0))
                return BadRequest(new { message = "Invalid headquarter claim." });

            if (string.IsNullOrWhiteSpace(CurrentUserId))
                return Unauthorized();

            if (request?.Programs == null || request.Programs.Count == 0)
                return BadRequest(new { message = "No programs received." });

            if (request.Programs.Any(x => x.ProgramId <= 0) ||
                request.Programs.GroupBy(x => x.ProgramId).Any(g => g.Count() > 1))
                return BadRequest(new { message = "Invalid or duplicate ProgramId." });

            var query = _db.Set<BudgetProgramMains>()
                .AsNoTracking()
                .Where(x => x.Id == id &&
                            x.StateId == stateId &&
                            x.Status == BudgetProgramStatus.Submitted);

            // MO: plans of the MO's own HQ, plus RMDO own (no-HQ) plans of the MO's region.
            if (isMo)
                query = query.Where(x => x.RegionId == regionId &&
                    (x.HeadQuartersId == null || x.HeadQuartersId <= 0 || x.HeadQuartersId == moHqId));

            var submission = await query.FirstOrDefaultAsync();

            if (submission == null)
                return Conflict(new { message = "No pending submission found." });

            var creatorRole = await GetBudgetCreatorRoleAsync(submission.CreatedBy);
            bool ownSubmission = string.Equals(
                submission.CreatedBy?.Trim(), CurrentUserId?.Trim(),
                StringComparison.OrdinalIgnoreCase);

            if (isSmd && !(creatorRole == AppRole.SMD && ownSubmission))
                return Forbid();
            if (isMo && !IsHqBudgetCreatorRole(creatorRole))
                return Forbid();

            await using var transaction =
                await _db.Database.BeginTransactionAsync();

            try
            {
                // Prevent another approver from processing the same submission.
                var now = DateTime.UtcNow;

                int claimed = await _db.Set<BudgetProgramMains>()
                    .Where(x => x.Id == id &&
                                x.StateId == stateId &&
                                (isSmd || x.RegionId == regionId) &&
                                x.Status == BudgetProgramStatus.Submitted)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Status, BudgetProgramStatus.Validated)
                        .SetProperty(x => x.ValidateBy, CurrentUserId)
                        .SetProperty(x => x.ValidateAt, now));

                if (claimed != 1)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { message = "Already validated or processed." });
                }

                // Load the tracked parent and its existing children.
                var main = await _db.Set<BudgetProgramMains>()
                    .Include(x => x.Programs)
                    .FirstAsync(x => x.Id == id);

                var oldPrograms = main.Programs.ToList();

                var oldIds = oldPrograms
                    .Select(x => x.ProgramId)
                    .OrderBy(x => x)
                    .ToArray();

                var newIds = request.Programs
                    .Select(x => x.ProgramId)
                    .OrderBy(x => x)
                    .ToArray();

                // Do not allow an approver to add/remove programs.
                if (!oldIds.SequenceEqual(newIds))
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "Submitted program list does not match saved programs."
                    });
                }

                // Obtain editable flags from database, not the browser.
                var programMasters = await _db.Set<ProgramMaster>()
                    .AsNoTracking()
                    .Include(x => x.ProgramType)
                    .Where(x => newIds.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id);

                var oldByProgramId =
                    oldPrograms.ToDictionary(x => x.ProgramId);

                var revisedPrograms = new List<BudgetProgram>();
                decimal totalAllocated = 0m;

                foreach (var item in request.Programs)
                {
                    if (!programMasters.TryGetValue(item.ProgramId, out var master)
                        || master.ProgramType == null)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new
                        {
                            message = $"Program Type missing for {item.ProgramId}."
                        });
                    }

                    var counts = new[]
                    {
                item.AprilCount, item.MayCount, item.JuneCount,
                item.JulyCount, item.AugustCount, item.SeptemberCount,
                item.OctoberCount, item.NovemberCount, item.DecemberCount,
                item.JanuaryCount, item.FebruaryCount, item.MarchCount
            };

                    if (item.TotalBudget < 0 ||
                        counts.Any(c => c < 0 || c != decimal.Truncate(c)))
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new
                        {
                            message = "Budget amounts and monthly counts must be valid."
                        });
                    }

                    var old = oldByProgramId[item.ProgramId];

                    decimal baseAmount = master.ProgramType.IsChangeAmount
                        ? item.TotalBudget
                        : old.TotalBudget;

                    var revised = new BudgetProgram
                    {
                        ProgramId = item.ProgramId,
                        TotalBudget = baseAmount,

                        AprilCount = item.AprilCount,
                        April = baseAmount * item.AprilCount,

                        MayCount = item.MayCount,
                        May = baseAmount * item.MayCount,

                        JuneCount = item.JuneCount,
                        June = baseAmount * item.JuneCount,

                        JulyCount = item.JulyCount,
                        July = baseAmount * item.JulyCount,

                        AugustCount = item.AugustCount,
                        August = baseAmount * item.AugustCount,

                        SeptemberCount = item.SeptemberCount,
                        September = baseAmount * item.SeptemberCount,

                        OctoberCount = item.OctoberCount,
                        October = baseAmount * item.OctoberCount,

                        NovemberCount = item.NovemberCount,
                        November = baseAmount * item.NovemberCount,

                        DecemberCount = item.DecemberCount,
                        December = baseAmount * item.DecemberCount,

                        JanuaryCount = item.JanuaryCount,
                        January = baseAmount * item.JanuaryCount,

                        FebruaryCount = item.FebruaryCount,
                        February = baseAmount * item.FebruaryCount,

                        MarchCount = item.MarchCount,
                        March = baseAmount * item.MarchCount
                    };

                    decimal rowTotal =
                        revised.April + revised.May + revised.June +
                        revised.July + revised.August + revised.September +
                        revised.October + revised.November + revised.December +
                        revised.January + revised.February + revised.March;

                    totalAllocated += rowTotal;
                    revisedPrograms.Add(revised);
                }

                // ApprovedAmount is the ceiling stored at submission time.
                // Never compare against AllocatedAmount or a hardcoded zero.
                decimal approvedAmount = main.ApprovedAmount;

                if (approvedAmount <= 0m)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "The submission has no valid approved budget ceiling."
                    });
                }

                if (totalAllocated <= 0m)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = "Allocate a positive budget to at least one program."
                    });
                }

                if (totalAllocated > approvedAmount)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new
                    {
                        message = $"Total allocated budget {totalAllocated:N0} cannot exceed approved budget {approvedAmount:N0}.",
                        TotalAllocated = totalAllocated,
                        ApprovedAmount = approvedAmount,
                        ExceededAmount = totalAllocated - approvedAmount
                    });
                }

                decimal remainingAmount = approvedAmount - totalAllocated;

                // Delete children for THIS submission only.
                _db.Set<BudgetProgram>().RemoveRange(oldPrograms);

                // Flush deletes before inserting replacements.
                // The transaction will roll back these deletes if insertion fails.
                await _db.SaveChangesAsync();

                // Insert fresh children linked to the same parent.
                foreach (var revised in revisedPrograms)
                {
                    main.Programs.Add(revised);
                }

                // Existing parent is retained, including its ApprovedAmount.
                main.AllocatedAmount = totalAllocated;
                // Remaining amount is derived from ApprovedAmount - AllocatedAmount.
                // Status, ValidateBy, ValidateAt were set by ExecuteUpdateAsync.

                await _db.SaveChangesAsync();
                await AddBudgetProgramHistoryAsync(main, BudgetProgramStatus.Validated, CurrentUserId, now);
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    message = "Budget updated and validated successfully.",
                    BudgetProgramMainId = id,
                    Status = BudgetProgramStatus.Validated.ToString(),
                    ValidateBy = CurrentUserId,
                    ValidateAt = now,
                    ApprovedAmount = approvedAmount,
                    AllocatedAmount = totalAllocated,
                    RemainingAmount = remainingAmount
                });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();

                Console.WriteLine($"Validation failed: {ex}");

                return StatusCode(500, new
                {
                    message = "Budget validation failed. Changes were rolled back."
                });
            }
        }
    }


}