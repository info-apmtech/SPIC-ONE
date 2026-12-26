using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Pannai Seithi magazine subscriptions (docs/pannai-seithi-audit.md). Split into partial files:
    /// this one holds identity/scope helpers, ADMIN SAS setup (plans, receipt stock, issue calendar) and
    /// the allocation chain; .Submissions.cs the field collection + Office ID verification;
    /// .Subscribers.cs registration entry and subscriber reports; .Dispatch.cs review, exclusion, labels.
    ///
    /// Who is who (no AppRole enum change):
    ///   ADMIN SAS  = PagePermission.PannaiSeithiAdmin on the Designation (Admin/SuperAdmin bypass)
    ///   HOD MD&amp;CS = AppRole.MDHOD, or PagePermission.PannaiSeithiHod on the Designation
    ///   State MDO  = AppRole.SMD (state claim)       SMM = AppRole.SMM (state claim)
    ///   RM         = AppRole.RM (region claims)      field = MO / RMD (RMDO) / MDO / JMDO
    ///   Office ID  = PagePermission.PannaiSeithiOffice (scoped to its region / state claims, if any)
    /// Every endpoint re-checks these server-side; the UI flags only decide what is shown.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public partial class PannaiSeithiController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly IWebHostEnvironment _env;
        private readonly IConfiguration _config;
        private readonly SPIC.Notifications.Abstractions.INotificationService _notifications;
        private readonly SPIC.Notifications.Modules.INotificationModuleSwitch _notificationSwitch;
        private readonly ILogger<PannaiSeithiController> _log;

        public PannaiSeithiController(AppDbContext db, IWebHostEnvironment env, IConfiguration config,
            SPIC.Notifications.Abstractions.INotificationService notifications, SPIC.Notifications.Modules.INotificationModuleSwitch notificationSwitch,
            ILogger<PannaiSeithiController> log)
        {
            _db = db;
            _env = env;
            _config = config;
            _notifications = notifications;
            _notificationSwitch = notificationSwitch;
            _log = log;
        }

        // ================================================================ notifications (off by
        // default: Notifications:Modules:PannaiSeithi, same per-module switch every other module uses -
        // see docs/notification-service.md). Best-effort: a failure here is logged and swallowed, never
        // allowed to fail the caller's own request, which has already committed its own transaction.

        private const string NotificationModule = SPIC.Notifications.Modules.NotificationModules.PannaiSeithi;

        /// <summary>To the field employee who owns the submission.</summary>
        private Task NotifyPannaiSeithiAsync(string recipientUserId, string title, string body, string sourceKey) =>
            SendNotificationAsync(new() { recipientUserId }, title, body, sourceKey);

        /// <summary>To every active, centralized Office ID account - resolved by the notification
        /// library's own audience mechanism (Designation.RoleAccess grants PagePermission.PannaiSeithiOffice),
        /// the exact same permission IsOfficeAsync() checks per-request, so this never invents its own
        /// recipient query.</summary>
        private Task NotifyOfficeForSubmissionAsync(PannaiSubmission s, string title, string body, string sourceKey) =>
            SendNotificationAsync(null, title, body, sourceKey,
                audience: new SPIC.Notifications.Abstractions.NotificationAudience(null, null, nameof(PagePermission.PannaiSeithiOffice)));

        private Task SendNotificationAsync(List<string>? userIds, string title, string body, string sourceKey,
            SPIC.Notifications.Abstractions.NotificationAudience? audience = null) =>
            SendNotificationCoreAsync(userIds, title, body, sourceKey, audience);

        private async Task SendNotificationCoreAsync(List<string>? userIds, string title, string body, string sourceKey,
            SPIC.Notifications.Abstractions.NotificationAudience? audience)
        {
            if (!_notificationSwitch.IsOn(NotificationModule)) return;
            if ((userIds is null || userIds.Count == 0) && audience is null) return;
            try
            {
                var request = new SPIC.Notifications.Abstractions.NotificationRequest
                {
                    Channels = { NotificationChannelKind.Email },
                    Title = title,
                    Body = body,
                    SourceModule = NotificationModule,
                    SourceKey = sourceKey
                };
                if (userIds is not null) request.UserIds = userIds;
                if (audience is not null) request.Audience = audience;
                await _notifications.EnqueueAsync(request, _db);
            }
            catch (Exception ex)
            {
                // Never let a notification problem fail the request whose own work already committed.
                _log.LogWarning(ex, "Pannai Seithi: notification {SourceKey} could not be queued.", sourceKey);
            }
        }

        private const long MaxFileBytes = 10L * 1024 * 1024;
        private static readonly string[] AllowedExt = { ".pdf", ".jpg", ".jpeg", ".png", ".webp" };
        private static readonly AppRole[] FieldRoles = { AppRole.MO, AppRole.RMD, AppRole.MDO, AppRole.JMDO };
        private const string AllocationLockKey = "pannai-seithi-allocation";
        private const string SubmissionLockKey = "pannai-seithi-submission";
        private const string DispatchLockKey = "pannai-seithi-dispatch";

        // ================================================================ identity

        private string Uid() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

        private AppRole? MyRole() =>
            Enum.TryParse<AppRole>(User.FindFirst(ClaimTypes.Role)?.Value, true, out var role) ? role : null;

        private bool IsSuper() => MyRole() is AppRole.Admin or AppRole.SuperAdmin;
        private bool IsStateMdo() => MyRole() == AppRole.SMD;
        private bool IsSmm() => MyRole() == AppRole.SMM;
        private bool IsRm() => MyRole() == AppRole.RM;
        private bool IsField() => MyRole() is AppRole r && FieldRoles.Contains(r);

        private int ClaimInt(string type) => int.TryParse(User.FindFirst(type)?.Value, out var v) ? v : 0;

        private List<int> ClaimIntList(string type)
        {
            var claim = User.FindFirst(type);
            if (claim is null || string.IsNullOrWhiteSpace(claim.Value)) return new List<int>();
            return claim.Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
        }

        private int MyStateId() => ClaimInt("spic:state_id");

        private List<int> MyRegionIds()
        {
            var set = new HashSet<int>(ClaimIntList("spic:region_ids"));
            var single = ClaimInt("spic:region_id");
            if (single > 0) set.Add(single);
            return set.ToList();
        }

        private string? _roleAccess;
        private bool _roleAccessLoaded;

        private async Task<string?> MyRoleAccessAsync()
        {
            if (_roleAccessLoaded) return _roleAccess;
            _roleAccessLoaded = true;
            var me = Uid();
            _roleAccess = await _db.Users.AsNoTracking().Where(u => u.Id == me)
                .Select(u => u.Designation != null ? u.Designation.RoleAccess : null).FirstOrDefaultAsync();
            return _roleAccess;
        }

        private async Task<bool> IsAdminSasAsync() =>
            IsSuper() || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiAdmin);

        private async Task<bool> IsHodAsync() =>
            MyRole() == AppRole.MDHOD || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiHod);

        private async Task<bool> IsOfficeAsync() =>
            IsSuper() || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiOffice);

        private string? _myName;

        private async Task<string> MyNameAsync()
        {
            if (_myName != null) return _myName;
            var me = Uid();
            _myName = await _db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name ?? u.UserName).FirstOrDefaultAsync()
                      ?? User.Identity?.Name ?? "";
            return _myName;
        }

        private List<int>? _officeRegions;
        private bool _officeRegionsLoaded;

        /// <summary>Regions an Office ID user works on: null = all regions, granted ONLY to ADMIN SAS /
        /// Admin / SuperAdmin. A region/state claim (if ever set on an Office ID account) narrows the
        /// scope to just that location. Office ID is otherwise a CENTRALIZED verification role with no
        /// location of its own (StateId/RegionId/HeadquartersId all 0, by design, per the approved
        /// workflow) - such an account gets every approved Tamil Nadu region, not none, since collections
        /// from all six regions are routed to the one centralized Office ID account.</summary>
        private async Task<List<int>?> OfficeRegionIdsAsync()
        {
            if (_officeRegionsLoaded) return _officeRegions;
            _officeRegionsLoaded = true;
            if (IsSuper() || await IsAdminSasAsync()) return _officeRegions = null;
            var regions = MyRegionIds();
            if (regions.Count > 0) return _officeRegions = regions;
            var state = MyStateId();
            if (state <= 0)
            {
                var tnStates = await TamilNaduStateIdsAsync();
                state = tnStates.FirstOrDefault();
            }
            if (state > 0) return _officeRegions = await _db.Regions.AsNoTracking()
                .Where(r => r.StateId == state && r.IsActive && r.RegionCode != null && ApprovedTnRegionCodes.Contains(r.RegionCode))
                .Select(r => r.Id).ToListAsync();
            return _officeRegions = new List<int>();
        }

        private async Task<bool> OfficeCoversRegionAsync(int? regionId)
        {
            if (!await IsOfficeAsync()) return false;
            var scope = await OfficeRegionIdsAsync();
            return scope is null || (regionId is int r && scope.Contains(r));
        }

        /// <summary>Regions whose subscribers / dispatch the caller may READ: null = all.
        /// Empty list = none.</summary>
        private async Task<List<int>?> ReadableRegionIdsAsync()
        {
            if (await IsAdminSasAsync() || await IsHodAsync()) return null;
            var set = new HashSet<int>();
            if (await IsOfficeAsync())
            {
                var office = await OfficeRegionIdsAsync();
                if (office is null) return null;
                set.UnionWith(office);
            }
            if ((IsStateMdo() || IsSmm()) && MyStateId() > 0)
            {
                var state = MyStateId();
                set.UnionWith(await _db.Regions.AsNoTracking()
                    .Where(r => r.StateId == state && r.IsActive && r.RegionCode != null && ApprovedTnRegionCodes.Contains(r.RegionCode))
                    .Select(r => r.Id).ToListAsync());
            }
            if (IsRm()) set.UnionWith(MyRegionIds());
            return set.ToList();
        }

        private static ObjectResult Problem409(string message) => new(new { Success = false, Message = message }) { StatusCode = 409 };
        private BadRequestObjectResult Bad(string message) => BadRequest(new { Success = false, Message = message });
        private NotFoundObjectResult Missing(string what) => NotFound(new { Success = false, Message = $"{what} not found." });

        private async Task LockAsync(string key) =>
            await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", key);

        /// <summary>Unresolved business rules are configuration, never code: unset means "not decided",
        /// and dependent screens say so (docs/pannai-seithi-audit.md section 7).</summary>
        private int? ExpiringSoonDays() => _config.GetValue<int?>("PannaiSeithi:ExpiringSoonDays");
        private int? ReviewWindowYears() => _config.GetValue<int?>("PannaiSeithi:ReviewWindowYears") ?? 3;

        // ================================================================ me + lookups

        [HttpGet("me")]
        public async Task<IActionResult> Me()
        {
            var role = MyRole();
            var years = ReviewWindowYears();
            return Ok(new PsMeDto
            {
                UserId = Uid(),
                Name = await MyNameAsync(),
                RoleLabel = role?.ToString(),
                IsSuper = IsSuper(),
                IsAdminSas = await IsAdminSasAsync(),
                IsHod = await IsHodAsync(),
                IsStateMdo = IsStateMdo(),
                IsSmm = IsSmm(),
                IsRm = IsRm(),
                IsField = IsField(),
                IsOffice = await IsOfficeAsync(),
                StateId = MyStateId() > 0 ? MyStateId() : null,
                RegionIds = MyRegionIds(),
                ReviewWindowBasis = years is int y ? $"Last {y} years" : null,
                ExpiringSoonDays = ExpiringSoonDays()
            });
        }

        [HttpGet("plans")]
        public async Task<IActionResult> Plans() =>
            Ok(await _db.PannaiPlans.AsNoTracking().OrderByDescending(p => p.FyStartYear).ThenBy(p => p.Years)
                .Select(p => new PsPlanDto { Id = p.Id, FyStartYear = p.FyStartYear, Years = p.Years, Issues = p.Issues, Price = p.Price, IsActive = p.IsActive })
                .ToListAsync());

        [HttpPost("plans")]
        public async Task<IActionResult> CreatePlan([FromBody] PsPlanUpsertDto dto)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            var error = ValidatePlan(dto);
            if (error != null) return Bad(error);
            if (await _db.PannaiPlans.AnyAsync(p => p.FyStartYear == dto.FyStartYear))
                return Problem409($"A subscription plan already exists for FY {dto.FyStartYear}-{(dto.FyStartYear + 1) % 100:00}. Only one plan is allowed per financial year — edit or delete it instead.");
            var plan = new PannaiPlan
            {
                FyStartYear = dto.FyStartYear, Years = dto.Years, Issues = dto.Years * 6, Price = dto.Price,
                IsActive = dto.IsActive, CreatedByName = await MyNameAsync()
            };
            _db.PannaiPlans.Add(plan);
            await _db.SaveChangesAsync();
            return Ok(new PsPlanDto { Id = plan.Id, FyStartYear = plan.FyStartYear, Years = plan.Years, Issues = plan.Issues, Price = plan.Price, IsActive = plan.IsActive });
        }

        [HttpPut("plans/{id:int}")]
        public async Task<IActionResult> UpdatePlan(int id, [FromBody] PsPlanUpsertDto dto)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            var plan = await _db.PannaiPlans.FirstOrDefaultAsync(p => p.Id == id);
            if (plan is null) return Missing("Plan");
            var error = ValidatePlan(dto);
            if (error != null) return Bad(error);
            var used = await _db.PannaiReceiptStocks.AnyAsync(s => s.PlanId == id);
            // A plan already printed on receipt stock keeps its year / duration / price - only its
            // active flag may change, so existing receipts and subscriptions never change meaning.
            if (used && (plan.Years != dto.Years || plan.FyStartYear != dto.FyStartYear || plan.Price != dto.Price))
                return Problem409("This plan is already used by receipt stock. Only its Active flag can be changed.");
            if (await _db.PannaiPlans.AnyAsync(p => p.Id != id && p.FyStartYear == dto.FyStartYear))
                return Problem409($"A subscription plan already exists for FY {dto.FyStartYear}-{(dto.FyStartYear + 1) % 100:00}. Only one plan is allowed per financial year — edit or delete it instead.");
            plan.FyStartYear = dto.FyStartYear;
            plan.Years = dto.Years;
            plan.Issues = dto.Years * 6;
            plan.Price = dto.Price;
            plan.IsActive = dto.IsActive;
            await _db.SaveChangesAsync();
            return Ok(new PsPlanDto { Id = plan.Id, FyStartYear = plan.FyStartYear, Years = plan.Years, Issues = plan.Issues, Price = plan.Price, IsActive = plan.IsActive });
        }

        [HttpDelete("plans/{id:int}")]
        public async Task<IActionResult> DeletePlan(int id)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            var plan = await _db.PannaiPlans.FirstOrDefaultAsync(p => p.Id == id);
            if (plan is null) return Missing("Plan");
            var stockCount = await _db.PannaiReceiptStocks.CountAsync(s => s.PlanId == id);
            if (stockCount > 0)
                return Problem409($"Cannot delete this plan because it is referenced by {stockCount} receipt stock record(s). Deactivate it instead.");
            var subCount = await _db.PannaiSubscriptions.CountAsync(s => s.PlanId == id);
            if (subCount > 0)
                return Problem409($"Cannot delete this plan because it is referenced by {subCount} subscription(s). Deactivate it instead.");
            _db.PannaiPlans.Remove(plan);
            await _db.SaveChangesAsync();
            return Ok(new { Success = true });
        }

        private static string? ValidatePlan(PsPlanUpsertDto dto)
        {
            if (dto.FyStartYear is < 2000 or > 2100) return "Enter a valid financial year.";
            if (dto.Years is not (1 or 2 or 3)) return "Plans are 1, 2 or 3 years (6, 12 or 18 issues).";
            if (dto.Price <= 0) return "Enter the plan price.";
            return null;
        }

        private const string IssueCalendarLockKey = "pannai-seithi-issue-calendar";

        [HttpGet("issues")]
        public async Task<IActionResult> Issues()
        {
            await EnsureIssueMonthsInOwnTransactionAsync(new[] { new DateOnly(Today.Year, Today.Month, 1) });
            return Ok(await _db.PannaiIssues.AsNoTracking().OrderByDescending(i => i.IssueMonth)
                .Select(i => new PsIssueDto { Id = i.Id, IssueMonth = i.IssueMonth, Title = i.Title }).ToListAsync());
        }

        /// <summary>Normalizes a subscription Start Month to the 1st of its calendar month.</summary>
        internal static DateOnly NormalizeIssueMonth(DateOnly date) => new(date.Year, date.Month, 1);

        /// <summary>Per-subscriber bi-monthly schedule: first issue in the Office ID-selected Start Month,
        /// then every 2 calendar months for exactly <paramref name="planIssues"/> (6 / 12 / 18) issues.</summary>
        internal static List<DateOnly> ScheduledIssueMonths(DateOnly startMonth, int planIssues)
        {
            var start = NormalizeIssueMonth(startMonth);
            var count = Math.Max(0, planIssues);
            var months = new List<DateOnly>(count);
            for (var i = 0; i < count; i++)
                months.Add(start.AddMonths(i * 2));
            return months;
        }

        /// <summary>Evaluates whether a subscription is scheduled for <paramref name="issueMonth"/> under
        /// its own Start Month bi-monthly cadence (odd or even). Returns null when eligible, otherwise the
        /// exact reason it is skipped.</summary>
        internal static string? IssueScheduleSkipReason(DateOnly startMonth, int planIssues, DateOnly issueMonth)
        {
            var start = NormalizeIssueMonth(startMonth);
            var issue = NormalizeIssueMonth(issueMonth);
            var monthsOffset = (issue.Year - start.Year) * 12 + (issue.Month - start.Month);
            if (monthsOffset < 0) return "Starts after this issue";
            if (monthsOffset >= planIssues * 2) return "Expired before this issue";
            if (monthsOffset % 2 != 0) return "Not scheduled for this issue";
            return null;
        }

        /// <summary>Ensures every requested issue month exists in PannaiIssues (supports both odd-month
        /// and even-month subscriber schedules without altering or renumbering any existing rows).</summary>
        private async Task EnsureIssueMonthsAsync(IEnumerable<DateOnly> months)
        {
            await LockAsync(IssueCalendarLockKey);
            var targets = months.Select(NormalizeIssueMonth).Distinct().OrderBy(m => m).ToList();
            if (targets.Count == 0) return;
            var existing = (await _db.PannaiIssues.AsNoTracking().Select(i => i.IssueMonth).ToListAsync()).ToHashSet();
            var createdBy = await MyNameAsync();
            var added = false;
            foreach (var month in targets)
            {
                if (!existing.Add(month)) continue;
                _db.PannaiIssues.Add(new PannaiIssue { IssueMonth = month, Title = "", CreatedByName = createdBy });
                added = true;
            }
            if (added) await _db.SaveChangesAsync();
        }

        private async Task EnsureIssueMonthsInOwnTransactionAsync(IEnumerable<DateOnly> months)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            await EnsureIssueMonthsAsync(months);
            await tx.CommitAsync();
        }

        /// <summary>Exact approved state code for Pannai Seithi (Tamil Nadu only).</summary>
        private const string ApprovedTnStateCode = "TN";

        /// <summary>Exact six approved Tamil Nadu regions for Pannai Seithi, in the approved tab order.</summary>
        private static readonly string[] ApprovedTnRegionCodes = { "VLRE", "VPRM", "TRPL", "MDUI", "CMBR", "SALM" };

        private async Task<List<int>> TamilNaduStateIdsAsync() =>
            await _db.States.AsNoTracking()
                .Where(s => s.IsActive && s.StateCode == ApprovedTnStateCode)
                .Select(s => s.Id)
                .ToListAsync();

        /// <summary>Regions the caller works with (restricted to the exact six approved Tamil Nadu regions,
        /// preserving per-role ReadableRegionIdsAsync / IsField scope).</summary>
        [HttpGet("regions")]
        public async Task<IActionResult> Regions([FromQuery] int? stateId)
        {
            var q = _db.Regions.AsNoTracking().Where(r => r.IsActive && r.RegionCode != null && ApprovedTnRegionCodes.Contains(r.RegionCode));
            if (stateId is > 0) q = q.Where(r => r.StateId == stateId);
            var readable = await ReadableRegionIdsAsync();
            if (readable != null)
            {
                var fieldRegion = IsField() ? MyRegionIds() : new List<int>();
                q = q.Where(r => readable.Contains(r.Id) || fieldRegion.Contains(r.Id));
            }
            var rows = await q.Select(r => new PsOption { Id = r.Id, Name = r.RegionName, Code = r.RegionCode }).ToListAsync();
            return Ok(rows.OrderBy(r => Array.IndexOf(ApprovedTnRegionCodes, r.Code ?? "")).ThenBy(r => r.Name).ToList());
        }

        [HttpGet("states")]
        public async Task<IActionResult> States() =>
            Ok(await _db.States.AsNoTracking()
                .Where(s => s.IsActive && s.StateCode == ApprovedTnStateCode)
                .OrderBy(s => s.StateName)
                .Select(s => new PsOption { Id = s.Id, Name = s.StateName, Code = s.StateCode }).ToListAsync());

        /// <summary>People the caller may allocate receipts to at the given level - the server applies
        /// the same rule again when the allocation is saved.</summary>
        [HttpGet("people")]
        public async Task<IActionResult> People([FromQuery] PannaiLevel level, [FromQuery] int? parentId)
        {
            PannaiAllocation? parent = parentId is int pid ? await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == pid) : null;
            return Ok(await AllocatablePeopleAsync(level, parent));
        }

        private async Task<List<PsPerson>> AllocatablePeopleAsync(PannaiLevel level, PannaiAllocation? parent)
        {
            if (level == PannaiLevel.Hod)
            {
                if (!await IsAdminSasAsync()) return new();
                var users = await _db.Users.AsNoTracking().Where(u => u.IsActive)
                    .Where(u => u.Role == AppRole.MDHOD || (u.Designation != null && u.Designation.RoleAccess != null && u.Designation.RoleAccess.Contains(nameof(PagePermission.PannaiSeithiHod))))
                    .Select(u => new { u.Id, u.Name, u.UserName, u.Role, RoleAccess = u.Designation != null ? u.Designation.RoleAccess : null }).ToListAsync();
                return users.Where(u => u.Role == AppRole.MDHOD || RoleAccessPermissions.HasPage(u.RoleAccess, PagePermission.PannaiSeithiHod))
                    .Select(u => new PsPerson { UserId = u.Id, Name = u.Name ?? u.UserName ?? u.Id, Role = "HOD MD&CS" }).OrderBy(p => p.Name).ToList();
            }

            var logins = _db.Employeelogins.AsNoTracking().Where(e => e.IsActive);
            switch (level)
            {
                case PannaiLevel.State:
                    if (!(await IsHodAsync() || IsSuper())) return new();
                    var tnStates = await TamilNaduStateIdsAsync();
                    logins = logins.Where(e => e.Role == AppRole.SMD && tnStates.Contains(e.StateId));
                    break;
                case PannaiLevel.Rm:
                    if (!(IsSmm() || IsSuper())) return new();
                    var state = parent?.StateId ?? MyStateId();
                    if (!IsSuper() && state != MyStateId()) return new();
                    logins = logins.Where(e => e.Role == AppRole.RM && e.StateId == state);
                    break;
                case PannaiLevel.Field:
                    if (!(IsRm() || IsSuper())) return new();
                    var regions = parent?.RegionId is int pr ? new List<int> { pr } : MyRegionIds();
                    if (!IsSuper() && regions.Except(MyRegionIds()).Any()) return new();
                    logins = logins.Where(e => FieldRoles.Contains(e.Role) && regions.Contains(e.RegionId));
                    break;
                default:
                    return new();
            }
            var rows = await (from e in logins
                              join u in _db.Users.AsNoTracking() on e.UserId equals u.Id
                              where u.IsActive
                              select new { u.Id, u.Name, u.UserName, e.Role, e.StateId, e.RegionId, e.HeadquartersId }).ToListAsync();
            var names = await LocationNamesAsync();
            return rows.GroupBy(r => r.Id).Select(g => g.First()).Select(r => new PsPerson
            {
                UserId = r.Id, Name = r.Name ?? r.UserName ?? r.Id, Role = RoleLabel(r.Role), StateId = r.StateId,
                RegionId = r.RegionId, RegionName = names.Region(r.RegionId), HqId = r.HeadquartersId, HqName = names.Hq(r.HeadquartersId)
            }).OrderBy(p => p.Name).ToList();
        }

        public static string RoleLabel(AppRole? role) => role switch
        {
            AppRole.SMD => "State MDO",
            AppRole.RMD => "RMDO",
            AppRole.MDHOD => "HOD MD&CS",
            null => "",
            _ => role.Value.ToString()
        };

        // ================================================================ names cache

        private sealed class LocationNames
        {
            public Dictionary<int, string> States = new();
            public Dictionary<int, (string Name, string? Code, int StateId)> Regions = new();
            public Dictionary<int, string> Hqs = new();
            public string? State(int? id) => id is int i && States.TryGetValue(i, out var n) ? n : null;
            public string? Region(int? id) => id is int i && Regions.TryGetValue(i, out var n) ? n.Name : null;
            public string? Hq(int? id) => id is int i && Hqs.TryGetValue(i, out var n) ? n : null;
        }

        private LocationNames? _names;

        private async Task<LocationNames> LocationNamesAsync()
        {
            if (_names != null) return _names;
            _names = new LocationNames
            {
                States = await _db.States.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.StateName),
                Regions = (await _db.Regions.AsNoTracking().Select(r => new { r.Id, r.RegionName, r.RegionCode, r.StateId }).ToListAsync())
                    .ToDictionary(r => r.Id, r => (r.RegionName, r.RegionCode, r.StateId)),
                Hqs = await _db.Headquarters.AsNoTracking().ToDictionaryAsync(h => h.Id, h => h.HeadquarterName)
            };
            return _names;
        }

        // ================================================================ receipt stock (ADMIN SAS)

        [HttpGet("stocks")]
        public async Task<IActionResult> Stocks()
        {
            if (!(await IsAdminSasAsync() || await IsHodAsync())) return Forbid();
            var stocks = await _db.PannaiReceiptStocks.AsNoTracking().Include(s => s.Plan).OrderByDescending(s => s.Id).ToListAsync();
            var ids = stocks.Select(s => s.Id).ToList();
            var allocated = await _db.PannaiAllocations.AsNoTracking().Where(a => a.Level == PannaiLevel.Hod && ids.Contains(a.StockId))
                .GroupBy(a => a.StockId).Select(g => new { g.Key, Sum = g.Sum(a => a.ReceiptTo - a.ReceiptFrom + 1) }).ToDictionaryAsync(x => x.Key, x => x.Sum);
            return Ok(stocks.Select(s => ToStock(s, allocated.GetValueOrDefault(s.Id))).ToList());
        }

        /// <summary>Receipt serials for newly-created stock must never start below this baseline.
        /// Pre-existing dev/test stock created before this rule (IDs 1-2, ranges 1-50 and 1001-1030
        /// under code SPC26) stays exactly as persisted - this only gates new rows going forward.</summary>
        private const int ReceiptSerialBaseline = 10001;

        [HttpGet("stocks/next-serial")]
        public async Task<IActionResult> NextStockSerial([FromQuery] int fyStartYear)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            var code = StockReceiptCode(fyStartYear);
            var maxTo = await _db.PannaiReceiptStocks.AsNoTracking().Where(s => s.ReceiptCode == code)
                .Select(s => (int?)s.ReceiptTo).MaxAsync() ?? 0;
            return Ok(new { receiptCode = code, nextFrom = Math.Max(ReceiptSerialBaseline, maxTo + 1) });
        }

        /// <summary>Receipt code is derived from the financial year, not user-entered (e.g. SPC26 for FY2026-27).
        /// This also defines the numbering namespace that the 10001 baseline / overlap checks are scoped to.</summary>
        private static string StockReceiptCode(int fyStartYear) => $"SPC{fyStartYear % 100:00}";

        [HttpPost("stocks")]
        public async Task<IActionResult> CreateStock([FromBody] PsStockCreateDto dto)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            var code = StockReceiptCode(dto.FyStartYear);
            if (dto.ReceiptFrom <= 0 || dto.ReceiptTo < dto.ReceiptFrom) return Bad("Enter a valid receipt range.");
            if (dto.ReceiptFrom < ReceiptSerialBaseline) return Bad($"New receipt stock must start numbering from {ReceiptSerialBaseline}.");
            if (dto.ReceiptTo - dto.ReceiptFrom + 1 > 1_000_000) return Bad("A single stock entry can hold at most 10,00,000 receipts.");
            if (dto.ReceiptsPerBook is < 1 or > 1000) return Bad("Enter receipts per book.");
            var plan = await _db.PannaiPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == dto.PlanId);
            if (plan is null || !plan.IsActive) return Bad("Choose an active subscription plan.");
            if (plan.FyStartYear != dto.FyStartYear) return Bad("The plan belongs to a different financial year.");

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var overlap = await _db.PannaiReceiptStocks.AsNoTracking()
                .Where(s => s.ReceiptCode == code && s.ReceiptFrom <= dto.ReceiptTo && dto.ReceiptFrom <= s.ReceiptTo)
                .Select(s => s.StockNo).FirstOrDefaultAsync();
            if (overlap != null) return Problem409($"Receipts {dto.ReceiptFrom} - {dto.ReceiptTo} under {code} overlap stock {overlap}.");
            var stock = new PannaiReceiptStock
            {
                StockNo = "TMP-" + Guid.NewGuid().ToString("N")[..16], FyStartYear = dto.FyStartYear, ReceiptCode = code, PlanId = plan.Id,
                ReceiptFrom = dto.ReceiptFrom, ReceiptTo = dto.ReceiptTo, ReceiptsPerBook = dto.ReceiptsPerBook,
                CreatedByUserId = Uid(), CreatedByName = await MyNameAsync(), Remarks = Clean(dto.Remarks)
            };
            _db.PannaiReceiptStocks.Add(stock);
            await _db.SaveChangesAsync();
            stock.StockNo = $"PSS{stock.Id:D4}";
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            stock.Plan = plan;
            return Ok(ToStock(stock, 0));
        }

        [HttpPut("stocks/{id:int}")]
        public async Task<IActionResult> UpdateStock(int id, [FromBody] PsStockCreateDto dto)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var stock = await _db.PannaiReceiptStocks.FirstOrDefaultAsync(s => s.Id == id);
            if (stock is null) return Missing("Receipt stock");

            var allocated = await _db.PannaiAllocations.AsNoTracking()
                .Where(a => a.Level == PannaiLevel.Hod && a.StockId == id)
                .SumAsync(a => (int?)(a.ReceiptTo - a.ReceiptFrom + 1)) ?? 0;
            var hasAnyAlloc = await _db.PannaiAllocations.AsNoTracking().AnyAsync(a => a.StockId == id);

            if (hasAnyAlloc && (stock.FyStartYear != dto.FyStartYear || stock.PlanId != dto.PlanId ||
                stock.ReceiptFrom != dto.ReceiptFrom || stock.ReceiptTo != dto.ReceiptTo || stock.ReceiptsPerBook != dto.ReceiptsPerBook))
                return Problem409("This receipt stock has existing allocations. Only Remarks can be updated.");

            if (!hasAnyAlloc)
            {
                var code = StockReceiptCode(dto.FyStartYear);
                if (dto.ReceiptFrom <= 0 || dto.ReceiptTo < dto.ReceiptFrom) return Bad("Enter a valid receipt range (From must not be greater than To).");
                if (dto.ReceiptFrom < ReceiptSerialBaseline && stock.ReceiptFrom >= ReceiptSerialBaseline)
                    return Bad($"New receipt stock must start numbering from {ReceiptSerialBaseline}.");
                if (dto.ReceiptTo - dto.ReceiptFrom + 1 > 1_000_000) return Bad("A single stock entry can hold at most 10,00,000 receipts.");
                if (dto.ReceiptsPerBook is < 1 or > 1000) return Bad("Enter receipts per book.");
                var plan = await _db.PannaiPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == dto.PlanId);
                if (plan is null || !plan.IsActive) return Bad("Choose an active subscription plan.");
                if (plan.FyStartYear != dto.FyStartYear) return Bad("The plan belongs to a different financial year.");

                var overlap = await _db.PannaiReceiptStocks.AsNoTracking()
                    .Where(s => s.Id != id && s.ReceiptCode == code && s.ReceiptFrom <= dto.ReceiptTo && dto.ReceiptFrom <= s.ReceiptTo)
                    .Select(s => s.StockNo).FirstOrDefaultAsync();
                if (overlap != null) return Problem409($"Receipts {dto.ReceiptFrom} - {dto.ReceiptTo} under {code} overlap stock {overlap}.");

                stock.FyStartYear = dto.FyStartYear;
                stock.ReceiptCode = code;
                stock.PlanId = plan.Id;
                stock.ReceiptFrom = dto.ReceiptFrom;
                stock.ReceiptTo = dto.ReceiptTo;
                stock.ReceiptsPerBook = dto.ReceiptsPerBook;
                stock.Plan = plan;
            }
            else
            {
                stock.Plan = await _db.PannaiPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == stock.PlanId);
            }

            stock.Remarks = Clean(dto.Remarks);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(ToStock(stock, allocated));
        }

        [HttpDelete("stocks/{id:int}")]
        public async Task<IActionResult> DeleteStock(int id)
        {
            if (!await IsAdminSasAsync()) return Forbid();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var stock = await _db.PannaiReceiptStocks.FirstOrDefaultAsync(s => s.Id == id);
            if (stock is null) return Missing("Receipt stock");
            var allocCount = await _db.PannaiAllocations.AsNoTracking().CountAsync(a => a.StockId == id);
            if (allocCount > 0)
                return Problem409($"Cannot delete stock {stock.StockNo} because it has {allocCount} allocation record(s).");
            _db.PannaiReceiptStocks.Remove(stock);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new { Success = true });
        }

        private static PsStockDto ToStock(PannaiReceiptStock s, int allocated)
        {
            var total = s.ReceiptTo - s.ReceiptFrom + 1;
            return new PsStockDto
            {
                Id = s.Id, StockNo = s.StockNo, FyStartYear = s.FyStartYear, ReceiptCode = s.ReceiptCode, PlanId = s.PlanId,
                PlanLabel = PlanLabel(s.Plan), PlanPrice = s.Plan?.Price ?? 0, ReceiptFrom = s.ReceiptFrom, ReceiptTo = s.ReceiptTo,
                ReceiptsPerBook = s.ReceiptsPerBook, TotalReceipts = total, AllocatedReceipts = allocated, AvailableReceipts = total - allocated,
                CreatedAt = s.CreatedAt, CreatedByName = s.CreatedByName, Remarks = s.Remarks
            };
        }

        private static string PlanLabel(PannaiPlan? p) => p is null ? "" : $"{p.Years} Year{(p.Years > 1 ? "s" : "")} ({p.Issues} Issues)";

        // ================================================================ allocation scope + context

        /// <summary>ADMIN SAS / HOD see every allocation; State MDO / SMM their state from State level
        /// down; RM their regions from RM level down; Office ID its regions (read only); field staff only
        /// their own field allocations.</summary>
        private async Task<IQueryable<PannaiAllocation>> ScopedAllocationsAsync()
        {
            var q = _db.PannaiAllocations.AsNoTracking();
            if (await IsAdminSasAsync() || await IsHodAsync()) return q;
            var me = Uid();
            var stateOk = (IsStateMdo() || IsSmm()) && MyStateId() > 0;
            var state = MyStateId();
            var regions = new HashSet<int>();
            if (IsRm()) regions.UnionWith(MyRegionIds());
            var officeAll = false;
            if (await IsOfficeAsync())
            {
                var office = await OfficeRegionIdsAsync();
                if (office is null) officeAll = true; else regions.UnionWith(office);
            }
            var regionList = regions.ToList();
            return q.Where(a =>
                (officeAll && a.Level >= PannaiLevel.Rm) ||
                (stateOk && a.Level >= PannaiLevel.State && a.StateId == state) ||
                (a.Level >= PannaiLevel.Rm && a.RegionId != null && regionList.Contains(a.RegionId.Value)) ||
                a.ToUserId == me);
        }

        private sealed class AllocContext
        {
            public Dictionary<int, PannaiAllocation> All = new();
            public ILookup<int?, PannaiAllocation> Children = Array.Empty<PannaiAllocation>().ToLookup(a => a.ParentId);
            public Dictionary<int, PannaiReceiptStock> Stocks = new();
            public Dictionary<int, (int Collected, int Verified, int Pending, int Count)> Direct = new();
            public LocationNames Names = new();

            public (int Collected, int Verified, int Pending, int Count) Subtree(int id)
            {
                var own = Direct.GetValueOrDefault(id);
                foreach (var c in Children[id])
                {
                    var s = Subtree(c.Id);
                    own = (own.Collected + s.Collected, own.Verified + s.Verified, own.Pending + s.Pending, own.Count + s.Count);
                }
                return own;
            }
        }

        /// <summary>Loads every allocation of the given stocks (whole trees) plus submission totals, so any
        /// allocation's onward / collected / verified figures are computed from the same snapshot.</summary>
        private async Task<AllocContext> LoadContextAsync(IEnumerable<int> stockIds)
        {
            var ids = stockIds.Distinct().ToList();
            var all = await _db.PannaiAllocations.AsNoTracking().Where(a => ids.Contains(a.StockId)).ToListAsync();
            var allocIds = all.Select(a => a.Id).ToList();
            var subs = await _db.PannaiSubmissions.AsNoTracking().Where(s => allocIds.Contains(s.AllocationId))
                .Select(s => new { s.Id, s.AllocationId, Qty = s.CollectedTo - s.CollectedFrom + 1 })
                .ToListAsync();
            // The actual registered-receipt count per submission (PannaiSubscription rows) - correct for
            // Pending, Clarification, PartiallyVerified and Verified alike, unlike the old
            // ReceivedTo-ReceivedFrom+1 width, which cannot represent a partially verified submission's
            // true verified quantity once a receipt-level exception exists (it also was never right for
            // a submission mid-review with a draft Received range narrower than its true collected one).
            var subIds = subs.Select(s => s.Id).ToList();
            var verifiedCounts = await _db.PannaiSubscriptions.AsNoTracking().Where(x => subIds.Contains(x.SubmissionId))
                .GroupBy(x => x.SubmissionId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
            return new AllocContext
            {
                All = all.ToDictionary(a => a.Id),
                Children = all.ToLookup(a => a.ParentId),
                Stocks = await _db.PannaiReceiptStocks.AsNoTracking().Include(s => s.Plan).Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id),
                Direct = subs.GroupBy(s => s.AllocationId).ToDictionary(g => g.Key, g => (
                    g.Sum(x => x.Qty), g.Sum(x => verifiedCounts.GetValueOrDefault(x.Id)), g.Sum(x => x.Qty - verifiedCounts.GetValueOrDefault(x.Id)), g.Count())),
                Names = await LocationNamesAsync()
            };
        }

        private static string LevelLabel(PannaiLevel l) => l switch
        {
            PannaiLevel.Hod => "ADMIN SAS → HOD MD&CS",
            PannaiLevel.State => "HOD → State MDO",
            PannaiLevel.Rm => "SMM → RM",
            _ => "RM → Field Staff"
        };

        private static PsAllocationDto ToAllocation(PannaiAllocation a, AllocContext ctx)
        {
            ctx.Stocks.TryGetValue(a.StockId, out var stock);
            var total = a.ReceiptTo - a.ReceiptFrom + 1;
            var children = ctx.Children[a.Id].ToList();
            var onward = children.Sum(c => c.ReceiptTo - c.ReceiptFrom + 1);
            var sub = ctx.Subtree(a.Id);
            var perBook = stock?.ReceiptsPerBook ?? 50;
            ctx.All.TryGetValue(a.ParentId ?? 0, out var parent);
            return new PsAllocationDto
            {
                Id = a.Id, AllocationNo = a.AllocationNo, ParentId = a.ParentId, ParentNo = parent?.AllocationNo, Level = a.Level, LevelLabel = LevelLabel(a.Level),
                StockId = a.StockId, ReceiptCode = stock?.ReceiptCode ?? "", FyStartYear = stock?.FyStartYear ?? 0, PlanId = stock?.PlanId ?? 0,
                PlanLabel = PlanLabel(stock?.Plan), PlanPrice = stock?.Plan?.Price ?? 0, ReceiptsPerBook = perBook,
                ToUserId = a.ToUserId, ToName = a.ToName, ToRole = RoleLabel(a.ToRole), StateId = a.StateId, StateName = ctx.Names.State(a.StateId),
                RegionId = a.RegionId, RegionName = ctx.Names.Region(a.RegionId), HqId = a.HqId, HqName = ctx.Names.Hq(a.HqId),
                ReceiptFrom = a.ReceiptFrom, ReceiptTo = a.ReceiptTo, TotalReceipts = total, Books = (int)Math.Ceiling(total / (double)perBook),
                TargetDate = a.TargetDate, DaysLeft = a.TargetDate is DateOnly t ? t.DayNumber - DateOnly.FromDateTime(DateTime.Today).DayNumber : null,
                AllocatedAt = a.AllocatedAt, AllocatedByName = a.AllocatedByName, Remarks = a.Remarks,
                AllocatedOnward = onward, Available = total - onward, Collected = sub.Collected, Verified = sub.Verified,
                PendingVerification = sub.Pending, Pending = total - sub.Collected, SubmissionCount = sub.Count, ChildCount = children.Count,
                ProgressStatus = sub.Collected == 0 ? "Not Started" : sub.Collected >= total ? "Complete" : "In Progress",
                FreeRanges = FreeRanges(a.ReceiptFrom, a.ReceiptTo, children.Select(c => (c.ReceiptFrom, c.ReceiptTo)))
            };
        }

        private static List<PsRange> FreeRanges(int from, int to, IEnumerable<(int From, int To)> used)
        {
            var result = new List<PsRange>();
            var cursor = from;
            foreach (var u in used.OrderBy(u => u.From))
            {
                if (u.From > cursor) result.Add(new PsRange { From = cursor, To = Math.Min(u.From - 1, to) });
                cursor = Math.Max(cursor, u.To + 1);
                if (cursor > to) break;
            }
            if (cursor <= to) result.Add(new PsRange { From = cursor, To = to });
            return result;
        }

        // ================================================================ allocations

        [HttpGet("allocations")]
        public async Task<IActionResult> Allocations([FromQuery] PannaiLevel? level, [FromQuery] bool mine = false, [FromQuery] int? parentId = null)
        {
            var q = await ScopedAllocationsAsync();
            if (level is PannaiLevel l) q = q.Where(a => a.Level == l);
            if (mine) { var me = Uid(); q = q.Where(a => a.ToUserId == me); }
            if (parentId is int p) q = q.Where(a => a.ParentId == p);
            var list = await q.OrderByDescending(a => a.AllocatedAt).ToListAsync();
            var ctx = await LoadContextAsync(list.Select(a => a.StockId));
            return Ok(list.Select(a => ToAllocation(a, ctx)).ToList());
        }

        [HttpGet("allocations/{id:int}")]
        public async Task<IActionResult> Allocation(int id)
        {
            var a = await (await ScopedAllocationsAsync()).FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Missing("Allocation");
            var ctx = await LoadContextAsync(new[] { a.StockId });
            var detail = new PsAllocationDetailDto
            {
                Allocation = ToAllocation(a, ctx),
                Children = ctx.Children[a.Id].OrderBy(c => c.ReceiptFrom).Select(c => ToAllocation(c, ctx)).ToList(),
                Submissions = await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(s => s.AllocationId == id).OrderByDescending(s => s.SubmittedAt))
            };
            // Ancestors are shown only up to what the caller may see anyway (scope check on each).
            var scoped = await ScopedAllocationsAsync();
            var cursor = a.ParentId;
            while (cursor is int pid && ctx.All.TryGetValue(pid, out var parent))
            {
                if (await scoped.AnyAsync(x => x.Id == pid)) detail.Ancestors.Insert(0, ToAllocation(parent, ctx));
                cursor = parent.ParentId;
            }
            if (a.Level == PannaiLevel.State) detail.Proposal = await ProposalDtoAsync(a, ctx);
            return Ok(detail);
        }

        [HttpPost("allocations")]
        public async Task<IActionResult> CreateAllocations([FromBody] PsAllocationBatchDto dto)
        {
            if (dto.Lines is null || dto.Lines.Count == 0) return Bad("Add at least one allocation.");
            if (dto.Lines.Count > 200) return Bad("At most 200 allocations at a time.");
            var me = Uid();
            var myName = await MyNameAsync();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var created = new List<PannaiAllocation>();
            foreach (var (line, index) in dto.Lines.Select((l, i) => (l, i + 1)))
            {
                var prefix = dto.Lines.Count > 1 ? $"Row {index}: " : "";
                if (line.ReceiptFrom <= 0 || line.ReceiptTo < line.ReceiptFrom) return Bad(prefix + "Enter a valid receipt range (From must not be greater than To).");
                if (string.IsNullOrWhiteSpace(line.ToUserId)) return Bad(prefix + "Choose who receives the receipts.");

                var row = new PannaiAllocation
                {
                    AllocationNo = "TMP-" + Guid.NewGuid().ToString("N")[..16], Level = dto.Level, ToUserId = line.ToUserId,
                    ReceiptFrom = line.ReceiptFrom, ReceiptTo = line.ReceiptTo, TargetDate = line.TargetDate,
                    AllocatedByUserId = me, AllocatedByName = myName, Remarks = Clean(line.Remarks)
                };
                int rangeFrom, rangeTo;
                IQueryable<PannaiAllocation> siblings;

                if (dto.Level == PannaiLevel.Hod)
                {
                    if (!await IsAdminSasAsync()) return Forbid();
                    var stock = line.StockId is int sid ? await _db.PannaiReceiptStocks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid) : null;
                    if (stock is null) return Bad(prefix + "Choose the receipt stock.");
                    var target = await _db.Users.AsNoTracking().Where(u => u.Id == line.ToUserId && u.IsActive)
                        .Select(u => new { u.Name, u.UserName, u.Role, RoleAccess = u.Designation != null ? u.Designation.RoleAccess : null }).FirstOrDefaultAsync();
                    if (target is null || !(target.Role == AppRole.MDHOD || RoleAccessPermissions.HasPage(target.RoleAccess, PagePermission.PannaiSeithiHod)))
                        return Bad(prefix + "The receiver must be a HOD MD&CS user.");
                    row.StockId = stock.Id;
                    row.ToName = target.Name ?? target.UserName ?? line.ToUserId;
                    row.ToRole = AppRole.MDHOD;
                    (rangeFrom, rangeTo) = (stock.ReceiptFrom, stock.ReceiptTo);
                    siblings = _db.PannaiAllocations.Where(a => a.Level == PannaiLevel.Hod && a.StockId == stock.Id);
                }
                else
                {
                    var parent = line.ParentId is int pid ? await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == pid) : null;
                    if (parent is null || (int)parent.Level != (int)dto.Level - 1) return Bad(prefix + "Choose the allocation these receipts come from.");
                    row.TargetDate = parent.TargetDate ?? line.TargetDate;
                    var target = await (from e in _db.Employeelogins.AsNoTracking()
                                        join u in _db.Users.AsNoTracking() on e.UserId equals u.Id
                                        where e.UserId == line.ToUserId && e.IsActive && u.IsActive
                                        select new { u.Name, u.UserName, e.Role, e.StateId, e.RegionId, e.HeadquartersId }).ToListAsync();
                    switch (dto.Level)
                    {
                        case PannaiLevel.State:
                            if (!(IsSuper() || (await IsHodAsync() && parent.ToUserId == me))) return Forbid();
                            var tnStateIds = await TamilNaduStateIdsAsync();
                            var smd = target.FirstOrDefault(t => t.Role == AppRole.SMD && t.StateId > 0 && tnStateIds.Contains(t.StateId));
                            if (smd is null) return Bad(prefix + "Pannai Seithi is only for Tamil Nadu. Choose a Tamil Nadu State MDO.");
                            row.ToName = smd.Name ?? smd.UserName ?? line.ToUserId;
                            row.ToRole = AppRole.SMD;
                            row.StateId = smd.StateId;
                            break;
                        case PannaiLevel.Rm:
                            if (!(IsSuper() || (IsSmm() && parent.StateId == MyStateId()))) return Forbid();
                            var proposal = await _db.PannaiRegionProposals.AsNoTracking().Include(p => p.Lines).FirstOrDefaultAsync(p => p.StateAllocationId == parent.Id);
                            if (proposal is null || proposal.Status != PannaiProposalStatus.Finalized)
                                return Problem409("Finalise the State MDO region proposal before allocating to RMs.");
                            var rm = target.FirstOrDefault(t => t.Role == AppRole.RM && t.StateId == parent.StateId);
                            if (rm is null) return Bad(prefix + "The receiver must be an RM of this state.");
                            var regionLine = proposal.Lines.FirstOrDefault(l => l.RegionId == rm.RegionId);
                            if (regionLine?.FinalQty is not int finalQty || finalQty <= 0)
                                return Bad(prefix + "This RM's region has no finalised quantity in the proposal.");
                            var already = await _db.PannaiAllocations.Where(a => a.ParentId == parent.Id && a.RegionId == rm.RegionId).SumAsync(a => (int?)(a.ReceiptTo - a.ReceiptFrom + 1)) ?? 0;
                            if (already + (line.ReceiptTo - line.ReceiptFrom + 1) > finalQty)
                                return Bad(prefix + $"The region's finalised quantity is {finalQty}; {already} already allocated.");
                            row.ToName = rm.Name ?? rm.UserName ?? line.ToUserId;
                            row.ToRole = AppRole.RM;
                            row.StateId = parent.StateId;
                            row.RegionId = rm.RegionId;
                            break;
                        case PannaiLevel.Field:
                            if (!(IsSuper() || (IsRm() && parent.ToUserId == me))) return Forbid();
                            var field = target.FirstOrDefault(t => FieldRoles.Contains(t.Role) && t.RegionId == parent.RegionId);
                            if (field is null) return Bad(prefix + "The receiver must be an MO / RMDO / MDO / JMDO of this region.");
                            row.ToName = field.Name ?? field.UserName ?? line.ToUserId;
                            row.ToRole = field.Role;
                            row.StateId = parent.StateId;
                            row.RegionId = parent.RegionId;
                            row.HqId = field.HeadquartersId > 0 ? field.HeadquartersId : null;
                            break;
                        default:
                            return Bad("Unknown allocation level.");
                    }
                    row.ParentId = parent.Id;
                    row.StockId = parent.StockId;
                    (rangeFrom, rangeTo) = (parent.ReceiptFrom, parent.ReceiptTo);
                    siblings = _db.PannaiAllocations.Where(a => a.ParentId == parent.Id);
                }

                if (line.ReceiptFrom < rangeFrom || line.ReceiptTo > rangeTo)
                    return Bad(prefix + $"Receipts {line.ReceiptFrom} - {line.ReceiptTo} are outside the available range {rangeFrom} - {rangeTo}.");
                var clash = await siblings.Where(a => a.ReceiptFrom <= line.ReceiptTo && line.ReceiptFrom <= a.ReceiptTo)
                    .Select(a => new { a.AllocationNo, a.ReceiptFrom, a.ReceiptTo }).FirstOrDefaultAsync();
                if (clash != null)
                    return Problem409(prefix + $"Receipts {line.ReceiptFrom} - {line.ReceiptTo} overlap {clash.AllocationNo} ({clash.ReceiptFrom} - {clash.ReceiptTo}).");

                _db.PannaiAllocations.Add(row);
                await _db.SaveChangesAsync();
                row.AllocationNo = $"PSA{row.Id:D5}";
                await _db.SaveChangesAsync();
                created.Add(row);
            }
            await tx.CommitAsync();
            var ctx = await LoadContextAsync(created.Select(c => c.StockId));
            return Ok(created.Select(c => ToAllocation(ctx.All[c.Id], ctx)).ToList());
        }

        // ================================================================ State MDO proposal -> SMM final

        [HttpGet("proposals/{stateAllocationId:int}")]
        public async Task<IActionResult> Proposal(int stateAllocationId)
        {
            var a = await (await ScopedAllocationsAsync()).FirstOrDefaultAsync(x => x.Id == stateAllocationId && x.Level == PannaiLevel.State);
            if (a is null) return Missing("State allocation");
            var ctx = await LoadContextAsync(new[] { a.StockId });
            return Ok(await ProposalDtoAsync(a, ctx));
        }

        private async Task<PsProposalDto> ProposalDtoAsync(PannaiAllocation stateAllocation, AllocContext ctx)
        {
            var p = await _db.PannaiRegionProposals.AsNoTracking().Include(x => x.Lines).FirstOrDefaultAsync(x => x.StateAllocationId == stateAllocation.Id);
            // Only the 6 approved Tamil Nadu sales regions, in the approved order - not every row in the
            // Regions table for this state (which also holds the state-level "Tamil Nadu" placeholder,
            // an inactive "SAST" row, and stray test regions like "Dindugal"/"testregion").
            var regions = ctx.Names.Regions.Where(r => r.Value.StateId == stateAllocation.StateId && r.Value.Code != null && ApprovedTnRegionCodes.Contains(r.Value.Code))
                .OrderBy(r => Array.IndexOf(ApprovedTnRegionCodes, r.Value.Code!)).ToList();
            var toRm = ctx.Children[stateAllocation.Id].Where(c => c.RegionId != null).GroupBy(c => c.RegionId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(c => c.ReceiptTo - c.ReceiptFrom + 1));
            return new PsProposalDto
            {
                Id = p?.Id ?? 0, StateAllocationId = stateAllocation.Id, StateAllocationNo = stateAllocation.AllocationNo,
                StateTotal = stateAllocation.ReceiptTo - stateAllocation.ReceiptFrom + 1, Status = p?.Status ?? PannaiProposalStatus.Draft,
                CreatedByName = p?.CreatedByName ?? "", SubmittedAt = p?.SubmittedAt, FinalizedByName = p?.FinalizedByName, FinalizedAt = p?.FinalizedAt, Remarks = p?.Remarks,
                Lines = regions.Select(r =>
                {
                    var line = p?.Lines.FirstOrDefault(l => l.RegionId == r.Key);
                    return new PsProposalLineDto { RegionId = r.Key, RegionName = r.Value.Name, ProposedQty = line?.ProposedQty ?? 0, FinalQty = line?.FinalQty, AllocatedToRm = toRm.GetValueOrDefault(r.Key) };
                }).ToList()
            };
        }

        /// <summary>State MDO saves (and optionally submits) the region-wise split of its state allocation.</summary>
        [HttpPut("proposals/{stateAllocationId:int}")]
        public async Task<IActionResult> SaveProposal(int stateAllocationId, [FromBody] PsProposalSaveDto dto, [FromQuery] bool submit = false)
        {
            var a = await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == stateAllocationId && x.Level == PannaiLevel.State);
            if (a is null) return Missing("State allocation");
            if (!(IsSuper() || (IsStateMdo() && a.ToUserId == Uid()))) return Forbid();
            var error = await ValidateProposalLinesAsync(a, dto.Lines);
            if (error != null) return Bad(error);
            if (submit && dto.Lines.Sum(l => l.Qty) <= 0) return Bad("Propose a quantity for at least one region.");

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var p = await _db.PannaiRegionProposals.Include(x => x.Lines).FirstOrDefaultAsync(x => x.StateAllocationId == a.Id);
            if (p is { Status: not PannaiProposalStatus.Draft }) return Problem409("This proposal has already been submitted to SMM.");
            if (p is null)
            {
                p = new PannaiRegionProposal { StateAllocationId = a.Id, CreatedByUserId = Uid(), CreatedByName = await MyNameAsync() };
                _db.PannaiRegionProposals.Add(p);
            }
            p.Remarks = Clean(dto.Remarks);
            // Only replace lines for the region IDs submitted here (the 6 approved regions, enforced by
            // ValidateProposalLinesAsync above) - a blanket Clear() would also silently wipe any line
            // belonging to a region the page doesn't submit, which is not this save's business.
            var submittedIds = dto.Lines.Select(l => l.RegionId).ToHashSet();
            foreach (var stale in p.Lines.Where(l => submittedIds.Contains(l.RegionId)).ToList()) p.Lines.Remove(stale);
            foreach (var l in dto.Lines.Where(l => l.Qty > 0)) p.Lines.Add(new PannaiRegionProposalLine { RegionId = l.RegionId, ProposedQty = l.Qty });
            if (submit) { p.Status = PannaiProposalStatus.Submitted; p.SubmittedAt = DateTime.UtcNow; }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            var ctx = await LoadContextAsync(new[] { a.StockId });
            return Ok(await ProposalDtoAsync(a, ctx));
        }

        /// <summary>SMM reviews the submitted proposal, may change each region's quantity, and finalises.</summary>
        [HttpPost("proposals/{stateAllocationId:int}/finalize")]
        public async Task<IActionResult> FinalizeProposal(int stateAllocationId, [FromBody] PsProposalSaveDto dto)
        {
            var a = await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == stateAllocationId && x.Level == PannaiLevel.State);
            if (a is null) return Missing("State allocation");
            if (!(IsSuper() || (IsSmm() && a.StateId == MyStateId()))) return Forbid();
            var error = await ValidateProposalLinesAsync(a, dto.Lines);
            if (error != null) return Bad(error);
            if (dto.Lines.Sum(l => l.Qty) <= 0) return Bad("Enter a final quantity for at least one region.");

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(AllocationLockKey);
            var p = await _db.PannaiRegionProposals.Include(x => x.Lines).FirstOrDefaultAsync(x => x.StateAllocationId == a.Id);
            if (p is null || p.Status == PannaiProposalStatus.Draft) return Problem409("The State MDO has not submitted a proposal yet.");
            if (p.Status == PannaiProposalStatus.Finalized) return Problem409("This proposal is already finalised.");
            foreach (var input in dto.Lines)
            {
                var line = p.Lines.FirstOrDefault(l => l.RegionId == input.RegionId);
                if (line is null)
                {
                    if (input.Qty <= 0) continue;
                    line = new PannaiRegionProposalLine { RegionId = input.RegionId, ProposedQty = 0 };
                    p.Lines.Add(line);
                }
                line.FinalQty = Math.Max(0, input.Qty);
            }
            foreach (var line in p.Lines.Where(l => l.FinalQty is null)) line.FinalQty = 0;
            p.Status = PannaiProposalStatus.Finalized;
            p.FinalizedAt = DateTime.UtcNow;
            p.FinalizedByUserId = Uid();
            p.FinalizedByName = await MyNameAsync();
            if (!string.IsNullOrWhiteSpace(dto.Remarks)) p.Remarks = Clean(dto.Remarks);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            var ctx = await LoadContextAsync(new[] { a.StockId });
            return Ok(await ProposalDtoAsync(a, ctx));
        }

        private async Task<string?> ValidateProposalLinesAsync(PannaiAllocation stateAllocation, List<PsProposalLineInput>? lines)
        {
            if (lines is null) return "Enter the region quantities.";
            if (lines.Any(l => l.Qty < 0)) return "Quantities cannot be negative.";
            if (lines.GroupBy(l => l.RegionId).Any(g => g.Count() > 1)) return "Each region can appear only once.";
            var ids = lines.Select(l => l.RegionId).ToList();
            var valid = await _db.Regions.AsNoTracking()
                .Where(r => ids.Contains(r.Id) && r.StateId == stateAllocation.StateId && r.IsActive && r.RegionCode != null && ApprovedTnRegionCodes.Contains(r.RegionCode))
                .CountAsync();
            if (valid != ids.Count) return "Every region must be one of the approved Tamil Nadu sales regions.";
            var total = stateAllocation.ReceiptTo - stateAllocation.ReceiptFrom + 1;
            if (lines.Sum(l => l.Qty) > total) return $"The regions add up to {lines.Sum(l => l.Qty)}, more than the state's {total} receipts.";
            return null;
        }

        // ================================================================ shared

        private string UploadsRoot() => Path.GetFullPath(Path.Combine(_env.ContentRootPath, "Uploads"));

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string SafeName(string fileName)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var ch in Path.GetFileName(fileName)) sb.Append(invalid.Contains(ch) || ch == ' ' ? '_' : ch);
            var safe = sb.ToString();
            return safe.Length > 80 ? safe[^80..] : safe;
        }
    }
}
