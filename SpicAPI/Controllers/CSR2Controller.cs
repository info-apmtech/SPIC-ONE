using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Core.DTOs;
using System.Security.Claims;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public partial class CSR2Controller : ControllerBase
    {
        // TEMPORARY TEST ONLY: set the DEBUG value to true after testing.
        private const bool RequireEventPhoto = true;
        private readonly AppDbContext _db;
        private readonly IWebHostEnvironment _env;
        public CSR2Controller(AppDbContext db, IWebHostEnvironment env) { _db = db; _env = env; }

        // CSR-2 records are visible to the Responsible Person and to the workflow
        // validator/approver roles for the corresponding CSR-1 scope.
        private async Task<IQueryable<CSR1>> VisibleApprovedCSR1Async1()
        {
            var query = _db.Set<CSR1>()
                .AsNoTracking()
                .Where(x =>
                    x.IsActive &&
                    x.Status == CSR1Status.Approved);

            if (User.IsInRole("Admin") ||
                User.IsInRole("SuperAdmin"))
            {
                return query;
            }

            var userId =
                User.FindFirstValue(ClaimTypes.NameIdentifier);

            if (string.IsNullOrWhiteSpace(userId))
                return query.Where(_ => false);

            // The CSR-1 Responsible Person must always be able to see/open the
            // corresponding CSR-2 so they can complete Tabs 1 & 2 and apply it.
            // Reviewer scope is OR-ed with this ownership rule; it never replaces it.
            var responsiblePredicate = query.Where(x =>
                (x.ResponsiblePersonId == userId || x.ResponsiblePerson2Id == userId));

            var loginScope = await _db.Set<Employeelogin>()
                .AsNoTracking()
                .Where(x =>
                    x.UserId == userId &&
                    x.IsActive)
                .Select(x => new
                {
                    x.StateId,
                    x.RegionId,
                    x.HeadquartersId
                })
                .FirstOrDefaultAsync();

            // A valid Responsible Person must not lose access only because their
            // Employeelogin scope values are incomplete.
            if (loginScope == null)
                return responsiblePredicate;

            // STATE workflow follows the CSR-1 applicant's organisation scope.
            // CSR-1 State flow: SMDO apply -> SMDO validate -> SMM approve.
            // SMD/SMDO are State workflow applicant/validator roles.
            if (User.IsInRole("SMD") ||
                User.IsInRole("SMDO"))
            {
                if (loginScope.StateId <= 0)
                    return responsiblePredicate;

                var stateId = loginScope.StateId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.StateId == stateId));
            }

            // State approval role: SMM must see approved CSR-1 records in the same State.
            if (User.IsInRole("SMM"))
            {
                if (loginScope.StateId <= 0)
                    return responsiblePredicate;

                var stateId = loginScope.StateId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.StateId == stateId));
            }

            // HQ workflow: MDO applies CSR-2, MO validates, RM/RMM approves.
            // Workflow visibility is Headquarters only.
            if (User.IsInRole("MDO") ||
                User.IsInRole("MO") ||
                User.IsInRole("RM") ||
                User.IsInRole("RMM"))
            {
                if (loginScope.HeadquartersId <= 0)
                    return responsiblePredicate;

                var hqId = loginScope.HeadquartersId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.HeadquartersId == hqId));
            }

            if (User.IsInRole("RMDO") ||
                User.IsInRole("MDADMIN") ||
                User.IsInRole("MDHOD"))
            {
                return query;
            }

            return responsiblePredicate;
        }

        private async Task<IQueryable<CSR1>> VisibleApprovedCSR1Async()
        {
            var query = _db.Set<CSR1>()
                .AsNoTracking()
                .Where(x =>
                    x.IsActive &&
                    x.Status == CSR1Status.Approved);

            // IMPORTANT:
            // Use the same effective roles used by CSR-2 workflow approval.
            // Employeelogin role is primary; JWT role is fallback.
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();

            // Admin / SuperAdmin can see all approved CSR-1 records.
            if (HasRole(effectiveRoles, "Admin", "SuperAdmin"))
                return query;

            var userId = CurrentUserId;

            if (string.IsNullOrWhiteSpace(userId))
                return query.Where(_ => false);

            // Responsible Person must always retain access to own CSR-1/CSR-2.
            var responsiblePredicate = query.Where(x =>
                (x.ResponsiblePersonId == userId || x.ResponsiblePerson2Id == userId));

            // ============================================================
            // GLOBAL MULTI-LEVEL CSR-2 APPROVERS
            // ============================================================
            // MDADMIN:
            // Validated -> Level1Approved happens before this role.
            // MDADMIN must be able to see Level1Approved records for Level 2.
            //
            // MDHOD / CSMDHOD:
            // Must be able to see Level2Approved records for final Level 3.
            //
            // They are global approvers, therefore do NOT restrict by
            // State / Region / Headquarters here.
            // ============================================================
            if (HasRole(
                effectiveRoles,
                "MDADMIN",
                "MDHOD",
                "CSMDHOD",
                "CSMD-HOD"))
            {
                return query;
            }

            // Other support/global role retained from existing logic.
            if (HasRole(effectiveRoles, "RMDO"))
                return query;

            var loginScope = await _db.Set<Employeelogin>()
                .AsNoTracking()
                .Where(x =>
                    x.UserId == userId &&
                    x.IsActive)
                .Select(x => new
                {
                    x.StateId,
                    x.RegionId,
                    x.HeadquartersId
                })
                .FirstOrDefaultAsync(HttpContext.RequestAborted);

            // Responsible Person should not lose own record because
            // Employeelogin scope data is incomplete.
            if (loginScope == null)
                return responsiblePredicate;

            // ============================================================
            // STATE WORKFLOW
            // SMD / SMDO -> State records
            // ============================================================
            if (HasRole(effectiveRoles, "SMD", "SMDO"))
            {
                if (loginScope.StateId <= 0)
                    return responsiblePredicate;

                var stateId = loginScope.StateId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.StateId == stateId));
            }

            // ============================================================
            // STATE APPROVER
            // SMM -> same State
            // ============================================================
            if (HasRole(effectiveRoles, "SMM"))
            {
                if (loginScope.StateId <= 0)
                    return responsiblePredicate;

                var stateId = loginScope.StateId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.StateId == stateId));
            }

            // ============================================================
            // HQ WORKFLOW
            // MDO -> MO -> RM/RMM
            // ============================================================
            if (HasRole(
                effectiveRoles,
                "MDO",
                "MO",
                "RM",
                "RMM"))
            {
                if (loginScope.HeadquartersId <= 0)
                    return responsiblePredicate;

                var headquartersId = loginScope.HeadquartersId;

                return query.Where(csr1 =>
                    csr1.ResponsiblePersonId == userId || csr1.ResponsiblePerson2Id == userId ||
                    _db.Set<Employeelogin>().Any(applicantLogin =>
                        applicantLogin.IsActive &&
                        applicantLogin.UserId == csr1.CreatedBy &&
                        applicantLogin.HeadquartersId == headquartersId));
            }

            return responsiblePredicate;
        }

        [HttpGet("assigned-programs")]
        public async Task<IActionResult> GetAssignedPrograms()
        {
            var visibleCsr1 = await VisibleApprovedCSR1Async();

            var records = await visibleCsr1
                .OrderByDescending(x => x.Id)
                .Select(x => new
                {
                    CSR1Id = x.Id,
                    x.ProgramId,
                    x.BudgetProgramId,
                    x.ProgramMonth,
                    x.ProgramYear,
                    x.NumberOfPrograms,
                    ApprovedBudget = x.Budget,
                    SanctionNumber = x.SanctionNo,
                    ProgramDate = x.CSR1Date,
                    x.LocationId,
                    x.HeadquarterId,
                    x.ResponsiblePersonId,
                    x.ResponsiblePerson2Id,
                    CSR1Status = x.Status
                }).ToListAsync();
            var ids = records.Select(x => x.ProgramId).Distinct().ToList();
            var masters = await _db.Set<ProgramMaster>()
                .AsNoTracking().Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, ProgramName = x.Name, ProgramType = x.ProgramType.Name })
                .ToDictionaryAsync(x => x.Id);
            return Ok(records.Select(x =>
            {
                masters.TryGetValue(x.ProgramId, out var master);
                return new
                {
                    x.CSR1Id,
                    x.ProgramId,
                    x.BudgetProgramId,
                    x.ProgramMonth,
                    x.ProgramYear,
                    x.NumberOfPrograms,
                    x.ApprovedBudget,
                    x.SanctionNumber,
                    x.ProgramDate,
                    x.LocationId,
                    x.HeadquarterId,
                    x.ResponsiblePersonId,
                    x.ResponsiblePerson2Id,
                    CSR1Status = x.CSR1Status.ToString(),
                    ProgramName = master?.ProgramName ?? "",
                    ProgramType = master?.ProgramType ?? ""
                };
            }));
        }

        [HttpGet("assigned-programs/{csr1Id:int}")]
        public async Task<IActionResult> GetProgramDetails(int csr1Id)
        {
            var visibleCsr1 = await VisibleApprovedCSR1Async();
            var csr1 = await visibleCsr1.FirstOrDefaultAsync(x => x.Id == csr1Id);
            if (csr1 == null) return NotFound(new { message = "Approved CSR1 record not found." });
            var master = await _db.Set<ProgramMaster>().AsNoTracking()
                .Where(x => x.Id == csr1.ProgramId)
                .Select(x => new { ProgramName = x.Name, ProgramType = x.ProgramType.Name })
                .FirstOrDefaultAsync();
            var focus1 = await _db.Set<CSR1Products1>().AsNoTracking()
                .Where(x => x.CSR1Id == csr1Id && x.IsActive)
                .Select(x => new { x.CropId, x.ProductId }).ToListAsync();
            var focus2 = await _db.Set<CSR1Products2>().AsNoTracking()
                .Where(x => x.CSR1Id == csr1Id && x.IsActive)
                .Select(x => new { x.CropId, x.ProductId }).ToListAsync();
            var focus3 = await _db.Set<CSR1Products3>().AsNoTracking()
                .Where(x => x.CSR1Id == csr1Id && x.IsActive)
                .Select(x => new { x.CropId, x.ProductId }).ToListAsync();
            // Show every active expense master in CSR-2.
            // If CSR-1 has a matching CSR1Expenses row, use its amount; otherwise planned amount = 0.
            var plannedExpenses = await _db.Set<ExpenseInformation>()
                .AsNoTracking()
                .Where(masterExpense => masterExpense.IsActive)
                .OrderBy(masterExpense => masterExpense.Id)
                .Select(masterExpense => new
                {
                    ExpenseId = masterExpense.Id,
                    ExpenseName = masterExpense.Name,
                    ExpenseAmount = _db.Set<CSR1Expenses>()
                        .Where(e =>
                            e.CSR1Id == csr1Id &&
                            e.IsActive &&
                            e.ExpenseId == masterExpense.Id)
                        .Sum(e => (decimal?)e.ExpenseAmount) ?? 0m
                })
                .ToListAsync();

            return Ok(new
            {
                CSR1Id = csr1.Id,
                csr1.ProgramId,
                ProgramName = master?.ProgramName ?? "",
                ProgramType = master?.ProgramType ?? "",
                csr1.BudgetProgramId,
                csr1.ProgramMonth,
                csr1.ProgramYear,
                csr1.NumberOfPrograms,
                csr1.Budget,
                csr1.SanctionNo,
                csr1.CSR1Date,
                csr1.HeadquarterId,
                csr1.LocationId,
                csr1.ResponsiblePersonId,
                csr1.ResponsiblePerson2Id,
                Status = csr1.Status.ToString(),
                Expenses = plannedExpenses,
                Focus1 = focus1,
                Focus2 = focus2,
                Focus3 = focus3
            });
        }

        [HttpGet("participant-mobile-search")]
        public async Task<IActionResult> SearchParticipantMobile([FromQuery] string? term)
        {
            var search = new string((term ?? string.Empty)
                .Where(char.IsDigit)
                .Take(15)
                .ToArray());

            if (search.Length < 3)
                return Ok(new List<ParticipantMobileLookupResult>());

            var farmers = await _db.Set<SasFarmer>()
                .AsNoTracking()
                .Where(x => !x.IsDeleted &&
                            x.Mobile != null &&
                            x.Mobile.Contains(search))
                .OrderBy(x => x.Mobile)
                .Take(20)
                .Select(x => new ParticipantMobileLookupResult
                {
                    SourceId = x.Id,
                    Mobile = x.Mobile,
                    Name = x.Name ?? string.Empty,
                    Role = "Farmer",
                    Source = "SasFarmers"
                })
                .ToListAsync(HttpContext.RequestAborted);

            var dealerRows = await _db.Set<DealerRegistration>()
                .AsNoTracking()
                .Where(x =>
                    (x.OfficialContactNumber != null &&
                     x.OfficialContactNumber.Contains(search)) ||
                    (x.AlternativeNumber != null &&
                     x.AlternativeNumber.Contains(search)))
                .OrderBy(x => x.FirmName)
                .Take(30)
                .Select(x => new
                {
                    x.Id,
                    x.FirmName,
                    x.OfficialContactNumber,
                    x.AlternativeNumber
                })
                .ToListAsync(HttpContext.RequestAborted);

            var dealers = dealerRows
                .SelectMany(x => new[]
                {
                    new ParticipantMobileLookupResult
                    {
                        SourceId = x.Id,
                        Mobile = x.OfficialContactNumber ?? string.Empty,
                        Name = x.FirmName ?? string.Empty,
                        Role = "Dealer",
                        Source = "DealerRegistrations"
                    },
                    new ParticipantMobileLookupResult
                    {
                        SourceId = x.Id,
                        Mobile = x.AlternativeNumber ?? string.Empty,
                        Name = x.FirmName ?? string.Empty,
                        Role = "Dealer",
                        Source = "DealerRegistrations"
                    }
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.Mobile) &&
                            x.Mobile.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var result = farmers
                .Concat(dealers)
                .GroupBy(x => new
                {
                    x.SourceId,
                    Mobile = x.Mobile.Trim(),
                    x.Role
                })
                .Select(g => g.First())
                .OrderBy(x => x.Mobile.StartsWith(search, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(x => x.Mobile)
                .ThenBy(x => x.Role)
                .Take(20)
                .ToList();

            return Ok(result);
        }

        [HttpGet("all")]
        public async Task<IActionResult> All()
        {
            var people = await _db.Set<EmployeeInformation>()
                .AsNoTracking()
                .Select(e => new
                {
                    e.Id,
                    e.Name,
                    e.OfficialPhoneNumber,
                    e.PersonalPhoneNumber
                })
                .ToListAsync();

            // Get Employeelogin + UserName from Users table
            var logins = await (
                from login in _db.Set<Employeelogin>().AsNoTracking()
                join user in _db.Users.AsNoTracking()
                    on login.UserId equals user.Id
                where login.IsActive
                select new
                {
                    login.EmployeeInformationID,
                    login.UserId,
                    user.UserName,
                    login.Role
                }
            ).ToListAsync();

            var loginByEmployee = logins
                .GroupBy(x => x.EmployeeInformationID)
                .ToDictionary(
                    g => g.Key,
                    g => new
                    {
                        UserId = g
                            .Select(x => x.UserId)
                            .FirstOrDefault(x =>
                                !string.IsNullOrWhiteSpace(x)),

                        UserName = g
                            .Select(x => x.UserName)
                            .FirstOrDefault(x =>
                                !string.IsNullOrWhiteSpace(x)),

                        Roles = g
                            .Select(x => x.Role.ToString())
                            .Distinct()
                            .OrderBy(role => role)
                            .ToList()
                    });

            var result = people
                .Select(e =>
                {
                    loginByEmployee.TryGetValue(
                        e.Id,
                        out var login);

                    return new
                    {
                        e.Id,
                        e.Name,
                        e.OfficialPhoneNumber,
                        e.PersonalPhoneNumber,

                        // Employeelogins.UserId
                        UserId = login?.UserId,

                        // Users.UserName
                        UserName = login?.UserName ?? "",

                        Roles = login?.Roles
                            ?? new List<string>()
                    };
                })
                .OrderBy(e => e.Name)
                .ToList();

            return Ok(result);
        }

        // CSR-2 persistence endpoints (merged from previous package)
        // Expense categories are dynamic and are validated against CSR1Expenses/ExpenseInformations.
        private string Actor => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name ?? "unknown";
        private string CurrentUserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        private string UploadRoot => Path.Combine(_env.ContentRootPath, "App_Data", "csr2-private");

        // CSR-2 workflow permissions use the active employee login role first.
        // JWT/AppUsers role is retained only as a compatibility fallback.
        private async Task<HashSet<string>> GetEffectiveCSR2RolesAsync()
        {
            var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(CurrentUserId))
            {
                var employeeRoles = await _db.Set<Employeelogin>()
                    .AsNoTracking()
                    .Where(x => x.IsActive && x.UserId == CurrentUserId)
                    .Select(x => x.Role.ToString())
                    .Distinct()
                    .ToListAsync(HttpContext.RequestAborted);

                foreach (var role in employeeRoles)
                    if (!string.IsNullOrWhiteSpace(role))
                        roles.Add(role);
            }

            foreach (var claim in User.FindAll(ClaimTypes.Role))
                if (!string.IsNullOrWhiteSpace(claim.Value))
                    roles.Add(claim.Value);

            return roles;
        }

        private static bool HasRole(IReadOnlySet<string> effectiveRoles, params string[] roles) =>
            roles.Any(effectiveRoles.Contains);

        private bool IsResponsiblePerson(CSR1 csr1) =>
            !string.IsNullOrWhiteSpace(CurrentUserId) &&
            (string.Equals(csr1.ResponsiblePersonId, CurrentUserId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(csr1.ResponsiblePerson2Id, CurrentUserId, StringComparison.OrdinalIgnoreCase));

        private async Task<string> ResolveCSR2ScopeAsync(CSR1 csr1)
        {
            // Resolve workflow scope from the CSR-1 applicant's Employeelogin role.
            // Do not infer State/HQ from HeadquarterId because State CSR-1 records
            // may also carry a HeadquarterId.
            if (!string.IsNullOrWhiteSpace(csr1.CreatedBy))
            {
                var creatorRoles = await _db.Set<Employeelogin>()
                    .AsNoTracking()
                    .Where(x => x.UserId == csr1.CreatedBy)
                    .Select(x => x.Role.ToString())
                    .Distinct()
                    .ToListAsync(HttpContext.RequestAborted);

                if (creatorRoles.Any(role =>
                        string.Equals(role, "SMD", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "SMDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "SMM", StringComparison.OrdinalIgnoreCase)))
                {
                    return "State";
                }

                if (creatorRoles.Any(role =>
                        string.Equals(role, "MDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "JMDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "RMDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "MO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "RM", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "RMM", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "RMD", StringComparison.OrdinalIgnoreCase)))
                {
                    return "HQ";
                }
            }

            // If a historical CSR-1 creator no longer has an Employeelogin row,
            // infer the workflow family from the current authorized workflow role.
            // This avoids misclassifying State CSR-1 records merely because they also
            // contain a HeadquarterId.
            var currentRoles = await GetEffectiveCSR2RolesAsync();
            if (HasRole(currentRoles, "SMD", "SMDO", "SMM"))
                return "State";
            if (HasRole(currentRoles, "MDO", "JMDO", "RMDO", "MO", "RM", "RMM", "RMD"))
                return "HQ";

            // Legacy last-resort fallback for roles with no State/HQ identity
            // (for example MDADMIN/MDHOD). Normal workflow reviewers should have
            // been resolved above from the CSR-1 creator role.
            return csr1.HeadquarterId > 0 ? "HQ" : "State";
        }

        private async Task<int> GetCSR2CutoffDayAsync()
        {
            return await _db.Set<CSRExceedingDaySetting>()
                .AsNoTracking()
                .Where(x => x.IsActive)
                .OrderByDescending(x => x.Id)
                .Select(x => (int?)x.CSR2Day)
                .FirstOrDefaultAsync(HttpContext.RequestAborted) ?? 0;
        }

        private async Task<bool> RequiresCSR2MultiLevelApprovalAsync(CSR2? report = null)
        {
            var cutoffDay = await GetCSR2CutoffDayAsync();
            if (cutoffDay <= 0)
                return false;

            // CSR2Day ONLY selects the workflow type.
            // It does not grant/revoke role permissions.
            //
            // Draft/not-yet-created CSR-2 has no submission date yet.
            // Multi-level is selected only after Submit stamps SubmittedAt.
            if (report == null || report.Status == CSR2Status.Draft)
                return false;

            // Once submitted, permanently use the actual submission date.
            // If an old/incomplete row has no SubmittedAt, keep it in the normal workflow
            // instead of incorrectly switching it based on today's date.
            if (!report.SubmittedAt.HasValue)
                return false;

            return report.SubmittedAt.Value.Day > cutoffDay;
        }

        [HttpGet("workflow-mode/{csr1Id:int}")]
        public async Task<IActionResult> GetWorkflowMode(int csr1Id)
        {
            var csr1 = await ApprovedCsr1Async(csr1Id);
            if (csr1 == null)
                return NotFound("Approved CSR1 not available or access denied.");

            var report = await _db.Set<CSR2>()
                .AsNoTracking()
                .Where(x => x.CSR1Id == csr1Id)
                .Select(x => new CSR2
                {
                    Id = x.Id,
                    CSR1Id = x.CSR1Id,
                    SubmittedAt = x.SubmittedAt,
                    Status = x.Status
                })
                .FirstOrDefaultAsync(HttpContext.RequestAborted);

            var cutoffDay = await GetCSR2CutoffDayAsync();
            var referenceDay = report?.SubmittedAt?.Day ?? DateTime.Now.Day;
            var requiresMultiLevelApproval = await RequiresCSR2MultiLevelApprovalAsync(report);
            var scope = await ResolveCSR2ScopeAsync(csr1);
            var isState = string.Equals(scope, "State", StringComparison.OrdinalIgnoreCase);
            var isHq = string.Equals(scope, "HQ", StringComparison.OrdinalIgnoreCase);
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();

            var canApply = report == null || report.Status == CSR2Status.Draft
                ? await CanCreateCSR2DraftAsync(csr1)
                : false;

            // Validation is mandatory in BOTH normal and exceeded-date workflows.
            // The approved CSR-1 visibility check above already enforces record access.
            // For the Submitted review stage, use the validator role as the final action
            // authority so legacy/incomplete scope metadata cannot hide a valid action.
            var canValidate = report?.Status == CSR2Status.Submitted &&
                              (HasRole(effectiveRoles, "SMD", "SMDO") ||
                               (isHq && HasRole(effectiveRoles, "MO")));

            var canApprove = false;
            var actionLabel = string.Empty;
            var isResponsiblePerson = IsResponsiblePerson(csr1);

            if (report != null && !isResponsiblePerson)
            {
                if (requiresMultiLevelApproval)
                {
                    // Exceeded-date workflow still validates first.
                    // Level 1 approval starts only after Status becomes Validated.
                    if (report.Status == CSR2Status.Validated)
                    {
                        canApprove = isState
                            ? HasRole(effectiveRoles, "SMM")
                            : isHq && HasRole(effectiveRoles, "RMM");
                        if (canApprove) actionLabel = "Approve Level 1";
                    }
                    else if (report.Status == CSR2Status.Level1Approved)
                    {
                        canApprove = HasRole(effectiveRoles, "MDADMIN");
                        if (canApprove) actionLabel = "Approve Level 2";
                    }
                    else if (report.Status == CSR2Status.Level2Approved)
                    {
                        canApprove = HasRole(effectiveRoles, "CSMDHOD", "CSMD-HOD", "MDHOD");
                        if (canApprove) actionLabel = "Approve Level 3";
                    }
                }
                else if (report.Status == CSR2Status.Validated)
                {
                    canApprove = isState
                        ? HasRole(effectiveRoles, "SMM")
                        : isHq && HasRole(effectiveRoles, "RM");
                    if (canApprove) actionLabel = "Approve CSR-2";
                }
            }

            if (canValidate)
                actionLabel = "Validate CSR-2";
            else if (canApply)
                actionLabel = "Apply CSR-2";

            return Ok(new
            {
                CSR2Day = cutoffDay,
                ReferenceDay = referenceDay,
                RequiresMultiLevelApproval = requiresMultiLevelApproval,
                Scope = scope,
                Status = report?.Status.ToString() ?? CSR2Status.Draft.ToString(),
                CanApply = canApply,
                CanValidate = canValidate,
                CanApprove = canApprove,
                ActionLabel = actionLabel
            });
        }

        private async Task<bool> CanCreateCSR2DraftAsync(CSR1 csr1)
        {
            // Responsible Person can apply in both normal and exceeded-date flows.
            if (IsResponsiblePerson(csr1))
                return true;

            var scope = await ResolveCSR2ScopeAsync(csr1);
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();
            var cutoffDay = await GetCSR2CutoffDayAsync();
            var isExceededDate = cutoffDay > 0 && DateTime.Now.Day > cutoffDay;

            // Normal flow:
            // State -> SMD/SMDO apply
            // HQ    -> MDO apply
            if (!isExceededDate)
            {
                if (string.Equals(scope, "State", StringComparison.OrdinalIgnoreCase))
                    return HasRole(effectiveRoles, "SMD", "SMDO");

                if (string.Equals(scope, "HQ", StringComparison.OrdinalIgnoreCase))
                    return HasRole(effectiveRoles, "MDO");

                return false;
            }

            // Exceeded-date flow: MO, SMD/SMDO and RMDO may apply
            // (subject to the existing CSR-1 visibility/scope authorization).
            return HasRole(effectiveRoles, "MO", "SMD", "SMDO", "RMDO");
        }

        private async Task<bool> IsTwoTabDraftAssigneeAsync(CSR1 csr1, CSR2? report)
        {
            if (!IsResponsiblePerson(csr1) || (report != null && report.Status != CSR2Status.Draft))
                return false;
            // Existing UI grants the SMDO exception; all other draft assignees use Tabs 1 & 2.
            return !HasRole(await GetEffectiveCSR2RolesAsync(), "SMDO");
        }

        private async Task<bool> CanEditCSR2Async(CSR1 csr1, CSR2 report)
        {
            // Draft behavior remains unchanged.
            if (report.Status == CSR2Status.Draft)
                return await CanCreateCSR2DraftAsync(csr1);

            // Final approved records are always read-only.
            if (report.Status == CSR2Status.Approved)
                return false;

            var effectiveRoles = await GetEffectiveCSR2RolesAsync();
            var scope = await ResolveCSR2ScopeAsync(csr1);
            var isState = string.Equals(scope, "State", StringComparison.OrdinalIgnoreCase);
            var isHq = string.Equals(scope, "HQ", StringComparison.OrdinalIgnoreCase);

            // Validation stage: same behavior as existing working validation flow.
            if (report.Status == CSR2Status.Submitted)
            {
                if (HasRole(effectiveRoles, "SMD", "SMDO"))
                    return true;

                return isHq && HasRole(effectiveRoles, "MO");
            }

            var requiresMultiLevel = await RequiresCSR2MultiLevelApprovalAsync(report);

            // Normal approval: Validated -> Approved.
            if (!requiresMultiLevel && report.Status == CSR2Status.Validated)
            {
                return isState
                    ? HasRole(effectiveRoles, "SMM")
                    : isHq && HasRole(effectiveRoles, "RM");
            }

            if (!requiresMultiLevel)
                return false;

            // Multi-level approval: allow full edit only to the CURRENT approver.
            if (report.Status == CSR2Status.Validated)
            {
                return isState
                    ? HasRole(effectiveRoles, "SMM")
                    : isHq && HasRole(effectiveRoles, "RMM");
            }

            if (report.Status == CSR2Status.Level1Approved)
                return HasRole(effectiveRoles, "MDADMIN");

            if (report.Status == CSR2Status.Level2Approved)
                return HasRole(effectiveRoles, "CSMDHOD", "CSMD-HOD", "MDHOD");

            return false;
        }

        // IMPORTANT: Replace this with the SAME scope/claims authorization policy as your
        // CSR1 details endpoint. Being logged in alone MUST NOT grant access to every CSR1.
        private async Task<CSR1?> ApprovedCsr1Async(int csr1Id)
        {
            var visibleCsr1 = await VisibleApprovedCSR1Async();
            return await visibleCsr1.FirstOrDefaultAsync(x => x.Id == csr1Id);
        }

        private static CSR2FocusGroupDto ToFocusGroupDto(CSR2Products1? source) => new()
        {
            CropId = source?.CropId ?? Array.Empty<int>(),
            ProductId = source?.ProductId ?? Array.Empty<int>()
        };

        private static CSR2FocusGroupDto ToFocusGroupDto(CSR2Products2? source) => new()
        {
            CropId = source?.CropId ?? Array.Empty<int>(),
            ProductId = source?.ProductId ?? Array.Empty<int>()
        };

        private static CSR2FocusGroupDto ToFocusGroupDto(CSR2Products3? source) => new()
        {
            CropId = source?.CropId ?? Array.Empty<int>(),
            ProductId = source?.ProductId ?? Array.Empty<int>()
        };

        private static (int[] Crops, int[] Products) NormalizeFocusGroup(CSR2FocusGroupDto? source)
        {
            var crops = (source?.CropId ?? Array.Empty<int>())
                .Where(x => x > 0)
                .Distinct()
                .Take(3)
                .ToArray();

            var products = (source?.ProductId ?? Array.Empty<int>())
                .Where(x => x > 0)
                .Distinct()
                .Take(3)
                .ToArray();

            return (crops, products);
        }

        [HttpGet("by-csr1/{csr1Id:int}")]
        public async Task<IActionResult> GetByCsr1(int csr1Id)
        {
            if (await ApprovedCsr1Async(csr1Id) == null)
                return NotFound("Approved CSR1 not available or access denied.");

            var report = await _db.Set<CSR2>()
                .AsNoTracking()
                .Include(x => x.Participants)
                .Include(x => x.Employees)
                .Include(x => x.Media)
                .Include(x => x.Products1)
                .Include(x => x.Products2)
                .Include(x => x.Products3)
                .Include(x => x.Expenses)
                    .ThenInclude(x => x.Proofs)
                .AsSplitQuery()
                .FirstOrDefaultAsync(
                    x => x.CSR1Id == csr1Id,
                    HttpContext.RequestAborted);

            if (report == null)
                return NotFound();


            // =========================================================
            // PARTICIPANT DISPLAY DETAILS
            // =========================================================

            var participantDtos = new List<CSR2ParticipantDto>();

            foreach (var participant in report.Participants)
            {
                // For manually entered Other participants, Name and PhoneNumber are
                // stored directly in CSR2Participants. Farmer/Dealer continue to
                // resolve display details from their existing master tables.
                string? name = string.Equals(participant.Role, "Other", StringComparison.OrdinalIgnoreCase)
                    ? participant.Name
                    : null;
                string? phone = string.Equals(participant.Role, "Other", StringComparison.OrdinalIgnoreCase)
                    ? participant.PhoneNumber
                    : null;

                if (participant.ParticipantSourceId.HasValue)
                {
                    if (string.Equals(
                            participant.ParticipantSource,
                            "SasFarmers",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        var farmer = await _db.Set<SasFarmer>()
                            .AsNoTracking()
                            .Where(x =>
                                x.Id == participant.ParticipantSourceId.Value &&
                                !x.IsDeleted)
                            .Select(x => new
                            {
                                Name = x.Name,
                                Phone = x.Mobile
                            })
                            .FirstOrDefaultAsync();

                        name = farmer?.Name;
                        phone = farmer?.Phone;
                    }
                    else if (string.Equals(
                                 participant.ParticipantSource,
                                 "DealerRegistrations",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        var dealer = await _db.Set<DealerRegistration>()
                            .AsNoTracking()
                            .Where(x =>
                                x.Id == participant.ParticipantSourceId.Value)
                            .Select(x => new
                            {
                                Name = x.FirmName,
                                Phone = x.OfficialContactNumber
                            })
                            .FirstOrDefaultAsync();

                        name = dealer?.Name;
                        phone = dealer?.Phone;
                    }
                }

                participantDtos.Add(new CSR2ParticipantDto
                {
                    ParticipantSourceId =
                        participant.ParticipantSourceId,

                    ParticipantSource =
                        participant.ParticipantSource,

                    Role =
                        participant.Role,

                    Name =
                        name,

                    PhoneNumber =
                        phone
                });
            }


            // =========================================================
            // EMPLOYEE DISPLAY DETAILS
            // =========================================================

            var employeeDtos = new List<CSR2EmployeeDto>();

            foreach (var item in report.Employees)
            {
                var employeeDetails = await (
                    from login in _db.Set<Employeelogin>().AsNoTracking()

                    join employee in _db.Set<EmployeeInformation>().AsNoTracking()
                        on login.EmployeeInformationID equals employee.Id

                    where login.UserId == item.EmployeeInformationId

                    select new
                    {
                        employee.Name,

                        PhoneNumber =
                            employee.OfficialPhoneNumber
                            ?? employee.PersonalPhoneNumber
                    }
                ).FirstOrDefaultAsync();

                employeeDtos.Add(new CSR2EmployeeDto
                {
                    EmployeeInformationId =
                        item.EmployeeInformationId,

                    RoleName =
                        item.RoleName,

                    EmployeeName =
                        employeeDetails?.Name,

                    PhoneNumber =
                        employeeDetails?.PhoneNumber
                });
            }


            // =========================================================
            // EXPENSE MASTER NAMES
            // =========================================================

            var expenseInformationIds = report.Expenses
                .Select(x => x.ExpenseInformationId)
                .Distinct()
                .ToList();

            var expenseNames = await _db.Set<ExpenseInformation>()
                .AsNoTracking()
                .Where(x => expenseInformationIds.Contains(x.Id))
                .ToDictionaryAsync(
                    x => x.Id,
                    x => x.Name);


            // =========================================================
            // RESPONSE
            // =========================================================

            return Ok(new CSR2DetailsDto
            {
                Id = report.Id,

                CSR1Id = report.CSR1Id,

                Status = report.Status.ToString(),

                ActualEventDate =
                    report.ActualEventDate,

                IsMultiDayEvent =
                    report.IsMultiDayEvent,

                EventEndDate =
                    report.EventEndDate,

                StartTime =
                    report.StartTime,

                EndTime =
                    report.EndTime,

                EventCoordinatorEmployeeId =
                    report.EventCoordinatorEmployeeId,

                ActualLocation =
                    report.ActualLocation,

                ExpectedParticipantsCount =
                    report.ExpectedParticipantsCount,

                Remarks =
                    report.Remarks,


                Participants =
                    participantDtos,


                Employees =
                    employeeDtos,


                Products1 = ToFocusGroupDto(report.Products1.FirstOrDefault()),
                Products2 = ToFocusGroupDto(report.Products2.FirstOrDefault()),
                Products3 = ToFocusGroupDto(report.Products3.FirstOrDefault()),


                Expenses =
                    report.Expenses
                        .OrderBy(x => x.ExpenseInformationId)
                        .ThenBy(x => x.Id)
                        .Select(x => new CSR2ExpenseDto
                        {
                            Id = x.Id,

                            ExpenseInformationId =
                                x.ExpenseInformationId,

                            ExpenseName =
                                expenseNames.TryGetValue(
                                    x.ExpenseInformationId,
                                    out var expenseName)
                                        ? expenseName
                                        : "",

                            ActualAmount =
                                x.ActualAmount,

                            ExpenseDate =
                                x.ExpenseDate,

                            BillNo =
                                x.BillNo,

                            Proofs =
                                x.Proofs
                                    .OrderBy(p => p.Id)
                                    .Select(p => new CSR2ExpenseProofDto
                                    {
                                        Id = p.Id,

                                        OriginalFileName =
                                            p.OriginalFileName
                                    })
                                    .ToList()
                        })
                        .ToList(),


                Media =
                    report.Media
                        .Select(x => new CSR2MediaDto
                        {
                            Id = x.Id,

                            MediaType =
                                x.MediaType,

                            OriginalFileName =
                                x.OriginalFileName,

                            Caption =
                                x.Caption,

                            FileSizeBytes =
                                x.FileSizeBytes
                        })
                        .ToList()
            });
        }

        [HttpPost("save-draft")]
        public async Task<IActionResult> SaveDraft([FromBody] CSR2SaveDto dto)
        {
            var csr1 = await ApprovedCsr1Async(dto.CSR1Id);
            if (csr1 == null)
                return NotFound("Approved CSR1 not available or access denied.");

            // 2026-11-30: multi-day events use a date range (ActualEventDate=From, EventEndDate=To)
            // instead of a single day's Start/End Time - the time fields are optional (and ignored
            // below) for a multi-day draft, same as every other optional draft field.
            if (dto.IsMultiDayEvent)
            {
                if (dto.EventEndDate.HasValue && dto.ActualEventDate.HasValue && dto.EventEndDate.Value.Date <= dto.ActualEventDate.Value.Date)
                    return BadRequest("Event End Date must be later than Actual Event Date.");
            }
            else if (dto.EndTime.HasValue && dto.StartTime.HasValue && dto.EndTime <= dto.StartTime)
            {
                return BadRequest("Event end time must be later than start time.");
            }

            if (string.IsNullOrWhiteSpace(dto.EventCoordinatorEmployeeId))
                return BadRequest("Event Coordinator is required.");

            if (dto.ExpectedParticipantsCount < 0)
                return BadRequest("Invalid participant count.");

            if (dto.Expenses.Any(x => x.ActualAmount < 0))
                return BadRequest("Expense amount cannot be negative.");

            // CSR-2 focus groups mirror CSR-1: Products1, Products2 and Products3.
            var focus1 = NormalizeFocusGroup(dto.Products1);
            var focus2 = NormalizeFocusGroup(dto.Products2);
            var focus3 = NormalizeFocusGroup(dto.Products3);

            if (focus1.Crops.Length == 0 || focus1.Products.Length == 0)
                return BadRequest("Focus Group 1 requires at least one crop and one product.");

            if (focus1.Crops.Length > 3 || focus1.Products.Length > 3 ||
                focus2.Crops.Length > 3 || focus2.Products.Length > 3 ||
                focus3.Crops.Length > 3 || focus3.Products.Length > 3)
            {
                return BadRequest("Maximum 3 crops and 3 products are allowed in each focus group.");
            }

            if ((focus2.Crops.Length > 0 && focus2.Products.Length == 0) ||
                (focus2.Crops.Length == 0 && focus2.Products.Length > 0))
            {
                return BadRequest("Focus Group 2 must contain both crop and product selections.");
            }

            if ((focus3.Crops.Length > 0 && focus3.Products.Length == 0) ||
                (focus3.Crops.Length == 0 && focus3.Products.Length > 0))
            {
                return BadRequest("Focus Group 3 must contain both crop and product selections.");
            }

            // Expenses are driven dynamically by ExpenseInformations.
            // Duplicate ExpenseInformationId values are intentionally allowed because
            // one expense category can contain multiple bill/expense rows.
            var activeExpenseIds = await _db.Set<ExpenseInformation>()
                .AsNoTracking()
                .Where(x => x.IsActive)
                .Select(x => x.Id)
                .ToListAsync(HttpContext.RequestAborted);

            if (dto.Expenses
                .Where(x => x.ActualAmount.HasValue && x.ActualAmount.Value > 0)
                .Any(x =>
                    x.ExpenseInformationId <= 0 ||
                    !activeExpenseIds.Contains(x.ExpenseInformationId)))
            {
                return BadRequest("Invalid expense. Expense must come from active ExpenseInformations.");
            }

            if (dto.Participants.Any(x => string.IsNullOrWhiteSpace(x.Role)))
                return BadRequest("Participant role is required.");

            if (dto.Participants.Any(x =>
                    !string.IsNullOrWhiteSpace(x.ParticipantSource) &&
                    !string.Equals(x.ParticipantSource, "Other", StringComparison.OrdinalIgnoreCase) &&
                    (!x.ParticipantSourceId.HasValue || x.ParticipantSourceId.Value <= 0)))
            {
                return BadRequest("Participant master ID is required.");
            }

            if (dto.Employees.Any(x =>
                    string.IsNullOrWhiteSpace(x.EmployeeInformationId) ||
                    string.IsNullOrWhiteSpace(x.RoleName)))
            {
                return BadRequest("Required employee information is missing.");
            }

            var report = await _db.Set<CSR2>()
                .Include(x => x.Participants)
                .Include(x => x.Employees)
                .Include(x => x.Expenses)
                    .ThenInclude(x => x.Proofs)
                .Include(x => x.Products1)
                .Include(x => x.Products2)
                .Include(x => x.Products3)
                .AsSplitQuery()
                .FirstOrDefaultAsync(x => x.CSR1Id == dto.CSR1Id, HttpContext.RequestAborted);

            if (report != null && dto.Id.HasValue && dto.Id.Value != report.Id)
                return Conflict("Report ID mismatch.");

            if (report == null && !await CanCreateCSR2DraftAsync(csr1))
                return StatusCode(StatusCodes.Status403Forbidden, "You are not allowed to create this CSR-2 draft.");

            if (report != null)
            {
                var canEdit = await CanEditCSR2Async(csr1, report);

                if (!canEdit)
                {
                    var scope = await ResolveCSR2ScopeAsync(csr1);
                    var roles = await GetEffectiveCSR2RolesAsync();

                    return StatusCode(
                        StatusCodes.Status403Forbidden,
                        $"CSR-2 edit denied. " +
                        $"CSR2Id={report.Id}; " +
                        $"CSR1Id={report.CSR1Id}; " +
                        $"Status={report.Status}; " +
                        $"Scope={scope}; " +
                        $"Roles=[{string.Join(",", roles)}]; " +
                        $"UserId={CurrentUserId}");
                }
            }

            await using var tx = await _db.Database.BeginTransactionAsync(HttpContext.RequestAborted);
            try
            {
                if (report == null)
                {
                    report = new CSR2
                    {
                        CSR1Id = dto.CSR1Id,
                        CreatedBy = Actor,
                        CreatedAt = DateTime.UtcNow,
                        Status = CSR2Status.Draft
                    };

                    _db.Set<CSR2>().Add(report);
                    // Generate CSR2.Id before child rows/proof uploads are created.
                    await _db.SaveChangesAsync(HttpContext.RequestAborted);
                }

                report.ActualEventDate = dto.ActualEventDate ?? csr1.CSR1Date;
                report.IsMultiDayEvent = dto.IsMultiDayEvent;
                // Server-side source of truth for which fields apply to which mode - never trust a
                // stale time/end-date value the client happened to still be holding after a mode
                // switch (e.g. End Date left over from a prior multi-day edit, now unchecked).
                report.EventEndDate = dto.IsMultiDayEvent ? dto.EventEndDate : null;
                report.StartTime = dto.IsMultiDayEvent ? null : dto.StartTime;
                report.EndTime = dto.IsMultiDayEvent ? null : dto.EndTime;
                report.EventCoordinatorEmployeeId = string.IsNullOrWhiteSpace(dto.EventCoordinatorEmployeeId)
                    ? null
                    : dto.EventCoordinatorEmployeeId.Trim();
                report.ActualLocation = string.IsNullOrWhiteSpace(dto.ActualLocation)
                    ? null
                    : dto.ActualLocation.Trim();
                report.ExpectedParticipantsCount = dto.ExpectedParticipantsCount;
                report.Remarks = string.IsNullOrWhiteSpace(dto.Remarks) ? null : dto.Remarks.Trim();
                report.UpdatedAt = DateTime.UtcNow;
                report.UpdatedBy = Actor;

                // Farmer / Dealer participants keep their master linkage and their
                // display Name / Phone are resolved from the source master.
                // Manual/Other participants persist Name + PhoneNumber directly.
                //
                // IMPORTANT: Apply CSR-2 calls SaveDraft once more before Submit.
                // If that second UI payload omits manual Name/Phone, do not erase values
                // that were already saved in CSR2Participants during the earlier draft save.
                var existingManualParticipants = report.Participants
                    .Where(p =>
                        !p.ParticipantSourceId.HasValue ||
                        p.ParticipantSourceId.Value <= 0 ||
                        string.Equals(p.ParticipantSource, "Other", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Role, "Other", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p.Id)
                    .Select(p => new
                    {
                        Name = p.Name,
                        PhoneNumber = p.PhoneNumber
                    })
                    .ToList();

                if (report.Participants.Count > 0)
                    _db.Set<CSR2Participant>().RemoveRange(report.Participants);

                var manualParticipantIndex = 0;

                report.Participants = dto.Participants
                    .Select(x =>
                    {
                        var role = (x.Role ?? string.Empty).Trim();
                        var source = (x.ParticipantSource ?? string.Empty).Trim();

                        var isMasterParticipant =
                            x.ParticipantSourceId.HasValue &&
                            x.ParticipantSourceId.Value > 0 &&
                            (string.Equals(source, "SasFarmers", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(source, "DealerRegistrations", StringComparison.OrdinalIgnoreCase));

                        if (isMasterParticipant)
                        {
                            return new CSR2Participant
                            {
                                CSR2Id = report.Id,
                                ParticipantSourceId = x.ParticipantSourceId,
                                ParticipantSource = source,
                                Role = string.IsNullOrWhiteSpace(role) ? "Other" : role,
                                Name = null,
                                PhoneNumber = null,
                                CreatedAt = DateTime.UtcNow
                            };
                        }

                        var existingManual = manualParticipantIndex < existingManualParticipants.Count
                            ? existingManualParticipants[manualParticipantIndex]
                            : null;
                        manualParticipantIndex++;

                        var manualName = !string.IsNullOrWhiteSpace(x.Name)
                            ? x.Name.Trim()
                            : existingManual?.Name;

                        var manualPhone = !string.IsNullOrWhiteSpace(x.PhoneNumber)
                            ? x.PhoneNumber.Trim()
                            : existingManual?.PhoneNumber;

                        return new CSR2Participant
                        {
                            CSR2Id = report.Id,
                            ParticipantSourceId = null,
                            ParticipantSource = "Other",
                            Role = string.IsNullOrWhiteSpace(role) ? "Other" : role,
                            Name = string.IsNullOrWhiteSpace(manualName) ? null : manualName,
                            PhoneNumber = string.IsNullOrWhiteSpace(manualPhone) ? null : manualPhone,
                            CreatedAt = DateTime.UtcNow
                        };
                    })
                    .ToList();

                // Employee name/mobile are display-only and resolved from Employeelogin/EmployeeInformation.
                if (report.Employees.Count > 0)
                    _db.Set<CSR2Employee>().RemoveRange(report.Employees);

                report.Employees = dto.Employees
                    .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeInformationId))
                    .GroupBy(x => x.EmployeeInformationId.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .Select(x => new CSR2Employee
                    {
                        CSR2Id = report.Id,
                        EmployeeInformationId = x.EmployeeInformationId.Trim(),
                        RoleName = x.RoleName.Trim()
                    })
                    .ToList();

                // Persist CSR-2 focus groups exactly like CSR-1 arrays.
                // Products1 is mandatory.
                // Products2 and Products3 are optional and are saved only
                // when both CropId and ProductId are available.


                // =====================================================
                // PRODUCTS 1 - MANDATORY
                // =====================================================

                var product1 = report.Products1.FirstOrDefault();

                if (product1 == null)
                {
                    product1 = new CSR2Products1
                    {
                        CSR2Id = report.Id
                    };

                    report.Products1.Add(product1);
                }

                product1.CropId = focus1.Crops;
                product1.ProductId = focus1.Products;
                product1.IsActive = true;


                // =====================================================
                // PRODUCTS 2 - OPTIONAL
                // Save only if both crop and product are available.
                // =====================================================

                var product2 = report.Products2.FirstOrDefault();

                var hasProduct2Data =
                    focus2.Crops.Length > 0 &&
                    focus2.Products.Length > 0;

                if (hasProduct2Data)
                {
                    if (product2 == null)
                    {
                        product2 = new CSR2Products2
                        {
                            CSR2Id = report.Id
                        };

                        report.Products2.Add(product2);
                    }

                    product2.CropId = focus2.Crops;
                    product2.ProductId = focus2.Products;
                    product2.IsActive = true;
                }
                else if (product2 != null)
                {
                    // If previously saved and user clears Products2,
                    // remove the row completely.
                    _db.Set<CSR2Products2>().Remove(product2);
                }


                // =====================================================
                // PRODUCTS 3 - OPTIONAL
                // Save only if both crop and product are available.
                // =====================================================

                var product3 = report.Products3.FirstOrDefault();

                var hasProduct3Data =
                    focus3.Crops.Length > 0 &&
                    focus3.Products.Length > 0;

                if (hasProduct3Data)
                {
                    if (product3 == null)
                    {
                        product3 = new CSR2Products3
                        {
                            CSR2Id = report.Id
                        };

                        report.Products3.Add(product3);
                    }

                    product3.CropId = focus3.Crops;
                    product3.ProductId = focus3.Products;
                    product3.IsActive = true;
                }
                else if (product3 != null)
                {
                    // If previously saved and user clears Products3,
                    // remove the row completely.
                    _db.Set<CSR2Products3>().Remove(product3);
                }

                // A Tabs 1 & 2 draft save must not modify or erase previously saved expenses.
                var removedExpenses = new List<CSR2Expense>();
                if (!await IsTwoTabDraftAssigneeAsync(csr1, report))
                {
                    // Save only expense rows where ActualAmount > 0.
                    // Rows with null/0 amount are not persisted. If an existing row
                    // is changed to null/0, it is removed from CSR2Expenses.
                    var validIncomingExpenses = dto.Expenses
                        .Where(x => x.ActualAmount.HasValue && x.ActualAmount.Value > 0)
                        .ToList();

                    var incomingExistingIds = validIncomingExpenses
                        .Where(x => x.Id.HasValue && x.Id.Value > 0)
                        .Select(x => x.Id!.Value)
                        .ToHashSet();

                    removedExpenses = report.Expenses
                        .Where(x => x.Id > 0 && !incomingExistingIds.Contains(x.Id))
                        .ToList();

                    if (removedExpenses.Count > 0)
                        _db.Set<CSR2Expense>().RemoveRange(removedExpenses);

                    foreach (var item in validIncomingExpenses)
                    {
                        CSR2Expense? expense = null;

                        if (item.Id.HasValue && item.Id.Value > 0)
                        {
                            expense = report.Expenses.FirstOrDefault(x => x.Id == item.Id.Value);
                            if (expense == null)
                                return BadRequest($"Expense row #{item.Id.Value} does not belong to this CSR-2.");
                        }

                        if (expense == null)
                        {
                            expense = new CSR2Expense
                            {
                                CSR2Id = report.Id
                            };
                            report.Expenses.Add(expense);
                        }

                        expense.ExpenseInformationId = item.ExpenseInformationId;
                        expense.ActualAmount = item.ActualAmount;
                        expense.ExpenseDate = item.ExpenseDate;
                        expense.BillNo = string.IsNullOrWhiteSpace(item.BillNo)
                            ? null
                            : item.BillNo.Trim();
                    }

                }

                await _db.SaveChangesAsync(HttpContext.RequestAborted);
                await tx.CommitAsync(HttpContext.RequestAborted);

                var deletedIds = removedExpenses.Select(x => x.Id).ToHashSet();
                return Ok(new
                {
                    id = report.Id,
                    report.CSR1Id,
                    Status = report.Status.ToString(),
                    Expenses = report.Expenses
                        .Where(x => !deletedIds.Contains(x.Id))
                        .OrderBy(x => x.ExpenseInformationId)
                        .ThenBy(x => x.Id)
                        .Select(x => new
                        {
                            x.Id,
                            x.ExpenseInformationId,
                            x.ActualAmount,
                            x.BillNo,
                            x.ExpenseDate
                        })
                        .ToList()
                });
            }
            catch
            {
                await tx.RollbackAsync(HttpContext.RequestAborted);
                throw;
            }
        }



        // A valid Note Approval covers excess expense for CSR-2 approval eligibility; CSR-1 budget is not changed.
        private sealed class NoteApprovalRecord
        {
            public string FileName { get; set; } = "";
            public DateTime Date { get; set; }
            public decimal Amount { get; set; }
            public byte[] Bytes { get; set; } = Array.Empty<byte>();
        }
        private async Task<NoteApprovalRecord?> ReadNoteAsync(int id)
        {
            return await _db.Set<CSR2>().AsNoTracking()
                .Where(x => x.Id == id && x.NoteApprovalDate.HasValue &&
                    x.NoteApprovalAmount.HasValue && x.NoteApprovalFileData != null &&
                    x.NoteApprovalFileName != null)
                .Select(x => new NoteApprovalRecord
                {
                    FileName = x.NoteApprovalFileName!,
                    Date = x.NoteApprovalDate!.Value,
                    Amount = x.NoteApprovalAmount!.Value,
                    Bytes = x.NoteApprovalFileData!
                }).FirstOrDefaultAsync(HttpContext.RequestAborted);
        }
        private async Task<bool> HasRequiredNoteAsync(int id, decimal budget)
        {
            var total = (await _db.Set<CSR2Expense>().Where(x => x.CSR2Id == id).SumAsync(x => (decimal?)x.ActualAmount, HttpContext.RequestAborted)) ?? 0m;
            if (total <= budget) return true;
            var note = await ReadNoteAsync(id);
            return note != null && !string.IsNullOrWhiteSpace(note.FileName) && note.Bytes.Length > 0 && note.Date.Year > 1 && note.Date.Date <= DateTime.Today && note.Amount > 0m && note.Amount >= total - budget;
        }
        [HttpGet("{id:int}/note-approval")]
        public async Task<IActionResult> GetNoteApproval(int id)
        {
            var report = await _db.Set<CSR2>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
            if (report == null || await ApprovedCsr1Async(report.CSR1Id) == null) return NotFound();
            var note = await ReadNoteAsync(id);
            return note == null ? NotFound() : Ok(new { note.FileName, note.Date, note.Amount });
        }
        [HttpGet("{id:int}/note-approval/file")]
        public async Task<IActionResult> GetNoteApprovalFile(int id)
        {
            var report = await _db.Set<CSR2>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
            if (report == null || await ApprovedCsr1Async(report.CSR1Id) == null) return NotFound();
            var note = await ReadNoteAsync(id);
            return note == null ? NotFound() : File(note.Bytes, "application/octet-stream", note.FileName);
        }
        [HttpPost("{id:int}/note-approval")]
        [RequestSizeLimit(12L * 1024 * 1024)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> SaveNoteApproval(int id, [FromForm] string date, [FromForm] string amount, [FromForm] IFormFile? file)
        {
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report) || await IsTwoTabDraftAssigneeAsync(csr1, report)) return Forbid();
            var total = (await _db.Set<CSR2Expense>().Where(x => x.CSR2Id == id).SumAsync(x => (decimal?)x.ActualAmount, HttpContext.RequestAborted)) ?? 0m;
            if (total <= csr1.Budget) return BadRequest("Note approval is required only for excess expenses.");
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate) || parsedDate.Year <= 1 || parsedDate.Date > DateTime.Today || !decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount) || parsedAmount < total - csr1.Budget)
                return BadRequest("Enter a valid note date and amount covering the excess expense.");
            var note = new NoteApprovalRecord
            {
                FileName = report.NoteApprovalFileName ?? "",
                Bytes = report.NoteApprovalFileData ?? Array.Empty<byte>()
            };
            if (file != null)
            {
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                if (file.Length <= 0 || file.Length > 10L * 1024 * 1024 || !new[] { ".pdf", ".jpg", ".jpeg", ".png" }.Contains(ext)) return BadRequest("Invalid note file type or size.");
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, HttpContext.RequestAborted);
                note.Bytes = ms.ToArray(); note.FileName = Path.GetFileName(file.FileName);
            }
            if (note.Bytes.Length == 0) return BadRequest("Upload Note Approval.");
            if (parsedAmount != decimal.Round(parsedAmount, 2) || parsedAmount > 9999999999999999.99m)
                return BadRequest("Enter an approval amount with at most two decimal places within the supported range.");
            if (string.IsNullOrWhiteSpace(note.FileName) || note.FileName.Length > 255)
                return BadRequest("Invalid note file name (maximum 255 characters).");
            note.Date = parsedDate.Date; note.Amount = parsedAmount;
            report.NoteApprovalDate = DateTime.SpecifyKind(note.Date, DateTimeKind.Unspecified);
            report.NoteApprovalAmount = note.Amount;
            report.NoteApprovalFileName = note.FileName;
            report.NoteApprovalFileData = note.Bytes;
            report.UpdatedAt = DateTime.UtcNow;
            report.UpdatedBy = Actor;
            await _db.SaveChangesAsync(HttpContext.RequestAborted);
            return Ok(new { note.FileName, note.Date, note.Amount });
        }

        [HttpPost("{id:int}/submit")]
        public async Task<IActionResult> Submit(int id)
        {
            var report = await _db.Set<CSR2>()
                .Include(x => x.Expenses)
                .Include(x => x.Participants)
                .Include(x => x.Employees)
                .Include(x => x.Media)
                .FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);

            if (report == null) return NotFound();

            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();

            if (!await CanCreateCSR2DraftAsync(csr1))
                return StatusCode(StatusCodes.Status403Forbidden, "You are not allowed to apply this CSR-2.");

            if (report.Status != CSR2Status.Draft)
                return Conflict("CSR-2 has already been applied.");

            // Multi-day events require a valid date range instead of Start/End Time; single-day
            // events keep the original requirement unchanged.
            var eventDetailsIncomplete = report.IsMultiDayEvent
                ? !report.ActualEventDate.HasValue ||
                  !report.EventEndDate.HasValue ||
                  report.EventEndDate.Value.Date <= report.ActualEventDate.Value.Date
                : !report.ActualEventDate.HasValue ||
                  !report.StartTime.HasValue ||
                  !report.EndTime.HasValue ||
                  report.EndTime <= report.StartTime;

            if (eventDetailsIncomplete ||
                string.IsNullOrWhiteSpace(report.EventCoordinatorEmployeeId) ||
                string.IsNullOrWhiteSpace(report.ActualLocation))
                return BadRequest("Complete all mandatory actual event details before applying.");

            // JMDO may apply CSR-2 without event media. For all other roles,
            // retain the existing mandatory photo and video validation.
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();
            var isJmdoLogin = HasRole(effectiveRoles, "JMDO");

            if (!isJmdoLogin)
            {
                if (RequireEventPhoto && !report.Media.Any(x => x.MediaType == "Photo"))
                    return BadRequest("At least one Event Photo is required.");

                if (RequireEventPhoto && !report.Media.Any(x => x.MediaType == "Video"))
                    return BadRequest("At least one Event Video is required.");
            }

            if (!report.Participants.Any())
                return BadRequest("At least one Participant is required.");

            if (!report.Employees.Any())
                return BadRequest("At least one SPIC Employee is required.");

            if (!await IsTwoTabDraftAssigneeAsync(csr1, report) && !await HasRequiredNoteAsync(id, csr1.Budget))
                return BadRequest("Complete Note Approval details before applying CSR-2.");

            report.Status = CSR2Status.Submitted;
            report.SubmittedAt = DateTime.UtcNow;
            report.SubmittedBy = Actor;
            report.UpdatedAt = DateTime.UtcNow;
            report.UpdatedBy = Actor;

            await _db.SaveChangesAsync(HttpContext.RequestAborted);
            var requiresMultiLevelApproval = await RequiresCSR2MultiLevelApprovalAsync(report);
            return Ok(new
            {
                report.Id,
                Status = report.Status.ToString(),
                RequiresMultiLevelApproval = requiresMultiLevelApproval
            });
        }

        [HttpPost("{id:int}/validate")]
        public async Task<IActionResult> ValidateCSR2(int id)
        {
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
            if (report == null) return NotFound();

            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();

            if (report.Status != CSR2Status.Submitted)
                return Conflict("Only submitted CSR-2 can be validated.");

            // Validation is required even when CSR2Day is exceeded.
            // The cutoff changes only what happens AFTER validation.
            var requiresMultiLevelApproval = await RequiresCSR2MultiLevelApprovalAsync(report);

            var scope = await ResolveCSR2ScopeAsync(csr1);
            var isHqScope = string.Equals(scope, "HQ", StringComparison.OrdinalIgnoreCase);
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();

            // Match CSR-1 review behavior: a valid State validator (SMD/SMDO) who
            // can access this approved CSR-1 may validate the Submitted CSR-2.
            // This also covers older records whose creator/scope metadata is incomplete.
            if (HasRole(effectiveRoles, "SMD", "SMDO"))
            {
                scope = "State";
            }
            else if (isHqScope && HasRole(effectiveRoles, "MO"))
            {
                scope = "HQ";
            }
            else
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    "Only SMD/SMDO can validate State CSR-2, and only MO can validate HQ CSR-2.");
            }

            var now = DateTime.UtcNow;
            if (!await HasRequiredNoteAsync(id, csr1.Budget))
                return BadRequest("Complete Note Approval details before validating CSR-2.");

            report.Status = CSR2Status.Validated;
            report.ValidateBy = Actor;
            report.ValidateAt = now;
            report.UpdatedAt = now;
            report.UpdatedBy = Actor;

            await _db.SaveChangesAsync(HttpContext.RequestAborted);
            return Ok(new { report.Id, Scope = scope, Status = report.Status.ToString(), RequiresMultiLevelApproval = requiresMultiLevelApproval });
        }

        [HttpPost("{id:int}/approve")]
        public async Task<IActionResult> ApproveCSR2(int id)
        {
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
            if (report == null) return NotFound();

            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();

            var scope = await ResolveCSR2ScopeAsync(csr1);
            var isStateScope = string.Equals(scope, "State", StringComparison.OrdinalIgnoreCase);
            var isHqScope = string.Equals(scope, "HQ", StringComparison.OrdinalIgnoreCase);
            var effectiveRoles = await GetEffectiveCSR2RolesAsync();
            var requiresMultiLevel = await RequiresCSR2MultiLevelApprovalAsync(report);
            if (!await HasRequiredNoteAsync(id, csr1.Budget)) return BadRequest("Complete Note Approval details before approving CSR-2.");
            var now = DateTime.UtcNow;

            if (requiresMultiLevel)
            {
                string approverLevel;

                if (report.Status == CSR2Status.Validated)
                {
                    if (isStateScope)
                    {
                        if (!HasRole(effectiveRoles, "SMM"))
                            return StatusCode(StatusCodes.Status403Forbidden,
                                "Only SMM can perform Level 1 approval for State CSR-2 after validation.");
                    }
                    else if (isHqScope)
                    {
                        if (!HasRole(effectiveRoles, "RMM"))
                            return StatusCode(StatusCodes.Status403Forbidden,
                                "Only RMM can perform Level 1 approval for HQ CSR-2 after validation.");
                    }
                    else
                    {
                        return BadRequest("Unable to determine CSR-2 workflow scope.");
                    }

                    approverLevel = "Level1";
                    report.Status = CSR2Status.Level1Approved;
                }
                else if (report.Status == CSR2Status.Level1Approved)
                {
                    if (!HasRole(effectiveRoles, "MDADMIN"))
                        return StatusCode(StatusCodes.Status403Forbidden,
                            "Only MDADMIN can perform Level 2 approval for CSR-2.");

                    approverLevel = "Level2";
                    report.Status = CSR2Status.Level2Approved;
                }
                else if (report.Status == CSR2Status.Level2Approved)
                {
                    if (!HasRole(effectiveRoles, "CSMDHOD", "CSMD-HOD", "MDHOD"))
                        return StatusCode(StatusCodes.Status403Forbidden,
                            "Only CSMD-HOD can perform Level 3 approval for CSR-2.");

                    approverLevel = "Level3";
                    report.Status = CSR2Status.Approved;
                    report.ApprovedBy = Actor;
                    report.ApprovedAt = now;
                }
                else
                {
                    return Conflict("CSR-2 is not at a valid multi-level approval stage.");
                }

                _db.Set<CSR2ApprovalDetails>().Add(new CSR2ApprovalDetails
                {
                    CSR2Id = report.Id,
                    ApprovedBy = Actor,
                    ApprovedAt = now,
                    ApproverLevel = approverLevel,
                    CreatedBy = Actor,
                    CreatedAt = now
                });

                report.UpdatedAt = now;
                report.UpdatedBy = Actor;

                await _db.SaveChangesAsync(HttpContext.RequestAborted);
                return Ok(new
                {
                    report.Id,
                    Scope = scope,
                    Status = report.Status.ToString(),
                    RequiresMultiLevelApproval = true,
                    ApproverLevel = approverLevel
                });
            }

            if (report.Status != CSR2Status.Validated)
                return Conflict("Only validated CSR-2 can be approved in the normal workflow.");

            if (isStateScope)
            {
                if (!HasRole(effectiveRoles, "SMM"))
                    return StatusCode(StatusCodes.Status403Forbidden,
                        "Only SMM can approve State CSR-2 within the assigned State scope.");
            }
            else if (isHqScope)
            {
                if (!HasRole(effectiveRoles, "RM"))
                    return StatusCode(StatusCodes.Status403Forbidden,
                        "Only RM can approve HQ CSR-2 within the assigned Headquarters scope.");
            }
            else
            {
                return BadRequest("Unable to determine CSR-2 workflow scope.");
            }

            report.Status = CSR2Status.Approved;
            report.ApprovedBy = Actor;
            report.ApprovedAt = now;
            report.UpdatedAt = now;
            report.UpdatedBy = Actor;

            // Normal approval does NOT write CSR2ApprovalDetails.
            await _db.SaveChangesAsync(HttpContext.RequestAborted);

            return Ok(new
            {
                report.Id,
                Scope = scope,
                Status = report.Status.ToString(),
                RequiresMultiLevelApproval = false
            });
        }

        [HttpPost("{id:int}/media")]
        [RequestSizeLimit(720L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 720L * 1024 * 1024)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> UploadMedia(int id, [FromForm] CSR2UploadMediaDto form)
        {
            var file = form.File;
            var mediaType = form.MediaType?.Trim();
            var caption = form.Caption;

            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == id);
            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report))
                return StatusCode(StatusCodes.Status403Forbidden, "You are not allowed to upload media at the current workflow stage.");

            var isPhoto = string.Equals(mediaType, "Photo", StringComparison.OrdinalIgnoreCase);
            var isVideo = string.Equals(mediaType, "Video", StringComparison.OrdinalIgnoreCase);
            var isDocument = string.Equals(mediaType, "Document", StringComparison.OrdinalIgnoreCase);

            if (!isPhoto && !isVideo && !isDocument)
                return BadRequest("MediaType must be Photo, Video or Document.");

            var max = isPhoto
                ? 20L * 1024 * 1024
                : isVideo
                    ? 700L * 1024 * 1024
                    : 25L * 1024 * 1024;

            var extensions = isPhoto
                ? new[] { ".jpg", ".jpeg", ".png" }
                : isVideo
                    ? new[] { ".mp4", ".mov", ".webm" }
                    : new[] { ".pdf", ".doc", ".docx" };

            if (file == null ||
                file.Length <= 0 ||
                file.Length > max ||
                !extensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
            {
                return BadRequest("Invalid file type or size.");
            }

            var stored = await StoreFileAsync(id, file, extensions);

            var media = new CSR2Media
            {
                CSR2Id = id,
                MediaType = isPhoto ? "Photo" : isVideo ? "Video" : "Document",
                OriginalFileName = Path.GetFileName(file.FileName),
                ContentType = stored.ContentType,
                FileSizeBytes = file.Length,
                StorageKey = stored.StorageKey,
                Caption = caption,
                UploadedBy = Actor
            };

            try
            {
                _db.Set<CSR2Media>().Add(media);
                await _db.SaveChangesAsync();
            }
            catch
            {
                System.IO.File.Delete(stored.Path);
                throw;
            }

            return Ok(new { media.Id, media.MediaType, media.OriginalFileName });
        }

        [HttpPost("{id:int}/expenses/{expenseId:int}/proof")]
        [RequestSizeLimit(12L * 1024 * 1024)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> UploadExpenseProof(int id, int expenseId, IFormFile file)
        {
            var report = await _db.Set<CSR2>()
                .FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);

            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report) || await IsTwoTabDraftAssigneeAsync(csr1, report))
                return StatusCode(StatusCodes.Status403Forbidden, "You are not allowed to upload expense proofs at the current workflow stage.");

            var expense = await _db.Set<CSR2Expense>()
                .Include(x => x.Proofs)
                .FirstOrDefaultAsync(
                    x => x.Id == expenseId && x.CSR2Id == id,
                    HttpContext.RequestAborted);

            if (expense == null)
                return NotFound("Save the expense row before uploading proof.");

            var extensions = new[] { ".pdf", ".jpg", ".jpeg", ".png" };
            if (file == null ||
                file.Length <= 0 ||
                file.Length > 10L * 1024 * 1024 ||
                !extensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
            {
                return BadRequest("Invalid proof type or size.");
            }

            var stored = await StoreFileAsync(id, file, extensions);
            var proof = new CSR2ExpenseProof
            {
                CSR2ExpenseId = expense.Id,
                OriginalFileName = Path.GetFileName(file.FileName),
                ContentType = stored.ContentType,
                FileSizeBytes = file.Length,
                StorageKey = stored.StorageKey,
                UploadedAt = DateTime.UtcNow
            };

            try
            {
                _db.Set<CSR2ExpenseProof>().Add(proof);
                await _db.SaveChangesAsync(HttpContext.RequestAborted);
            }
            catch
            {
                if (System.IO.File.Exists(stored.Path))
                    System.IO.File.Delete(stored.Path);
                throw;
            }

            return Ok(new
            {
                id = proof.Id,
                expenseId = expense.Id,
                proof.OriginalFileName
            });
        }

        [HttpGet("media/{mediaId:int}/file")]
        public async Task<IActionResult> ReadMedia(int mediaId)
        {
            var media = await _db.Set<CSR2Media>().FirstOrDefaultAsync(x => x.Id == mediaId);
            if (media == null || await ApprovedCsr1Async((await _db.Set<CSR2>().Where(x => x.Id == media.CSR2Id).Select(x => x.CSR1Id).FirstOrDefaultAsync())) == null) return NotFound();
            var path = ResolveStoragePath(media.StorageKey);
            if (!System.IO.File.Exists(path)) return NotFound();
            return PhysicalFile(path, media.ContentType, enableRangeProcessing: true);
        }
        [HttpGet("proof/{proofId:int}/file")]
        public async Task<IActionResult> ReadProof(int proofId)
        {
            var proof = await _db.Set<CSR2ExpenseProof>().Include(x => x.CSR2Expense).FirstOrDefaultAsync(x => x.Id == proofId);
            if (proof?.CSR2Expense == null) return NotFound();
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == proof.CSR2Expense.CSR2Id);
            if (report == null || await ApprovedCsr1Async(report.CSR1Id) == null) return NotFound();
            var path = ResolveStoragePath(proof.StorageKey);
            if (!System.IO.File.Exists(path)) return NotFound();
            return PhysicalFile(path, proof.ContentType, enableRangeProcessing: true);
        }
        [HttpDelete("media/{mediaId:int}")]
        public async Task<IActionResult> DeleteMedia(int mediaId)
        {
            var media = await _db.Set<CSR2Media>().FirstOrDefaultAsync(x => x.Id == mediaId);
            if (media == null) return NotFound();
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == media.CSR2Id);
            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report)) return StatusCode(StatusCodes.Status403Forbidden);
            _db.Remove(media); await _db.SaveChangesAsync();
            System.IO.File.Delete(ResolveStoragePath(media.StorageKey)); return NoContent();
        }
        [HttpDelete("proof/{proofId:int}")]
        public async Task<IActionResult> DeleteProof(int proofId)
        {
            var proof = await _db.Set<CSR2ExpenseProof>().Include(x => x.CSR2Expense).FirstOrDefaultAsync(x => x.Id == proofId);
            if (proof?.CSR2Expense == null) return NotFound();
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == proof.CSR2Expense.CSR2Id);
            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report) || await IsTwoTabDraftAssigneeAsync(csr1, report)) return StatusCode(StatusCodes.Status403Forbidden);
            _db.Remove(proof); await _db.SaveChangesAsync();
            System.IO.File.Delete(ResolveStoragePath(proof.StorageKey)); return NoContent();
        }
        [HttpPatch("media/{mediaId:int}")]
        public async Task<IActionResult> UpdateMedia(int mediaId, [FromBody] CSR2MediaDto patch)
        {
            var media = await _db.Set<CSR2Media>().FirstOrDefaultAsync(x => x.Id == mediaId);
            if (media == null) return NotFound();
            var report = await _db.Set<CSR2>().FirstOrDefaultAsync(x => x.Id == media.CSR2Id);
            if (report == null) return NotFound();
            var csr1 = await ApprovedCsr1Async(report.CSR1Id);
            if (csr1 == null) return NotFound();
            if (!await CanEditCSR2Async(csr1, report)) return StatusCode(StatusCodes.Status403Forbidden);
            media.Caption = patch.Caption;
            await _db.SaveChangesAsync(); return NoContent();
        }

        private async Task<(string StorageKey, string Path, string ContentType)> StoreFileAsync(int reportId, IFormFile file, string[] allowedExtensions)
        {
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(ext)) throw new InvalidDataException("File extension rejected.");
            // Content-Type supplied by browser is not trusted for security; use allowed extension mapping.
            var type = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".pdf" => "application/pdf",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".mov" => "video/quicktime",
                ".webm" => "video/webm",
                _ => "video/mp4"
            };
            var key = $"{reportId}/{Guid.NewGuid():N}{ext}";
            var path = ResolveStoragePath(key); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await file.CopyToAsync(target, HttpContext.RequestAborted);
            return (key, path, type);
        }
        private string ResolveStoragePath(string storageKey)
        {
            // Storage keys originate only from server-generated GUID values.
            var root = Path.GetFullPath(UploadRoot) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, storageKey.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.Ordinal)) throw new InvalidOperationException("Invalid storage key.");
            return path;
        }


        // =============================================================
        // CSR-2 LIST PAGE ENDPOINTS
        // Uses this existing CSR2Controller. No separate list controller.
        // =============================================================
        [HttpGet("list/lookups")]
        public async Task<IActionResult> GetCSR2ListLookups()
        {
            var programTypes = await _db.Set<ProgramMaster>()
                .AsNoTracking()
                .Where(x => x.ProgramType != null)
                .Select(x => x.ProgramType.Name)
                .Where(x => x != null && x != "")
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync(HttpContext.RequestAborted);

            var programs = await _db.Set<ProgramMaster>()
                .AsNoTracking()
                .OrderBy(x => x.Name)
                .Select(x => new
                {
                    x.Id,
                    Name = x.Name,
                    ProgramType = x.ProgramType.Name
                })
                .ToListAsync(HttpContext.RequestAborted);

            var statuses = Enum.GetValues<CSR2Status>()
                .Select(value => new
                {
                    Value = (int)value,
                    Name = value.ToString()
                })
                .ToList();

            return Ok(new
            {
                ProgramTypes = programTypes,
                Programs = programs,
                Statuses = statuses
            });
        }

        [HttpGet("list")]
        public async Task<IActionResult> GetCSR2List(
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? programType,
            [FromQuery] int? programId,
            [FromQuery] int? locationId,
            [FromQuery] CSR2Status? status,
            [FromQuery] string? search,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 16)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);

            // Keep the existing visibility/authorization rule unchanged.
            var visibleCsr1 = await VisibleApprovedCSR1Async();

            var query =
                from csr2 in _db.Set<CSR2>().AsNoTracking()
                join csr1 in visibleCsr1 on csr2.CSR1Id equals csr1.Id
                join program in _db.Set<ProgramMaster>().AsNoTracking() on csr1.ProgramId equals program.Id
                select new
                {
                    CSR2 = csr2,
                    CSR1 = csr1,
                    Program = program
                };

            if (fromDate.HasValue)
            {
                var from = fromDate.Value.Date;
                query = query.Where(x =>
                    x.CSR2.ActualEventDate.HasValue &&
                    x.CSR2.ActualEventDate.Value >= from);
            }

            if (toDate.HasValue)
            {
                var toExclusive = toDate.Value.Date.AddDays(1);
                query = query.Where(x =>
                    x.CSR2.ActualEventDate.HasValue &&
                    x.CSR2.ActualEventDate.Value < toExclusive);
            }

            if (!string.IsNullOrWhiteSpace(programType))
            {
                var type = programType.Trim();
                query = query.Where(x => x.Program.ProgramType.Name == type);
            }

            if (programId.HasValue && programId.Value > 0)
                query = query.Where(x => x.Program.Id == programId.Value);

            if (locationId.HasValue && locationId.Value > 0)
                query = query.Where(x => x.CSR1.LocationId == locationId.Value);

            if (status.HasValue)
                query = query.Where(x => x.CSR2.Status == status.Value);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(x =>
                    (x.CSR1.SanctionNo != null && x.CSR1.SanctionNo.Contains(term)) ||
                    x.Program.Name.Contains(term) ||
                    x.Program.ProgramType.Name.Contains(term) ||
                    (x.CSR2.ActualLocation != null && x.CSR2.ActualLocation.Contains(term)));
            }

            // Keep count queries simple. The expensive child-table aggregates are intentionally
            // not part of this base query.
            var totalCount = await query.CountAsync(HttpContext.RequestAborted);

            var statusCounts = await query
                .GroupBy(x => x.CSR2.Status)
                .Select(g => new
                {
                    Status = g.Key.ToString(),
                    Count = g.Count()
                })
                .ToListAsync(HttpContext.RequestAborted);

            // Load only the current page first. This avoids executing several correlated
            // COUNT/SUM subqueries once per CSR-2 row inside one large SQL statement.
            var rows = await query
                .OrderByDescending(x => x.CSR2.UpdatedAt ?? x.CSR2.CreatedAt)
                .ThenByDescending(x => x.CSR2.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(x => new
                {
                    CSR2Id = x.CSR2.Id,
                    CSR1Id = x.CSR1.Id,
                    SanctionNumber = x.CSR1.SanctionNo ?? "",
                    ProgramType = x.Program.ProgramType.Name,
                    ProgramId = x.Program.Id,
                    ProgramName = x.Program.Name,
                    LocationId = x.CSR1.LocationId,
                    HeadquarterId = x.CSR1.HeadquarterId,
                    ApprovedBudget = x.CSR1.Budget,
                    Status = x.CSR2.Status.ToString(),
                    StatusValue = (int)x.CSR2.Status,
                    x.CSR2.ActualEventDate,
                    x.CSR2.IsMultiDayEvent,
                    x.CSR2.EventEndDate,
                    x.CSR2.StartTime,
                    x.CSR2.EndTime,
                    x.CSR2.EventCoordinatorEmployeeId,
                    x.CSR2.ActualLocation,
                    x.CSR2.SubmittedAt,
                    ResponsiblePersonId = x.CSR1.ResponsiblePersonId,
                    ResponsiblePerson2Id = x.CSR1.ResponsiblePerson2Id,
                    CSR1CreatedBy = x.CSR1.CreatedBy
                })
                .ToListAsync(HttpContext.RequestAborted);

            if (rows.Count == 0)
            {
                return Ok(new
                {
                    TotalCount = totalCount,
                    Page = page,
                    PageSize = pageSize,
                    TotalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize)),
                    StatusCounts = statusCounts,
                    Items = Array.Empty<object>()
                });
            }

            var csr2Ids = rows.Select(x => x.CSR2Id).ToList();

            // Aggregate child data only for rows on the current page.
            var participantCounts = await _db.Set<CSR2Participant>()
                .AsNoTracking()
                .Where(x => csr2Ids.Contains(x.CSR2Id))
                .GroupBy(x => x.CSR2Id)
                .Select(g => new { CSR2Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CSR2Id, x => x.Count, HttpContext.RequestAborted);

            var employeeCounts = await _db.Set<CSR2Employee>()
                .AsNoTracking()
                .Where(x => csr2Ids.Contains(x.CSR2Id))
                .GroupBy(x => x.CSR2Id)
                .Select(g => new { CSR2Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CSR2Id, x => x.Count, HttpContext.RequestAborted);

            var mediaCounts = await _db.Set<CSR2Media>()
                .AsNoTracking()
                .Where(x => csr2Ids.Contains(x.CSR2Id))
                .GroupBy(x => x.CSR2Id)
                .Select(g => new
                {
                    CSR2Id = g.Key,
                    PhotoCount = g.Count(x => x.MediaType == "Photo"),
                    VideoCount = g.Count(x => x.MediaType == "Video")
                })
                .ToDictionaryAsync(x => x.CSR2Id, HttpContext.RequestAborted);

            var expenseAggregates = await _db.Set<CSR2Expense>()
                .AsNoTracking()
                .Where(x => csr2Ids.Contains(x.CSR2Id))
                .GroupBy(x => x.CSR2Id)
                .Select(g => new
                {
                    CSR2Id = g.Key,
                    ExpenseCount = g.Count(),
                    ActualExpense = g.Sum(x => (decimal?)x.ActualAmount) ?? 0m
                })
                .ToDictionaryAsync(x => x.CSR2Id, HttpContext.RequestAborted);

            var proofCounts = await (
                from proof in _db.Set<CSR2ExpenseProof>().AsNoTracking()
                join expense in _db.Set<CSR2Expense>().AsNoTracking()
                    on proof.CSR2ExpenseId equals expense.Id
                where csr2Ids.Contains(expense.CSR2Id)
                group proof by expense.CSR2Id into g
                select new { CSR2Id = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.CSR2Id, x => x.Count, HttpContext.RequestAborted);

            // Determine State/HQ from the CSR-1 applicant role, preserving the existing logic.
            var csr1CreatorIds = rows
                .Select(x => x.CSR1CreatedBy)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            var csr1CreatorRoles = await _db.Set<Employeelogin>()
                .AsNoTracking()
                .Where(x => csr1CreatorIds.Contains(x.UserId))
                .Select(x => new { x.UserId, x.Role })
                .ToListAsync(HttpContext.RequestAborted);

            var creatorRolesByUserId = csr1CreatorRoles
                .GroupBy(x => x.UserId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.Role.ToString())
                          .Where(role => !string.IsNullOrWhiteSpace(role))
                          .ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);

            var effectiveRoles = await GetEffectiveCSR2RolesAsync();
            var cutoffDay = await GetCSR2CutoffDayAsync();

            var items = rows.Select(x =>
            {
                participantCounts.TryGetValue(x.CSR2Id, out var participantCount);
                employeeCounts.TryGetValue(x.CSR2Id, out var employeeCount);
                mediaCounts.TryGetValue(x.CSR2Id, out var mediaCount);
                expenseAggregates.TryGetValue(x.CSR2Id, out var expenseAggregate);
                proofCounts.TryGetValue(x.CSR2Id, out var proofCount);

                var photoCount = mediaCount?.PhotoCount ?? 0;
                var videoCount = mediaCount?.VideoCount ?? 0;
                var expenseCount = expenseAggregate?.ExpenseCount ?? 0;
                var actualExpense = expenseAggregate?.ActualExpense ?? 0m;

                var mandatoryComplete = 0;
                if (x.ActualEventDate.HasValue) mandatoryComplete++;
                // Multi-day events never have StartTime/EndTime (they use EventEndDate instead) -
                // count EventEndDate in the same two "event timing" slots so completion can still
                // reach 100% for a fully-filled multi-day record, same denominator as before (9).
                if (x.IsMultiDayEvent)
                {
                    if (x.EventEndDate.HasValue) mandatoryComplete += 2;
                }
                else
                {
                    if (x.StartTime.HasValue) mandatoryComplete++;
                    if (x.EndTime.HasValue) mandatoryComplete++;
                }
                if (!string.IsNullOrWhiteSpace(x.EventCoordinatorEmployeeId)) mandatoryComplete++;
                if (!string.IsNullOrWhiteSpace(x.ActualLocation)) mandatoryComplete++;
                if (photoCount > 0) mandatoryComplete++;
                if (videoCount > 0) mandatoryComplete++;
                if (participantCount > 0) mandatoryComplete++;
                if (employeeCount > 0) mandatoryComplete++;

                var reportCompletion = (int)Math.Round(mandatoryComplete / 9d * 100d);

                var creatorRoles = !string.IsNullOrWhiteSpace(x.CSR1CreatedBy) &&
                                   creatorRolesByUserId.TryGetValue(x.CSR1CreatedBy, out var roleSet)
                    ? roleSet
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var isState = creatorRoles.Overlaps(new[] { "SMD", "SMDO", "SMM" });
                var isHq = creatorRoles.Overlaps(new[] { "MDO", "JMDO", "RMDO", "MO", "RM", "RMM", "RMD" });

                if (!isState && !isHq)
                {
                    if (HasRole(effectiveRoles, "SMD", "SMDO", "SMM")) isState = true;
                    else if (HasRole(effectiveRoles, "MDO", "JMDO", "RMDO", "MO", "RM", "RMM", "RMD")) isHq = true;
                }

                var scope = isState ? "State" : "HQ";
                var requiresMultiLevelApproval =
                    cutoffDay > 0 &&
                    x.SubmittedAt.HasValue &&
                    x.SubmittedAt.Value.Day > cutoffDay;

                var isResponsiblePerson =
                    !string.IsNullOrWhiteSpace(CurrentUserId) &&
                    (string.Equals(x.ResponsiblePersonId, CurrentUserId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(x.ResponsiblePerson2Id, CurrentUserId, StringComparison.OrdinalIgnoreCase));

                // Workflow behavior intentionally unchanged by this performance patch.
                var canValidate =
                    x.StatusValue == (int)CSR2Status.Submitted &&
                    !isResponsiblePerson &&
                    (isState
                        ? HasRole(effectiveRoles, "SMD", "SMDO")
                        : HasRole(effectiveRoles, "MO"));

                var canApprove = false;
                var actionLabel = string.Empty;

                if (!isResponsiblePerson && requiresMultiLevelApproval)
                {
                    if (x.StatusValue == (int)CSR2Status.Validated)
                    {
                        canApprove = isState
                            ? HasRole(effectiveRoles, "SMM")
                            : HasRole(effectiveRoles, "RMM");
                        if (canApprove) actionLabel = "Approve Level 1";
                    }
                    else if (x.StatusValue == (int)CSR2Status.Level1Approved)
                    {
                        canApprove = HasRole(effectiveRoles, "MDADMIN");
                        if (canApprove) actionLabel = "Approve Level 2";
                    }
                    else if (x.StatusValue == (int)CSR2Status.Level2Approved)
                    {
                        canApprove = HasRole(effectiveRoles, "CSMDHOD", "CSMD-HOD", "MDHOD");
                        if (canApprove) actionLabel = "Approve Level 3";
                    }
                }
                else if (!isResponsiblePerson && x.StatusValue == (int)CSR2Status.Validated)
                {
                    canApprove = isState
                        ? HasRole(effectiveRoles, "SMM")
                        : HasRole(effectiveRoles, "RM");
                    if (canApprove) actionLabel = "Approve CSR-2";
                }

                if (canValidate)
                    actionLabel = "Validate CSR-2";

                return new
                {
                    x.CSR2Id,
                    x.CSR1Id,
                    x.SanctionNumber,
                    x.ProgramType,
                    x.ProgramId,
                    x.ProgramName,
                    x.LocationId,
                    x.HeadquarterId,
                    x.ApprovedBudget,
                    x.Status,
                    x.StatusValue,
                    x.ActualEventDate,
                    x.IsMultiDayEvent,
                    x.EventEndDate,
                    x.StartTime,
                    x.EndTime,
                    x.EventCoordinatorEmployeeId,
                    x.ActualLocation,
                    x.ResponsiblePersonId,
                    Scope = scope,
                    RequiresMultiLevelApproval = requiresMultiLevelApproval,
                    CanValidate = canValidate,
                    CanApprove = canApprove,
                    ActionLabel = actionLabel,
                    ParticipantCount = participantCount,
                    EmployeeCount = employeeCount,
                    PhotoCount = photoCount,
                    VideoCount = videoCount,
                    ExpenseCount = expenseCount,
                    ActualExpense = actualExpense,
                    ProofCount = proofCount,
                    ReportCompletion = reportCompletion
                };
            }).ToList();

            return Ok(new
            {
                TotalCount = totalCount,
                Page = page,
                PageSize = pageSize,
                TotalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize)),
                StatusCounts = statusCounts,
                Items = items
            });
        }

        [HttpGet("csr1-display/{csr1Id:int}")]
        public async Task<IActionResult> GetCSR1DisplayDetails(int csr1Id)
        {
            // CSR1 is the authoritative source for all three values shown in CSR2:
            // ApprovedBy, ApprovedAt and ResponsiblePersonId.
            // Read these values directly from CSR1.
            // Do not apply CreatedBy ownership here; the CSR-2 page may be opened
            // by an authorized reviewer/employee who did not create the CSR-1.
            var csr1 = await _db.Set<CSR1>()
                .AsNoTracking()
                .Where(x =>
                    x.Id == csr1Id &&
                    x.IsActive &&
                    x.Status == CSR1Status.Approved)
                .Select(x => new
                {
                    x.Id,
                    x.ApprovedBy,
                    x.ApprovedAt,
                    x.ResponsiblePersonId,
                    x.ResponsiblePerson2Id
                })
                .FirstOrDefaultAsync();

            if (csr1 == null)
            {
                return NotFound(new
                {
                    message = $"Approved CSR-1 #{csr1Id} not found or access denied."
                });
            }

            // Return all active ExpenseInformations for CSR-2 display.
            // Matching CSR1Expenses values are filled in; missing rows are returned as 0.
            var plannedExpenses = await _db.Set<ExpenseInformation>()
                .AsNoTracking()
                .Where(masterExpense => masterExpense.IsActive)
                .OrderBy(masterExpense => masterExpense.Id)
                .Select(masterExpense => new
                {
                    ExpenseId = masterExpense.Id,
                    ExpenseName = masterExpense.Name,
                    ExpenseAmount = _db.Set<CSR1Expenses>()
                        .Where(expense =>
                            expense.CSR1Id == csr1Id &&
                            expense.IsActive &&
                            expense.ExpenseId == masterExpense.Id)
                        .Sum(expense => (decimal?)expense.ExpenseAmount) ?? 0m
                })
                .ToListAsync(HttpContext.RequestAborted);

            string? approvedByName = null;
            string? responsiblePersonName = null;

            // CSR1.ApprovedBy stores the application UserId.
            // Resolve it through Employeelogin -> EmployeeInformation.Name.
            if (!string.IsNullOrWhiteSpace(csr1.ApprovedBy))
            {
                approvedByName = await (
                    from login in _db.Set<Employeelogin>().AsNoTracking()
                    join employee in _db.Set<EmployeeInformation>().AsNoTracking()
                        on login.EmployeeInformationID equals employee.Id
                    where login.UserId == csr1.ApprovedBy
                    select employee.Name
                ).FirstOrDefaultAsync();
            }

            // CSR1.ResponsiblePersonId stores Employeelogins.UserId.
            // Resolve UserId -> EmployeeInformation so CSR-2 receives the name
            // and the numeric employee id required by its dropdown.
            int? responsiblePersonEmployeeId = null;

            if (!string.IsNullOrWhiteSpace(csr1.ResponsiblePersonId))
            {
                var responsible = await (
                    from login in _db.Set<Employeelogin>().AsNoTracking()
                    join employee in _db.Set<EmployeeInformation>().AsNoTracking()
                        on login.EmployeeInformationID equals employee.Id
                    where login.UserId == csr1.ResponsiblePersonId
                    select new
                    {
                        EmployeeId = employee.Id,
                        employee.Name
                    }
                ).FirstOrDefaultAsync();

                responsiblePersonEmployeeId = responsible?.EmployeeId;
                responsiblePersonName = responsible?.Name;
            }

            return Ok(new
            {
                csr1Id = csr1.Id,
                approvedById = csr1.ApprovedBy,
                approvedByName = approvedByName ?? "",
                approvedAt = csr1.ApprovedAt,
                responsiblePersonId = csr1.ResponsiblePersonId,
                responsiblePerson2Id = csr1.ResponsiblePerson2Id,
                responsiblePersonEmployeeId = responsiblePersonEmployeeId?.ToString(),
                responsiblePersonName = responsiblePersonName ?? "",
                expenses = plannedExpenses
            });
        }

        // Historical CSV import only. Existing controller methods are unchanged.
        private record ImportScope(int Level, string State, string StateCode, string Region, string HQ, int StateId, int RegionId, int HqId);
        private record ParentPlan(int Id, string ProgramName, string ProgramType, bool Approved, bool AlreadyHasCSR2);
        private record ImportMaster(int Id, string Name);
        private record ImportLookups(IReadOnlyList<ImportMaster> Crops, IReadOnlyList<ImportMaster> Products, IReadOnlyList<ImportMaster> Expenses);
        private record PreparedCSR2(CSR2SaveDto Data);

        private async Task<ImportScope?> ImportScopeAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(CurrentUserId)) return null;
            var user = await _db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == CurrentUserId, ct);
            if (user == null) return null;
            string Canon(string s) => Key(s) switch { "SMDO" => "SMD", "RMDO" => "RMD", _ => Key(s) };
            var role = Canon(user.Role.ToString());
            if (!User.FindAll(ClaimTypes.Role).Any(x => Canon(x.Value) == role)) return null;
            var level = role switch { "SMD" or "SMM" => 1, "RMD" or "RM" or "RMM" => 2, "MO" or "MDO" or "JMDO" => 3, _ => 0 };
            if (level == 0) return null;
            var logins = await _db.Set<Employeelogin>().AsNoTracking().Where(x => x.UserId == CurrentUserId && x.IsActive).ToListAsync(ct);
            var assignments = logins.Where(x => Canon(x.Role.ToString()) == role).Select(x => new { x.StateId, x.RegionId, x.HeadquartersId }).Distinct().ToList();
            if (assignments.Count != 1) return null;
            var a = assignments[0];
            int sid = Convert.ToInt32(a.StateId), rid = Convert.ToInt32(a.RegionId), hid = Convert.ToInt32(a.HeadquartersId);
            if (sid <= 0 || (level >= 2 && rid <= 0) || (level == 3 && hid <= 0)) return null;
            var state = await _db.States.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sid, ct);
            var region = await _db.Regions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == rid && x.StateId == sid, ct);
            if (state == null || (level >= 2 && region == null)) return null;
            string hq = "";
            if (level == 3)
            {
                var rows = await ImportTableAsync("Headquarters", ct);
                var h = rows.Where(x => ImportInt(x, "Id") == hid && ImportInt(x, "RegionId") == rid).ToList();
                if (h.Count != 1) return null;
                hq = ImportValue(h[0], "HeadquarterName");
            }
            var stateName = ImportValue(state, "StateName"); var code = ImportValue(state, "StateCode");
            var regionName = region == null ? "" : ImportValue(region, "RegionName");
            if (Key(stateName) == "" || (level == 1 && Key(code) == "") || (level >= 2 && Key(regionName) == "") || (level == 3 && Key(hq) == "")) return null;
            return new ImportScope(level, stateName, code, regionName, hq, sid, rid, hid);
        }
        private static string ImportValue(object row, string name) => Convert.ToString(row.GetType().GetProperty(name)?.GetValue(row), CultureInfo.InvariantCulture) ?? "";
        private static int ImportInt(object row, string name) => int.TryParse(ImportValue(row, name), out var i) ? i : 0;
        // Resolve mapped master CLR types from EF metadata, without inventing entity class names.
        private async Task<List<object>> ImportTableAsync(string table, CancellationToken ct)
        {
            var types = _db.Model.GetEntityTypes().Where(x => string.Equals(x.GetTableName(), table, StringComparison.OrdinalIgnoreCase) && !x.IsOwned()).Select(x => x.ClrType).Distinct().ToList();
            if (types.Count != 1) throw new InvalidOperationException("Expected one mapped master table: " + table);
            var method = typeof(CSR2Controller).GetMethod(nameof(ImportTableTypedAsync), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            return await (Task<List<object>>)method.MakeGenericMethod(types[0]).Invoke(this, new object[] { ct })!;
        }
        private async Task<List<object>> ImportTableTypedAsync<T>(CancellationToken ct) where T : class => (await _db.Set<T>().AsNoTracking().ToListAsync(ct)).Cast<object>().ToList();
        private async Task<ImportLookups> ImportLookupsAsync(CancellationToken ct)
        {
            List<ImportMaster> ConvertRows(List<object> rows) => rows.Where(x => !string.Equals(ImportValue(x, "IsActive"), "False", StringComparison.OrdinalIgnoreCase)).Select(x => new ImportMaster(ImportInt(x, "Id"), ImportValue(x, "Name"))).ToList();
            return new ImportLookups(ConvertRows(await ImportTableAsync("Crops", ct)), ConvertRows(await ImportTableAsync("Products", ct)), await _db.Set<ExpenseInformation>().AsNoTracking().Where(x => x.IsActive).Select(x => new ImportMaster(x.Id, x.Name)).ToListAsync(ct));
        }
        private async Task<IReadOnlyDictionary<string, ParentPlan[]>> ImportParentsAsync(ImportScope s, CancellationToken ct)
        {
            var creators = await _db.Set<Employeelogin>().AsNoTracking().Where(x => x.IsActive && x.StateId == s.StateId).ToListAsync(ct);
            bool RoleMatches(string role) => s.Level switch { 1 => new[] { "SMD", "SMDO", "SMM" }.Contains(Key(role)), 2 => new[] { "RMD", "RMDO", "RM", "RMM" }.Contains(Key(role)), 3 => new[] { "MO", "MDO", "JMDO" }.Contains(Key(role)), _ => false };
            var ids = creators.Where(x => RoleMatches(x.Role.ToString()) && (s.Level < 2 || x.RegionId == s.RegionId) && (s.Level < 3 || x.HeadquartersId == s.HqId)).Select(x => x.UserId).Distinct().ToArray();
            var parents = await _db.Set<CSR1>().AsNoTracking().Where(x => x.IsActive && x.Status == CSR1Status.Approved && ids.Contains(x.CreatedBy) && x.SanctionNo != null).ToListAsync(ct);
            // Legacy office rows carry explicit office scope in Remarks. Physical HQ rows require matching HQ FK.
            parents = parents.Where(x => s.Level == 3 ? x.HeadquarterId == s.HqId :
                (x.Remarks ?? "").Contains("; source " + s.State + "/" + (s.Level == 1 ? s.StateCode + " State MDO" : s.Region) + "/" + (s.Level == 1 ? "State MDO" : "Region MDO") + ";", StringComparison.OrdinalIgnoreCase) ||
                (s.Level == 1 && (x.Remarks ?? "").Contains("; source " + s.State + "/" + s.StateCode + " State MD/State MDO;", StringComparison.OrdinalIgnoreCase))).ToList();
            var parentIds = parents.Select(x => x.Id).ToArray();
            var existing = (await _db.Set<CSR2>().AsNoTracking().Where(x => parentIds.Contains(x.CSR1Id)).Select(x => x.CSR1Id).ToListAsync(ct)).ToHashSet();
            var programIds = parents.Select(x => x.ProgramId).Distinct().ToArray();
            var masters = await _db.Set<ProgramMaster>().AsNoTracking().Where(x => programIds.Contains(x.Id)).Select(x => new { x.Id, x.Name, Type = x.ProgramType.Name }).ToDictionaryAsync(x => x.Id, ct);
            return parents.Where(x => masters.ContainsKey(x.ProgramId)).GroupBy(x => Key(x.SanctionNo)).ToDictionary(g => g.Key, g => g.Select(x => new ParentPlan(x.Id, masters[x.ProgramId].Name, masters[x.ProgramId].Type, true, existing.Contains(x.Id))).ToArray());
        }
        private async Task<int> ImportSaveAsync(ImportScope scope, IReadOnlyList<PreparedCSR2> rows, CancellationToken ct)
        {
            // Called only inside the serializable import-confirm transaction.
            var now = DateTime.UtcNow;
            foreach (var row in rows)
            {
                var d = row.Data;
                var report = new CSR2
                {
                    CSR1Id = d.CSR1Id,
                    CreatedBy = CurrentUserId,
                    CreatedAt = now,
                    UpdatedBy = CurrentUserId,
                    UpdatedAt = now,
                    Status = CSR2Status.Approved,
                    ActualEventDate = d.ActualEventDate,
                    IsMultiDayEvent = d.IsMultiDayEvent,
                    EventEndDate = d.IsMultiDayEvent ? d.EventEndDate : null,
                    StartTime = null,
                    EndTime = null,
                    ActualLocation = string.IsNullOrWhiteSpace(d.ActualLocation) ? null : d.ActualLocation,
                    ExpectedParticipantsCount = d.ExpectedParticipantsCount,
                    Remarks = d.Remarks
                };
                _db.Set<CSR2>().Add(report);
                void Focus(CSR2FocusGroupDto f, int group)
                {
                    if (f.CropId.Length == 0 && f.ProductId.Length == 0) return;
                    if (group == 1) report.Products1.Add(new CSR2Products1 { CropId = f.CropId, ProductId = f.ProductId, IsActive = true });
                    if (group == 2) report.Products2.Add(new CSR2Products2 { CropId = f.CropId, ProductId = f.ProductId, IsActive = true });
                    if (group == 3) report.Products3.Add(new CSR2Products3 { CropId = f.CropId, ProductId = f.ProductId, IsActive = true });
                }
                Focus(d.Products1, 1); Focus(d.Products2, 2); Focus(d.Products3, 3);
                foreach (var e in d.Expenses) report.Expenses.Add(new CSR2Expense { ExpenseInformationId = e.ExpenseInformationId, ActualAmount = e.ActualAmount, ExpenseDate = e.ExpenseDate, BillNo = e.BillNo });
            }
            await _db.SaveChangesAsync(ct);
            return rows.Count;
        }
        private const long Limit = 20L * 1024 * 1024;

        private static readonly Regex ImportWhitespace = new Regex(@"\s+", RegexOptions.Compiled);
        private static string Key(string? s) => ImportWhitespace.Replace((s ?? "").Trim(), " ").ToUpperInvariant();
        private static string ProductName(string s) => Regex.Replace(s.Trim(), @"^SPIC\s+", "", RegexOptions.IgnoreCase).Trim();
        private static bool InScope(ImportScope s, string state, string region, string hq) =>
            Key(state) == Key(s.State) && (s.Level switch
            {
                1 => Key(hq) == "STATE MDO" && !string.IsNullOrWhiteSpace(s.StateCode) && (Key(region) == Key(s.StateCode) + " STATE MDO" || Key(region) == Key(s.StateCode) + " STATE MD"),
                2 => Key(region) == Key(s.Region) && Key(hq) == "REGION MDO",
                3 => Key(region) == Key(s.Region) && Key(hq) == Key(s.HQ),
                _ => false
            });
        private static Dictionary<string, int[]> Index(IEnumerable<ImportMaster> rows) => rows.Where(x => x.Id > 0 && Key(x.Name) != "").GroupBy(x => Key(x.Name)).ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToArray());
        private static int Resolve(Dictionary<string, int[]> index, string value, string kind) => index.TryGetValue(Key(value), out var ids) && ids.Length == 1 ? ids[0] : throw new InvalidDataException($"{kind} is missing or ambiguous: {value}");
        private static decimal Money(string s) => string.IsNullOrWhiteSpace(s) ? 0 : decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : throw new InvalidDataException($"Invalid amount: {s}");
        private static int Count(string s) => string.IsNullOrWhiteSpace(s) ? 0 : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : throw new InvalidDataException($"Invalid count: {s}");
        private static readonly string[] ImportEventDateFormats = { "yyyy-MM-dd", "dd-MM-yy", "dd-MM-yyyy", "yyyy-MM-dd HH:mm:ss" };
        private static DateTime? Date(string s) => string.IsNullOrWhiteSpace(s) || s == "0000-00-00" ? null : DateTime.TryParseExact(s, ImportEventDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new InvalidDataException($"Invalid date: {s}");
        // Historical expense totals may cover several vouchers; never invent per-voucher amounts.
        private static DateTime? HistoricalExpenseDate(string value)
        {
            if (value.IndexOf(',') < 0) return ParseHistoricalVoucherDate(value.Trim());
            DateTime? latest = null;
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var date = ParseHistoricalVoucherDate(part.Trim());
                if (date.HasValue && (!latest.HasValue || date.Value > latest.Value))
                    latest = date.Value;
            }
            // All original dates remain in Remarks; every token is still validated.
            return latest;
        }

        private static readonly string[] ImportVoucherDateFormats = { "yyyy-MM-dd", "d-M-yy", "d-M-yyyy", "yyyy-MM-dd HH:mm:ss",
            "d/M/yyyy", "d/M/yy", "d.M.yyyy", "d.M.yy" };
        private static readonly string[] ImportVoucherUsDateFormats = { "M-d-yy", "M-d-yyyy" };
        private static DateTime? ParseHistoricalVoucherDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "0000-00-00") return null;
            // Prefer day-first formats, as used in the reviewed legacy CSV.
            if (DateTime.TryParseExact(value, ImportVoucherDateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return date.Date;
            // US month-first fallback ONLY if day-first failed (e.g. 09-22-26).
            if (DateTime.TryParseExact(value, ImportVoucherUsDateFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return date.Date;
            throw new InvalidDataException($"Invalid expense voucher date: {value}");
        }

        private static readonly (string Amount, string Bill, string Date, string Master)[] Categories = {
            ("PrintingAndStationary","VNPrintingandStationary","VDPrintingandStationary","Printing And Stationary"),
            ("PublicityMaterial","VNPublicityMaterial","VDPublicityMaterial","Publicity Material"),
            ("StageArrangements","VNStageArrangements","VDStageArrangements","Stage Arrangements"),
            ("Service Charges LCA","VNServiceCharges","VDServiceCharges","Service Charges LCA"),
            ("Transport Rent","VNTransport","VDTransport","Transport Rent"),
            ("Jeep Running Expenses","VNJeepRunningExpenses","VDJeepRunningExpenses","Jeep Running Expenses"),
            ("Refreshments","VNRefreshments","VDRefreshments","Refreshments"),
            ("Inputs","VNInputs","VDInputs","Inputs"),
            ("Photography","VNPhotography","VDPhotography","Photography"),
            ("Compliments","VNCompliements","VDCompliements","Compliments"),
            ("OthersExpenses","VNOthers","VDOthers","Others"),
            ("Others1Expenses","","","Others")
        };
        [HttpPost("import-preview")]
        [HttpPost("import-confirm")]
        [RequestSizeLimit(Limit + 65536)]
        [RequestFormLimits(MultipartBodyLengthLimit = Limit)]
        public async Task<IActionResult> Import(IFormFile file, CancellationToken ct)
        {
            var confirm = Request.Path.Value?.TrimEnd('/').EndsWith("/import-confirm", StringComparison.OrdinalIgnoreCase) == true;
            var scope = await ImportScopeAsync(ct);
            if (scope == null || scope.Level < 1 || scope.Level > 3) return Forbid();
            // Historical import authorization: the authenticated, database-verified
            // role and assignment above authorize both preview and confirmation.
            // The reviewed-file digest and scoped approved-parent checks below still apply.
            // No separate CSR2HistoricalImport policy is required for this endpoint.
            var canWrite = true;
            if (file == null || file.Length <= 0 || file.Length > Limit || !string.Equals(Path.GetExtension(file.FileName), ".csv", StringComparison.OrdinalIgnoreCase)) return BadRequest("Choose CSV UTF-8 up to 20 MB.");
            using var buffer = new MemoryStream((int)file.Length);
            await file.CopyToAsync(buffer, ct);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
            if (digest != "589908E3BE2194FE04E8A28FBAC42848AF994830ADB3415B6D73E5406C302DE3")
                return BadRequest("Only the supplied reviewed legacy export is enabled. A changed export requires review and digest update.");
            buffer.Position = 0;
            await using var tx = confirm ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct) : null;
            var parents = await ImportParentsAsync(scope, ct);
            var masters = await ImportLookupsAsync(ct);
            var crops = Index(masters.Crops); var products = Index(masters.Products); var expenses = Index(masters.Expenses);
            var prepared = new List<PreparedCSR2>(); var errors = new List<string>(); var warnings = new List<string>(); var matchedRows = new List<object>();
            var seen = new HashSet<string>(); int total = 0, outside = 0, matched = 0, duplicate = 0, invalid = 0, imported = 0;
            try
            {
                using var parser = new TextFieldParser(buffer, Encoding.UTF8, true);
                parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true; parser.TrimWhiteSpace = false;
                var headers = parser.ReadFields()?.Select(x => x.Trim().TrimStart('\ufeff')).ToArray() ?? Array.Empty<string>();
                var required = new[] { "SlNo", "State", "Region", "HQ", "Month", "SanctionNo", "ProgramType", "ProgramName", "ProgramStatus", "ProgramStartDate", "ProgramEndDate", "Location", "District", "NoOfFarmers", "NoOfDealers", "NoOfCompanyOfficials", "NoOfVillagesCovered", "RMApproval", "TotalExpense" }.Concat(Categories.SelectMany(x => new[] { x.Amount, x.Bill, x.Date }).Where(x => x != "")).Concat(Enumerable.Range(1, 3).Select(i => $"FocusedCrop{i}")).Concat(Enumerable.Range(1, 3).SelectMany(i => Enumerable.Range(1, 3).Select(j => $"FocusedProduct{i}{j}")));
                if (headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length || required.Any(x => !headers.Contains(x, StringComparer.OrdinalIgnoreCase))) return BadRequest("CSV header mismatch.");
                var columnIndex = headers.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.OrdinalIgnoreCase);
                var billMaxLength = _db.Model.FindEntityType(typeof(CSR2Expense))?
                    .FindProperty(nameof(CSR2Expense.BillNo))?.GetMaxLength();
                while (!parser.EndOfData)
                {
                    ct.ThrowIfCancellationRequested(); var fields = parser.ReadFields(); if (++total > 50000) return BadRequest("Maximum 50,000 records.");
                    if (fields == null || fields.Length != headers.Length) { invalid++; if (errors.Count < 100) errors.Add($"Record {total}: column count mismatch."); continue; }
                    string V(string k) => columnIndex.TryGetValue(k, out var i) ? (fields[i] ?? "").Trim() : "";
                    if (!InScope(scope, V("State"), V("Region"), V("HQ"))) { outside++; continue; }
                    matched++; var sl = V("SlNo"); var sanction = Key(V("SanctionNo"));
                    if (matchedRows.Count < 100) matchedRows.Add(new { slNo = sl, month = V("Month"), program = V("ProgramName"), sanctionNo = V("SanctionNo"), expense = V("TotalExpense"), status = V("RMApproval") });
                    try
                    {
                        if (sanction == "" || !parents.TryGetValue(sanction, out var plans) || plans.Length != 1) throw new InvalidDataException("No unique CSR1 in authorized scope for sanction.");
                        var parent = plans[0]; if (!parent.Approved) throw new InvalidDataException("Linked CSR1 is not approved.");
                        if (parent.AlreadyHasCSR2) { duplicate++; continue; }
                        if (Key(V("RMApproval")) != "APPROVED") throw new InvalidDataException("Only source-approved rows are enabled for historical import; other statuses require review.");
                        if (!seen.Add(sanction)) throw new InvalidDataException("Duplicate sanction in source file.");
                        if (Key(parent.ProgramName) != Key(V("ProgramName")) || Key(parent.ProgramType) != Key(V("ProgramType"))) throw new InvalidDataException("Program differs from linked CSR1.");
                        CSR2FocusGroupDto Focus(int i) => new CSR2FocusGroupDto { CropId = V($"FocusedCrop{i}") == "" ? Array.Empty<int>() : new[] { Resolve(crops, V($"FocusedCrop{i}"), "Crop") }, ProductId = Enumerable.Range(1, 3).Select(j => V($"FocusedProduct{i}{j}")).Where(x => x != "").Select(x => Resolve(products, ProductName(x), "Product")).Distinct().ToArray() };
                        var start = Date(V("ProgramStartDate")); var end = Date(V("ProgramEndDate")); if (start.HasValue && end.HasValue && end < start) throw new InvalidDataException("Event end precedes start.");
                        var multiDay = start.HasValue && end.HasValue && end.Value.Date > start.Value.Date;
                        if (!start.HasValue && end.HasValue) throw new InvalidDataException("Event end date without start date.");
                        var farmers = Count(V("NoOfFarmers")); var dealers = Count(V("NoOfDealers")); var officials = Count(V("NoOfCompanyOfficials"));
                        var remarks = new StringBuilder($"Historical CSR-2; source SlNo={sl}; sanction={V("SanctionNo")}; approval={V("RMApproval")}; source attendance: farmers={farmers}, dealers={dealers}, officials={officials}; original actors, attendance identities and proofs not verified.");
                        foreach (var cat in Categories.Where(x => x.Date != "" && Money(V(x.Amount)) > 0 && V(x.Date).Contains(',')))
                            remarks.Append($" | {cat.Master} original voucher dates: {V(cat.Date)} (ExpenseDate=latest)");
                        if (remarks.Length > 2000) throw new InvalidDataException("Historical remarks exceed 2000 characters; review source voucher dates.");
                        var dto = new CSR2SaveDto { CSR1Id = parent.Id, ActualEventDate = start, IsMultiDayEvent = multiDay, EventEndDate = multiDay ? end : null, ActualLocation = V("Location"), ExpectedParticipantsCount = checked(farmers + dealers + officials), Remarks = remarks.ToString(), Products1 = Focus(1), Products2 = Focus(2), Products3 = Focus(3), Participants = new List<CSR2ParticipantDto>(), Employees = new List<CSR2EmployeeDto>(), Expenses = new List<CSR2ExpenseDto>() };
                        foreach (var cat in Categories)
                        {
                            var amount = Money(V(cat.Amount));
                            if (amount == 0) continue;
                            var bill = V(cat.Bill);
                            var rawDate = V(cat.Date);
                            var expenseDate = HistoricalExpenseDate(rawDate);
                            if (billMaxLength.HasValue && bill.Length > billMaxLength.Value)
                                throw new InvalidDataException($"{cat.Master}: BillNo length {bill.Length} exceeds database model limit {billMaxLength.Value}; no voucher numbers truncated.");
                            dto.Expenses.Add(new CSR2ExpenseDto
                            {
                                ExpenseInformationId = Resolve(expenses, cat.Master, "Expense"),
                                ExpenseName = cat.Master,
                                ActualAmount = amount,
                                BillNo = bill.Length == 0 ? null : bill,
                                ExpenseDate = expenseDate
                            });
                        }
                        var sum = dto.Expenses.Sum(x => x.ActualAmount ?? 0m); if (sum != Money(V("TotalExpense")) && warnings.Count < 100) warnings.Add($"SlNo {sl}: expense detail sum {sum} differs from source total {V("TotalExpense")}; actual amounts retained.");
                        if (warnings.Count < 100 && (!start.HasValue || Key(V("ProgramStatus")) == "" || Key(V("RMApproval")) != "APPROVED")) warnings.Add($"SlNo {sl}: missing date/status or non-approved source; preserve original values, do not invent approval.");
                        prepared.Add(new PreparedCSR2(dto));
                    }
                    catch (Exception ex) when (ex is InvalidDataException || ex is OverflowException) { invalid++; if (errors.Count < 100) errors.Add($"SlNo {sl}: {ex.Message}"); }
                }
            }
            catch (MalformedLineException) { return BadRequest("Malformed CSV; no records saved."); }
            var canConfirm = canWrite && invalid == 0 && prepared.Count > 0;
            if (confirm && canConfirm)
            {
                imported = await ImportSaveAsync(scope, prepared, ct);
                await tx!.CommitAsync(ct);
            }
            return Ok(new { total, outside, matched, duplicate, invalid, eligible = prepared.Count, imported, canConfirm = !confirm && canConfirm, permissionMissing = !canWrite, matchedRows, errors, warnings });
        }
    }

    public class ParticipantMobileLookupResult
    {
        public int SourceId { get; set; }
        public string Mobile { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
    }

    public class CSR2UploadMediaDto
    {
        public IFormFile File { get; set; } = null!;

        public string MediaType { get; set; } = string.Empty;

        public string? Caption { get; set; }
    }
}

