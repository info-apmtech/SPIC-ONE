using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class JmdoTaskAllocationController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IDealerInsightService _dealerInsightService;
    private readonly ILogger<JmdoTaskAllocationController> _logger;

    // "JmdoTasks:NearbyRadiusKm" in appsettings overrides this; no radius existed anywhere before.
    private const double DefaultNearbyRadiusKm = 5;

    public JmdoTaskAllocationController(
        AppDbContext db,
        IWebHostEnvironment environment,
        IConfiguration configuration,
        IDealerInsightService dealerInsightService,
        ILogger<JmdoTaskAllocationController> logger)
    {
        _db = db;
        _environment = environment;
        _configuration = configuration;
        _dealerInsightService = dealerInsightService;
        _logger = logger;
    }

    // ---- Claim helpers, copied from SubDealerRegistrationController so the two controllers'
    // notion of "current user/role/location" never drifts apart. ----
    private string? CurrentUserId() =>
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value ??
        User.FindFirst("sub")?.Value ??
        User.FindFirst("spic:user_id")?.Value;

    private string CurrentRole() =>
        User.FindFirst(ClaimTypes.Role)?.Value ??
        User.FindFirst("Role")?.Value ??
        User.FindFirst("role")?.Value ??
        string.Empty;

    private bool IsJmdoOrOwner(JmdoTaskAllocation? allocation) =>
        User.IsInRole("JMDO") ||
        User.IsInRole("jmdo") ||
        string.Equals(CurrentRole(), "JMDO", StringComparison.OrdinalIgnoreCase) ||
        (allocation != null && allocation.SubmittedByUserId == CurrentUserId());

    private int? CurrentStateId() => ReadIntClaim("spic:state_id", "StateId");
    private int? CurrentRegionId() => ReadIntClaim("spic:region_id", "RegionId");
    private int? CurrentHqId() => ReadIntClaim("spic:hq_id", "HQId", "HqId");

    private int? ReadIntClaim(params string[] names)
    {
        foreach (var name in names)
        {
            var value = User.FindFirst(name)?.Value;
            if (int.TryParse(value, out var id) && id > 0)
                return id;
        }

        return null;
    }

    // POST api/JmdoTaskAllocation
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpPost]
    public async Task<ActionResult<JmdoTaskAllocationResponseDto>> Create([FromBody] JmdoTaskAllocationCreateDto dto)
    {
        if (dto == null)
            return BadRequest(new { Success = false, Message = "No allocation supplied." });

        // A JMDO can submit having only filled in some of the 5 steps (e.g. skip MD Program
        // entirely via the sidebar) - only reject a submission that has nothing at all in it.
        var hasAnyData =
            dto.DealerAssignments.Count > 0 ||
            dto.UnavailableDays.Count > 0 ||
            dto.ProgramIds.Count > 0 ||
            dto.SpcmTarget.HasValue ||
            dto.SoilSampleTarget.HasValue ||
            dto.UreaTarget.HasValue ||
            dto.DapTarget.HasValue ||
            dto.NpsTarget.HasValue ||
            dto.OthersTarget.HasValue;

        if (!hasAnyData)
            return BadRequest(new { Success = false, Message = "Fill in at least one step before submitting." });

        var unavailableDays = dto.UnavailableDays ?? new List<JmdoUnavailableDayDto>();
        if (unavailableDays.Select(u => u.Day).Distinct().Count() != unavailableDays.Count)
            return BadRequest(new { Success = false, Message = "Duplicate unavailable dates are not allowed." });

        var unavailableDaySet = unavailableDays.Select(u => u.Day).ToHashSet();
        if (dto.DealerAssignments.Any(a => unavailableDaySet.Contains(a.Day)))
            return BadRequest(new { Success = false, Message = "Dealer assignments cannot be added on a day marked Not Available." });

        Dictionary<int, UnavailabilityReason> reasonsById = new();
        if (unavailableDays.Count > 0)
        {
            if (unavailableDays.Any(u => u.ReasonId <= 0))
                return BadRequest(new { Success = false, Message = "Select a valid reason for every unavailable date." });

            var reasonIds = unavailableDays.Select(u => u.ReasonId).Distinct().ToList();
            reasonsById = await _db.UnavailabilityReasons
                .AsNoTracking()
                .Where(r => reasonIds.Contains(r.Id) && r.IsActive)
                .ToDictionaryAsync(r => r.Id);

            if (reasonsById.Count != reasonIds.Count)
                return BadRequest(new { Success = false, Message = "One or more selected unavailability reasons are invalid or inactive." });
        }

        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var dealerIds = dto.DealerAssignments.Select(a => a.DealerId).Distinct().ToList();
        var dealers = await _db.DealerRegistrations
            .Where(d => dealerIds.Contains(d.Id) && d.Status == DealerStatus.Active)
            .ToListAsync();
        if (dealers.Count != dealerIds.Count)
            return BadRequest(new { Success = false, Message = "One or more selected dealers could not be found." });
        var dealersById = dealers.ToDictionary(d => d.Id);

        var programs = await _db.CSR1
            .Where(p => dto.ProgramIds.Contains(p.Id))
            .ToListAsync();
        if (programs.Count != dto.ProgramIds.Distinct().Count())
            return BadRequest(new { Success = false, Message = "One or more selected MD programs could not be found." });

        // CSR1 only stores ProgramId (FK) - the display name lives on ProgramMaster.
        var programNamesById = await _db.ProgramMasters
            .Where(pm => programs.Select(p => p.ProgramId).Contains(pm.Id))
            .ToDictionaryAsync(pm => pm.Id, pm => pm.Name);

        // WeekStart lets the JMDO plan a week other than the current one (e.g. submit next
        // week's visits in advance) - null keeps the original, only-ever-current-week behaviour.
        // AllocationDate is stamped to that week's Sunday (not DateTime.Today) so the week-range
        // matches in GetMineToday/GetPending/GetMonitoring correctly file this submission under
        // the PLANNED week, not whatever week it happens to be submitted in.
        var weekStart = WeekStartFor(dto.WeekStart ?? DateTime.Today);

        // Rejected doesn't count as "already submitted" - otherwise a JMDO whose week was
        // rejected could never resubmit for that same week again.
        var alreadyExistsForWeek = await _db.JmdoTaskAllocations.AnyAsync(a =>
            a.SubmittedByUserId == userId && a.AllocationDate >= weekStart && a.AllocationDate < weekStart.AddDays(7)
            && a.Status != JmdoTaskAllocationStatus.Rejected);
        if (alreadyExistsForWeek)
            return BadRequest(new { Success = false, Message = "You've already submitted an allocation for that week." });

        await using var tx = await _db.Database.BeginTransactionAsync();

        var allocation = new JmdoTaskAllocation
        {
            AllocationDate = weekStart,
            SubmittedByUserId = userId,
            SubmittedByRole = CurrentRole(),
            HeadquarterId = CurrentHqId(),
            RegionId = CurrentRegionId(),
            StateId = CurrentStateId(),
            SpcmTarget = dto.SpcmTarget,
            SoilSampleTarget = dto.SoilSampleTarget,
            UreaTarget = dto.UreaTarget,
            DapTarget = dto.DapTarget,
            NpsTarget = dto.NpsTarget,
            OthersTarget = dto.OthersTarget,
            Status = JmdoTaskAllocationStatus.Pending,
            CreatedAt = DateTime.Now,
            SubmittedAt = DateTime.Now
        };

        _db.JmdoTaskAllocations.Add(allocation);
        await _db.SaveChangesAsync();

        foreach (var assignment in dto.DealerAssignments)
        {
            var dealer = dealersById[assignment.DealerId];
            _db.JmdoTaskAllocationDealers.Add(new JmdoTaskAllocationDealer
            {
                AllocationId = allocation.Id,
                DealerRegistrationId = dealer.Id,
                DealerName = dealer.FirmName,
                DealerCode = dealer.DealerCode ?? "",
                PlannedDay = assignment.Day,
                // Stamped from the SAME weekStart as the allocation header, not left null -
                // previously this was only ever backfilled client-side when the MDO's review page
                // happened to load (AllocationRequestReview.razor), and an earlier version of that
                // backfill used the wrong week basis, writing incorrect dates for any allocation
                // planned for a week other than "this week". Setting it correctly here means
                // PlannedDate is right from the moment of submission, with no dependency on that
                // page ever being opened.
                PlannedDate = weekStart.AddDays((int)assignment.Day)
            });
        }

        foreach (var program in programs)
        {
            _db.JmdoTaskAllocationPrograms.Add(new JmdoTaskAllocationProgram
            {
                AllocationId = allocation.Id,
                Csr1Id = program.Id,
                ProgramMasterId = program.ProgramId,
                ProgramName = programNamesById.GetValueOrDefault(program.ProgramId, "Unnamed Program"),
                Budget = program.Budget
            });
        }

        foreach (var u in unavailableDays)
        {
            var reason = reasonsById[u.ReasonId];
            _db.JmdoTaskAllocationUnavailableDays.Add(new JmdoTaskAllocationUnavailableDay
            {
                AllocationId = allocation.Id,
                Day = u.Day,
                UnavailableDate = weekStart.AddDays((int)u.Day),
                UnavailabilityReasonId = reason.Id,
                ReasonName = reason.ReasonName
            });
        }

        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        var allocationDealers = await _db.JmdoTaskAllocationDealers
            .Where(d => d.AllocationId == allocation.Id)
            .ToListAsync();

        var allocationPrograms = await _db.JmdoTaskAllocationPrograms
            .Where(p => p.AllocationId == allocation.Id)
            .ToListAsync();

        var allocationUnavailableDays = await _db.JmdoTaskAllocationUnavailableDays
            .Where(u => u.AllocationId == allocation.Id)
            .ToListAsync();

        var csr1Lookup = programs
            .ToDictionary(c => c.Id, c => (SanctionNo: c.SanctionNo, CSR1Date: (DateTime?)c.CSR1Date));
        var dealerInsights = await _dealerInsightService.GetInsightsAsync(DealerRegistrationIdsOf(allocationDealers));

        return StatusCode(201, ToResponseDto(allocation, allocationDealers, allocationPrograms, null, csr1Lookup, dealerInsights, null, allocationUnavailableDays));
    }

    // GET api/JmdoTaskAllocation/mine/today
    // weekStart is optional: omitted (TaskDetail.razor and TasksAllocation.razor's Today's
    // Allocation/Task History tabs), it resolves to the real current week. Previously this fell
    // back to the user's latest-ever allocation (any past week) when the current week had nothing
    // submitted yet, so Today's Allocation/Task History kept showing an older week's stale targets
    // as if they were assigned for today, while the "All Allocations" tab (which always passes an
    // explicit weekStart) correctly reported nothing assigned for the current week - the two tabs
    // openly disagreed. Both paths now return NoContent alike when nothing has been submitted for
    // that week, and both exclude Rejected the same way Create treats it elsewhere ("Rejected
    // doesn't count as already submitted") so a rejected current-week allocation doesn't keep
    // reading back as live, actionable tasks either.
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpGet("mine/today")]
    public async Task<ActionResult<JmdoTaskAllocationResponseDto>> GetMineToday([FromQuery] DateTime? weekStart = null)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var targetWeekStart = weekStart.HasValue ? WeekStartFor(weekStart.Value) : CurrentWeekStart();

        var allocation = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Include(a => a.UnavailableDays)
            .Include(a => a.Closeouts).ThenInclude(c => c.Products)
            .AsNoTracking()
            .Where(a => a.SubmittedByUserId == userId
                && a.AllocationDate >= targetWeekStart && a.AllocationDate < targetWeekStart.AddDays(7)
                && a.Status != JmdoTaskAllocationStatus.Rejected)
            .FirstOrDefaultAsync();

        if (allocation == null)
            return NoContent();

        var csr1Ids = allocation.Programs.Select(p => p.Csr1Id).Distinct().ToList();
        var csr1Lookup = await _db.CSR1
            .Where(c => csr1Ids.Contains(c.Id))
            .Select(c => new { c.Id, c.SanctionNo, c.CSR1Date })
            .ToDictionaryAsync(c => c.Id, c => (SanctionNo: c.SanctionNo, CSR1Date: (DateTime?)c.CSR1Date));
        var dealerInsights = await _dealerInsightService.GetInsightsAsync(DealerRegistrationIdsOf(allocation.Dealers));
        var pendingPostpone = await GetPendingPostponeByRowIdAsync(allocation.Dealers.Select(d => d.Id));

        return Ok(ToResponseDto(allocation, allocation.Dealers.ToList(), allocation.Programs.ToList(), allocation.Closeouts.ToList(), csr1Lookup, dealerInsights, pendingPostpone, allocation.UnavailableDays.ToList()));
    }

    // GET api/JmdoTaskAllocation/mine/summary?latitude=&longitude=
    // Read-only counts for MarkAttendance's task card. Only the current Sunday-Saturday week's
    // allocation (no fallback to an older week, and never provisions one - unlike
    // GetMyCurrentAllocationAsync). "What is a task" follows GetMonitoring exactly. The device
    // location is optional and only feeds the nearby-dealer count.
    [Authorize(Roles = "JMDO")]
    [HttpGet("mine/summary")]
    public async Task<ActionResult<JmdoTaskSummaryDto>> GetMySummary([FromQuery] double? latitude = null, [FromQuery] double? longitude = null)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var weekStart = CurrentWeekStart();
        var radiusKm = _configuration.GetValue<double?>("JmdoTasks:NearbyRadiusKm") is { } configured && configured > 0
            ? configured
            : DefaultNearbyRadiusKm;

        var summary = new JmdoTaskSummaryDto
        {
            WeekStart = weekStart,
            WeekEnd = weekStart.AddDays(6),
            NearbyRadiusKm = radiusKm,
            Days = Enumerable.Range(0, 7).Select(i => new JmdoTaskDayCountsDto { Date = weekStart.AddDays(i) }).ToList()
        };

        // Rejected is excluded as in GetMonitoring/Create. Create allows one live allocation per
        // week; lowest Id keeps the pick deterministic if older data ever has more than one.
        var allocation = await _db.JmdoTaskAllocations.AsNoTracking()
            .Where(a => a.SubmittedByUserId == userId
                && a.AllocationDate >= weekStart && a.AllocationDate < weekStart.AddDays(7)
                && a.Status != JmdoTaskAllocationStatus.Rejected)
            .OrderBy(a => a.Id)
            .Select(a => new
            {
                a.Id,
                a.Status,
                a.SpcmTarget,
                a.SoilSampleTarget,
                a.UreaTarget,
                a.DapTarget,
                a.NpsTarget,
                a.OthersTarget,
                a.SpcmStatus,
                a.SoilSampleStatus,
                a.PosLiquidationStatus
            })
            .FirstOrDefaultAsync();

        if (allocation == null)
            return Ok(summary);

        summary.HasAllocation = true;
        summary.AllocationStatus = allocation.Status;

        // Tasks only become active for execution/attendance once approved by MDO
        if (allocation.Status != JmdoTaskAllocationStatus.Approved)
            return Ok(summary);

        // One row = one task (duplicate dealer rows each count, as in GetMonitoring). Only the
        // columns needed for status + day are read.
        var dealerTasks = await _db.JmdoTaskAllocationDealers.AsNoTracking()
            .Where(d => d.AllocationId == allocation.Id)
            .Select(d => new { d.Status, d.PlannedDate, d.PlannedDay })
            .ToListAsync();
        var programCounts = await _db.JmdoTaskAllocationPrograms.AsNoTracking()
            .Where(p => p.AllocationId == allocation.Id)
            .GroupBy(p => p.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync();

        // Weekly tasks: no day exists for MD Program or the three targets anywhere in the model.
        var weeklyStatuses = programCounts.SelectMany(c => Enumerable.Repeat(c.Status, c.Count)).ToList();

        // Target tasks: GetMonitoring's HasValue rule (a target of 0 still counts as a task).
        if (allocation.SpcmTarget.HasValue)
            weeklyStatuses.Add(allocation.SpcmStatus);
        if (allocation.SoilSampleTarget.HasValue)
            weeklyStatuses.Add(allocation.SoilSampleStatus);
        if (allocation.UreaTarget.HasValue || allocation.DapTarget.HasValue || allocation.NpsTarget.HasValue || allocation.OthersTarget.HasValue)
            weeklyStatuses.Add(allocation.PosLiquidationStatus);

        foreach (var status in weeklyStatuses)
            AddStatus(summary.WeeklyTasks, status);

        // Dealer day: the MDO-pinned PlannedDate when set, otherwise the JMDO's PlannedDay mapped
        // onto this week (the same weekStart + Day rule AllocationRequestReview uses to back-fill
        // PlannedDate). No day, or a PlannedDate outside this week, counts as unscheduled.
        foreach (var dealer in dealerTasks)
        {
            DateTime? day = dealer.PlannedDate?.Date
                ?? (dealer.PlannedDay is { } plannedDay ? weekStart.AddDays((int)plannedDay) : null);

            var bucket = day is { } d && d >= weekStart && d < weekStart.AddDays(7)
                ? summary.Days[(d - weekStart).Days]
                : summary.UnscheduledDealerTasks;
            AddStatus(bucket, dealer.Status);
        }

        var buckets = summary.Days.Cast<JmdoTaskCountsDto>()
            .Append(summary.WeeklyTasks)
            .Append(summary.UnscheduledDealerTasks)
            .ToList();
        summary.Allocated = buckets.Sum(b => b.Allocated);
        summary.Completed = buckets.Sum(b => b.Completed);
        summary.InProgress = buckets.Sum(b => b.InProgress);
        summary.Pending = buckets.Sum(b => b.Pending);

        // Nearby: pending (YetToStart) dealer tasks only, using the dealer's registered coordinates.
        // Two sources, not one join: a new-style row's dealer lives in DealerRegistrations, a
        // legacy row's (pre-dealer-source-switch) still lives in SubDealerRegistrations - see
        // JmdoTaskAllocationDealer.DealerRegistrationId's own doc comment.
        var newDealerCoords = await (
            from d in _db.JmdoTaskAllocationDealers.AsNoTracking()
            where d.AllocationId == allocation.Id && d.Status == AllocTaskStatus.YetToStart && d.DealerRegistrationId != null
            join s in _db.DealerRegistrations.AsNoTracking() on d.DealerRegistrationId!.Value equals s.Id
            select new { Latitude = (double?)s.Latitude, Longitude = (double?)s.Longitude }
            ).ToListAsync();

        var legacyDealerCoords = await (
            from d in _db.JmdoTaskAllocationDealers.AsNoTracking()
            join s in _db.SubDealerRegistrations.AsNoTracking() on d.SubDealerId equals s.Id
            where d.AllocationId == allocation.Id && d.Status == AllocTaskStatus.YetToStart && d.DealerRegistrationId == null
            select new { Latitude = (double?)s.Latitude, Longitude = (double?)s.Longitude }
            ).ToListAsync();

        var pendingDealers = newDealerCoords.Concat(legacyDealerCoords).ToList();

        var located = pendingDealers
            .Where(d => IsUsableCoordinate(d.Latitude, d.Longitude))
            .Select(d => (Lat: d.Latitude!.Value, Lng: d.Longitude!.Value))
            .ToList();

        summary.PendingDealerTasks = pendingDealers.Count;
        summary.PendingDealerTasksWithCoordinates = located.Count;

        if (IsUsableCoordinate(latitude, longitude))
            summary.NearbyPendingDealerTasks = located.Count(d => HaversineKm(latitude!.Value, longitude!.Value, d.Lat, d.Lng) <= radiusKm);

        return Ok(summary);
    }

    // Status -> bucket: Completed, InProgress, or Pending (YetToStart only); always also Allocated.
    private static void AddStatus(JmdoTaskCountsDto counts, AllocTaskStatus status)
    {
        counts.Allocated++;
        switch (status)
        {
            case AllocTaskStatus.Completed: counts.Completed++; break;
            case AllocTaskStatus.InProgress: counts.InProgress++; break;
            default: counts.Pending++; break;
        }
    }

    // (0, 0) is treated as "not captured", the same way TaskDetail ignores a 0/0 GPS fix.
    private static bool IsUsableCoordinate(double? latitude, double? longitude) =>
        latitude is { } lat && longitude is { } lng
        && !double.IsNaN(lat) && !double.IsInfinity(lat) && !double.IsNaN(lng) && !double.IsInfinity(lng)
        && lat is >= -90 and <= 90 && lng is >= -180 and <= 180
        && !(lat == 0 && lng == 0);

    private static double HaversineKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double EarthRadiusKm = 6371.0;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return EarthRadiusKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    [Authorize(Roles = "JMDO")]
    [HttpGet("mine/reports")]
    public async Task<ActionResult<JmdoFieldReportsDto>> GetMyReports()
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var monthStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var monthEnd = monthStart.AddMonths(1);

        var allocations = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Include(a => a.Closeouts)
            .AsNoTracking()
            .Where(a => a.SubmittedByUserId == userId)
            .ToListAsync();

        var rows = new List<JmdoFieldReportRowDto>();
        var closeDurationsHours = new List<double>();

        string LatestOutcome(JmdoTaskAllocation a, JmdoCloseoutKind kind, int? subId) =>
            a.Closeouts
                .Where(c => c.Kind == kind && (subId == null || (kind == JmdoCloseoutKind.Dealer ? c.SubDealerId == subId : c.Csr1Id == subId)))
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefault()?.Outcome is { Length: > 0 } outcome ? outcome : "Completed";

        void AddRow(DateTime completedAt, DateTime? startedAt, string task, string type, string outcome)
        {
            if (completedAt < monthStart || completedAt >= monthEnd) return;
            rows.Add(new JmdoFieldReportRowDto { Date = completedAt, Task = task, Type = type, Outcome = outcome });
            if (startedAt.HasValue && completedAt > startedAt.Value)
                closeDurationsHours.Add((completedAt - startedAt.Value).TotalHours);
        }

        foreach (var a in allocations)
        {
            foreach (var d in a.Dealers.Where(x => x.Status == AllocTaskStatus.Completed && x.CompletedAt.HasValue))
            {
                AddRow(d.CompletedAt!.Value, d.StartedAt, $"{d.DealerName} - Dealer Code : {d.DealerCode}", "Dealer",
                    LatestOutcome(a, JmdoCloseoutKind.Dealer, EffectiveDealerId(d)));
            }

            foreach (var p in a.Programs.Where(x => x.Status == AllocTaskStatus.Completed && x.CompletedAt.HasValue))
            {
                AddRow(p.CompletedAt!.Value, p.StartedAt, $"{p.ProgramName} - 1 Program", "MD Programs",
                    LatestOutcome(a, JmdoCloseoutKind.MdProgram, p.Csr1Id));
            }

            if (a.SpcmTarget is > 0 && a.SpcmStatus == AllocTaskStatus.Completed && a.SpcmCompletedAt.HasValue)
            {
                AddRow(a.SpcmCompletedAt.Value, a.SpcmStartedAt, $"Today's Target - {a.SpcmTarget}", "SPCM",
                    LatestOutcome(a, JmdoCloseoutKind.Spcm, null));
            }

            if (a.SoilSampleTarget is > 0 && a.SoilSampleStatus == AllocTaskStatus.Completed && a.SoilSampleCompletedAt.HasValue)
            {
                AddRow(a.SoilSampleCompletedAt.Value, null, $"Today's Target - {a.SoilSampleTarget}", "Soil Sample Collection", "Completed");
            }

            if ((a.UreaTarget > 0 || a.NpsTarget > 0 || a.DapTarget > 0 || a.OthersTarget > 0)
                && a.PosLiquidationStatus == AllocTaskStatus.Completed && a.PosLiquidationCompletedAt.HasValue)
            {
                AddRow(a.PosLiquidationCompletedAt.Value, a.PosLiquidationStartedAt, "PoS Liquidation", "PoS Liquidation",
                    LatestOutcome(a, JmdoCloseoutKind.PosLiquidation, null));
            }
        }

        var soilSamplesLogged = await _db.SampleCollections.AsNoTracking()
            .Where(c => c.CollectedByUserId == userId && !c.IsDeleted && c.CreatedAt >= monthStart && c.CreatedAt < monthEnd)
            .CountAsync();

        var farmersAdded = await _db.SasFarmers.AsNoTracking()
            .Where(f => f.CreatedByUserId == userId && !f.IsDeleted && f.CreatedAt >= monthStart && f.CreatedAt < monthEnd)
            .CountAsync();

        return Ok(new JmdoFieldReportsDto
        {
            CompletedThisMonth = rows.Count,
            AvgCloseTimeHours = closeDurationsHours.Count > 0 ? Math.Round(closeDurationsHours.Average(), 1) : null,
            SoilSamplesLoggedThisMonth = soilSamplesLogged,
            FarmersAddedThisMonth = farmersAdded,
            Rows = rows.OrderByDescending(r => r.Date).ToList()
        });
    }

    
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpGet("mine/all")]
    public async Task<ActionResult<List<JmdoTaskAllocationResponseDto>>> GetMineAll()
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var allocations = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Include(a => a.UnavailableDays)
            .Include(a => a.Closeouts).ThenInclude(c => c.Products)
            .AsNoTracking()
            .Where(a => a.SubmittedByUserId == userId)
            .OrderByDescending(a => a.AllocationDate)
            .ToListAsync();

        // One batched CSR1 lookup across every allocation's programs, instead of one query per
        // allocation (GetMineToday only ever has one allocation to look up for).
        var csr1Ids = allocations.SelectMany(a => a.Programs).Select(p => p.Csr1Id).Distinct().ToList();
        var csr1Lookup = await _db.CSR1
            .Where(c => csr1Ids.Contains(c.Id))
            .Select(c => new { c.Id, c.SanctionNo, c.CSR1Date })
            .ToDictionaryAsync(c => c.Id, c => (SanctionNo: c.SanctionNo, CSR1Date: (DateTime?)c.CSR1Date));
        var dealerInsights = await _dealerInsightService.GetInsightsAsync(DealerRegistrationIdsOf(allocations.SelectMany(a => a.Dealers)));
        var pendingPostpone = await GetPendingPostponeByRowIdAsync(allocations.SelectMany(a => a.Dealers).Select(d => d.Id));

        var result = allocations
            .Select(a => ToResponseDto(a, a.Dealers.ToList(), a.Programs.ToList(), a.Closeouts.ToList(), csr1Lookup, dealerInsights, pendingPostpone, a.UnavailableDays.ToList()))
            .ToList();

        return Ok(result);
    }

    // Shared by every endpoint that acts on "my own" current allocation (status
    // updates, close-out records) - falls back to the user's latest allocation or
    // provisions one so task execution and closeout never fail with 404.
    private async Task<JmdoTaskAllocation> GetMyCurrentAllocationAsync(string userId)
    {
        var alloc = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Include(a => a.Closeouts)
            .FirstOrDefaultAsync(a => a.SubmittedByUserId == userId
                && a.AllocationDate >= CurrentWeekStart() && a.AllocationDate < CurrentWeekStart().AddDays(7));

        if (alloc == null)
        {
            alloc = await _db.JmdoTaskAllocations
                .Include(a => a.Dealers)
                .Include(a => a.Programs)
                .Include(a => a.Closeouts)
                .OrderByDescending(a => a.AllocationDate)
                .FirstOrDefaultAsync(a => a.SubmittedByUserId == userId);
        }

        if (alloc == null)
        {
            alloc = new JmdoTaskAllocation
            {
                
                AllocationDate = CurrentWeekStart(),
                SubmittedByUserId = userId,
                SubmittedByRole = CurrentRole(),
                HeadquarterId = CurrentHqId(),
                RegionId = CurrentRegionId(),
                StateId = CurrentStateId(),
                Status = JmdoTaskAllocationStatus.Approved,
                CreatedAt = DateTime.Now,
                SubmittedAt = DateTime.Now
            };
            _db.JmdoTaskAllocations.Add(alloc);
            await _db.SaveChangesAsync();
        }

        return alloc;
    }

    private static DateTime CurrentWeekStart() => WeekStartFor(DateTime.Today);

    private static DateTime WeekStartFor(DateTime date) => date.Date.AddDays(-(int)date.Date.DayOfWeek);

    // The API container runs on UTC with no timezone configured, so plain DateTime.Today is still
    // "yesterday" between 00:00 and 05:30 IST - but JMDOAttendance.Date (JMDOAttendanceController's
    // UpdateAttendance/GetToday) is always normalized to the India calendar day. UpdateMyTaskStatus's
    // attendance check below needs the same India-day notion that row was saved under, not the
    // server's raw UTC day, or a JMDO who marks attendance in that window gets wrongly told they
    // haven't. Mirrors JMDOAttendanceController.IndiaNow exactly (Asia/Kolkata IANA id for Linux,
    // "India Standard Time" for Windows, so this resolves correctly in both); duplicated rather than
    // shared because no shared timezone utility exists in this codebase - every controller that
    // needs India "today" (JMDOAttendanceController, JMDOTrackingController, StockReconciliationController,
    // FarmReportController, ...) already keeps its own private copy of this exact pattern.
    private static DateTime IndiaNow() =>
        IndiaTimeZone is { } tz ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz) : DateTime.UtcNow.AddHours(5.5);

    private static readonly TimeZoneInfo? IndiaTimeZone = FindIndiaTimeZone();

    private static TimeZoneInfo? FindIndiaTimeZone()
    {
        foreach (var id in new[] { "Asia/Kolkata", "India Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception) { /* try the next id */ }
        }
        return null;
    }

    // SPCM/PoS Liquidation are weekly count targets, not a single visit like Dealer/MD Program -
    // "done" has to mean "the cumulative logged count across every closeout saved this week (one
    // per day/visit) reached the target", not "a closeout was saved at all". Requires
    // allocation.Closeouts to already be loaded (see GetMyCurrentAllocationAsync's .Include).
    private static int SpcmAchievedCount(JmdoTaskAllocation allocation) =>
        allocation.Closeouts.Where(c => c.Kind == JmdoCloseoutKind.Spcm).Sum(c => c.AchievedTarget ?? 0);

    // PoS Liquidation tracks 4 independent product targets (Urea/NPKS/DAP/Other) under one
    // Status field - only "done" once every target that's actually set (>0) has its own
    // cumulative logged amount meet or exceed it; a target left at 0/null needs nothing logged
    // against it to count as satisfied.
    private static bool PosTargetsMet(JmdoTaskAllocation allocation)
    {
        var closeouts = allocation.Closeouts.Where(c => c.Kind == JmdoCloseoutKind.PosLiquidation).ToList();
        bool Met(int? target, Func<JmdoTaskCloseout, int?> selector) =>
            target is not > 0 || closeouts.Sum(c => selector(c) ?? 0) >= target;

        return Met(allocation.UreaTarget, c => c.Urea)
            && Met(allocation.NpsTarget, c => c.Nps)
            && Met(allocation.DapTarget, c => c.Dap)
            && Met(allocation.OthersTarget, c => c.Other);
    }

    // GET api/JmdoTaskAllocation/pending
    // Feeds the MDO's "Allocation Requests" list - every Pending allocation
    // submitted by a JMDO at this MDO's HQ (same HQ-match convention as
    // api/Team/jmdos, since there's no literal reporting-line field).
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpGet("pending")]
    public async Task<ActionResult<List<PendingAllocationRowDto>>> GetPending()
    {
        var isAdmin = User.IsInRole("Admin");
        var hqId = CurrentHqId();

        // Admin is a global role with no HQ claim of its own (same reasoning as CheckHqScope's
        // own Admin bypass elsewhere in this controller) - requiring hqId > 0 here meant Admin
        // always got an empty list, regardless of how many allocations actually existed.
        if (!isAdmin && hqId is not > 0)
            return Ok(new List<PendingAllocationRowDto>());

        // Admin also gets already-approved allocations here - otherwise there would be no way
        // to even find one to reopen for a post-approval edit (MO/MDO keep seeing Pending only,
        // matching LoadEditableAllocation's own Admin-only bypass of the "already reviewed" lock).
        var visibleStatuses = isAdmin
            ? new[] { JmdoTaskAllocationStatus.Pending, JmdoTaskAllocationStatus.Approved }
            : new[] { JmdoTaskAllocationStatus.Pending };

        var allocations = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Where(a => visibleStatuses.Contains(a.Status) && (isAdmin || a.HeadquarterId == hqId!.Value))
            .OrderByDescending(a => a.SubmittedAt)
            .AsNoTracking()
            .ToListAsync();

        if (allocations.Count == 0)
            return Ok(new List<PendingAllocationRowDto>());

        var userIds = allocations.Select(a => a.SubmittedByUserId).Distinct().ToList();
        var jmdoInfo = await (
            from login in _db.Employeelogins
            join info in _db.EmployeeInformation on login.EmployeeInformationID equals info.Id
            join hq in _db.Headquarters on login.HeadquartersId equals hq.Id into hqJoin
            from hq in hqJoin.DefaultIfEmpty()
            where userIds.Contains(login.UserId)
            select new { login.UserId, info.Name, info.EmployeeCode, HeadquarterName = hq != null ? hq.HeadquarterName : null }
            ).ToDictionaryAsync(x => x.UserId);

        var dealerLocations = await GetDealerLocationsAsync(allocations.SelectMany(a => a.Dealers));

        var rows = allocations.Select(a =>
        {
            jmdoInfo.TryGetValue(a.SubmittedByUserId, out var info);
            var posFieldsFilled = new[] { a.UreaTarget, a.DapTarget, a.NpsTarget, a.OthersTarget }.Count(v => v.HasValue);

            return new PendingAllocationRowDto
            {
                AllocationId = a.Id,
                Status = a.Status.ToString(),
                JmdoName = info?.Name ?? "Unknown JMDO",
                JmdoCode = info?.EmployeeCode,
                Location = info?.HeadquarterName,
                SubmittedAt = a.SubmittedAt,
                DealerCount = a.Dealers.Count,
                SpcmTarget = a.SpcmTarget,
                SoilSampleTarget = a.SoilSampleTarget,
                ProgramCount = a.Programs.Count,
                UreaTarget = a.UreaTarget,
                DapTarget = a.DapTarget,
                NpsTarget = a.NpsTarget,
                OthersTarget = a.OthersTarget,
                PosLiquidationFieldCount = posFieldsFilled,
                Dealers = a.Dealers.Select(d =>
                {
                    dealerLocations.TryGetValue(EffectiveDealerId(d), out var loc);
                    return new PendingAllocationDealerFilterDto
                    {
                        SubDealerId = EffectiveDealerId(d),
                        DealerName = d.DealerName,
                        DealerCode = d.DealerCode,
                        DistrictId = loc.DistrictId,
                        Taluk = loc.Taluk
                    };
                }).ToList()
            };
        }).ToList();

        return Ok(rows);
    }

    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpGet("monitoring")]
    public async Task<ActionResult<List<TaskMonitoringRowDto>>> GetMonitoring()
    {
        var isAdmin = User.IsInRole("Admin");
        var hqId = CurrentHqId();

        if (!isAdmin && hqId is not > 0)
            return Ok(new List<TaskMonitoringRowDto>());

        var visibleStatuses = new[] { JmdoTaskAllocationStatus.Pending, JmdoTaskAllocationStatus.Approved };

        var allocations = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .Where(a => visibleStatuses.Contains(a.Status) && (isAdmin || a.HeadquarterId == hqId!.Value))
            .OrderByDescending(a => a.SubmittedAt)
            .AsNoTracking()
            .ToListAsync();

        if (allocations.Count == 0)
            return Ok(new List<TaskMonitoringRowDto>());

        var userIds = allocations.Select(a => a.SubmittedByUserId).Distinct().ToList();
        var jmdoInfo = await (
            from login in _db.Employeelogins
            join info in _db.EmployeeInformation on login.EmployeeInformationID equals info.Id
            join hq in _db.Headquarters on login.HeadquartersId equals hq.Id into hqJoin
            from hq in hqJoin.DefaultIfEmpty()
            where userIds.Contains(login.UserId)
            select new { login.UserId, info.Name, info.EmployeeCode, HeadquarterName = hq != null ? hq.HeadquarterName : null }
            ).ToDictionaryAsync(x => x.UserId);

        string StatusText(JmdoTaskAllocationStatus allocationStatus, AllocTaskStatus taskStatus) =>
            allocationStatus == JmdoTaskAllocationStatus.Pending
                ? "Requested"
                : taskStatus switch
                {
                    AllocTaskStatus.InProgress => "In Progress",
                    AllocTaskStatus.Completed => "Completed",
                    _ => "Yet to Start"
                };

        var rows = new List<TaskMonitoringRowDto>();

        foreach (var a in allocations)
        {
            jmdoInfo.TryGetValue(a.SubmittedByUserId, out var info);

            TaskMonitoringRowDto NewRow(string type, DateTime? due, AllocTaskStatus taskStatus) => new()
            {
                AllocationId = a.Id,
                JmdoName = info?.Name ?? "Unknown JMDO",
                JmdoCode = info?.EmployeeCode,
                Location = info?.HeadquarterName,
                StateId = a.StateId,
                RegionId = a.RegionId,
                TaskType = type,
                Due = due,
                Status = StatusText(a.Status, taskStatus)
            };

            foreach (var dealer in a.Dealers)
                rows.Add(NewRow("Dealer", dealer.PlannedDate ?? a.AllocationDate, dealer.Status));

            foreach (var program in a.Programs)
                rows.Add(NewRow("MD Program", a.AllocationDate, program.Status));

            if (a.SpcmTarget.HasValue)
                rows.Add(NewRow("SPCM", a.AllocationDate, a.SpcmStatus));

            if (a.SoilSampleTarget.HasValue)
                rows.Add(NewRow("Soil Sample", a.AllocationDate, a.SoilSampleStatus));

            if (a.UreaTarget.HasValue || a.DapTarget.HasValue || a.NpsTarget.HasValue || a.OthersTarget.HasValue)
                rows.Add(NewRow("PoS Liquidation", a.AllocationDate, a.PosLiquidationStatus));
        }

        return Ok(rows);
    }

    // GET api/JmdoTaskAllocation/{id}
    // Full detail for the MDO's Review page.
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpGet("{id:int}")]
    public async Task<ActionResult<JmdoAllocationDetailDto>> GetById(int id)
    {
        var allocation = await _db.JmdoTaskAllocations
            .Include(a => a.Dealers)
            .Include(a => a.Programs)
            .FirstOrDefaultAsync(a => a.Id == id);
        if (allocation == null)
            return NotFound();

        var forbidden = CheckHqScope(allocation);
        if (forbidden != null)
            return forbidden;

        var info = await GetJmdoInfoAsync(allocation.SubmittedByUserId);

        var csr1Ids = allocation.Programs.Select(p => p.Csr1Id).Distinct().ToList();
        var csr1Lookup = await _db.CSR1
            .Where(c => csr1Ids.Contains(c.Id))
            .Select(c => new { c.Id, c.SanctionNo, c.CSR1Date })
            .ToDictionaryAsync(c => c.Id, c => (SanctionNo: c.SanctionNo, CSR1Date: (DateTime?)c.CSR1Date));

        var dealerLocations = await GetDealerLocationsAsync(allocation.Dealers);
        var dealerInsights = await _dealerInsightService.GetInsightsAsync(DealerRegistrationIdsOf(allocation.Dealers));

        return Ok(new JmdoAllocationDetailDto
        {
            Id = allocation.Id,
            Status = allocation.Status.ToString(),
            JmdoName = info?.Name ?? "Unknown JMDO",
            JmdoCode = info?.EmployeeCode,
            Location = info?.HeadquarterName,
            SubmittedAt = allocation.SubmittedAt,
            // Normalized rather than trusted as-is - rows auto-provisioned before AllocationDate
            // was always guaranteed to be a Sunday (see GetMyCurrentAllocationAsync) can still
            // hold a non-Sunday date, which would otherwise shift the week-range the review page
            // constrains dealer task dates to.
            AllocationDate = WeekStartFor(allocation.AllocationDate),
            HeadquarterId = allocation.HeadquarterId,
            Dealers = allocation.Dealers.Select(d =>
            {
                var effectiveId = EffectiveDealerId(d);
                dealerLocations.TryGetValue(effectiveId, out var loc);
                dealerInsights.TryGetValue(effectiveId, out var insight);
                return new JmdoAllocationDealerRowDto
                {
                    RowId = d.Id,
                    SubDealerId = effectiveId,
                    DealerName = d.DealerName,
                    DealerCode = d.DealerCode,
                    Day = d.PlannedDay,
                    PlannedDate = d.PlannedDate,
                    Priority = d.Priority,
                    DistrictId = loc.DistrictId,
                    Taluk = loc.Taluk,
                    IfmsId = insight?.IfmsId,
                    PosLiquidationQty = insight?.PosLiquidationQty,
                    PosLiquidationDate = insight?.PosLiquidationDate,
                    PendingAckQty = insight?.PendingAckQty
                };
            }).ToList(),
            Programs = allocation.Programs.Select(p =>
            {
                var meta = csr1Lookup.TryGetValue(p.Csr1Id, out var m) ? m : default;
                return new JmdoAllocationProgramRowDto
                {
                    RowId = p.Id,
                    Csr1Id = p.Csr1Id,
                    ProgramMasterId = p.ProgramMasterId,
                    ProgramName = p.ProgramName,
                    Budget = p.Budget,
                    Status = p.Status,
                    SanctionNo = meta.SanctionNo,
                    SanctionDate = meta.CSR1Date
                };
            }).ToList(),
            SpcmTarget = allocation.SpcmTarget,
            SoilSampleTarget = allocation.SoilSampleTarget,
            UreaTarget = allocation.UreaTarget,
            DapTarget = allocation.DapTarget,
            NpsTarget = allocation.NpsTarget,
            OthersTarget = allocation.OthersTarget
        });
    }

    // A dealer task's date can't be moved outside the week the JMDO actually allocated for - the
    // MDO is reviewing/adjusting that week's work order, not reassigning it to a different week
    // entirely (that would need a brand new allocation). Normalizes AllocationDate first for the
    // same reason GetById does.
    private static bool IsWithinAllocationWeek(JmdoTaskAllocation allocation, DateTime date)
    {
        var weekStart = WeekStartFor(allocation.AllocationDate);
        return date.Date >= weekStart && date.Date <= weekStart.AddDays(6);
    }

    // POST api/JmdoTaskAllocation/{id}/dealers
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPost("{id:int}/dealers")]
    public async Task<ActionResult<JmdoAllocationDealerRowDto>> AddDealer(int id, [FromBody] AddDealerToAllocationDto dto)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var dealer = await _db.DealerRegistrations.FirstOrDefaultAsync(d => d.Id == dto.DealerId && d.Status == DealerStatus.Active);
        if (dealer == null)
            return BadRequest(new { Success = false, Message = "Dealer not found." });

        if (dto.PlannedDate.HasValue)
        {
            if (!IsWithinAllocationWeek(allocation, dto.PlannedDate.Value))
                return BadRequest(new { Success = false, Message = "The date must fall within the JMDO's allocated week." });

            var isUnavailableDay = await _db.JmdoTaskAllocationUnavailableDays.AnyAsync(u =>
                u.AllocationId == id && u.Day == dto.PlannedDate.Value.DayOfWeek);
            if (isUnavailableDay)
                return BadRequest(new { Success = false, Message = "That date is marked Not Available." });

            var alreadyOnThatDate = await _db.JmdoTaskAllocationDealers.AnyAsync(d =>
                d.AllocationId == id && d.DealerRegistrationId == dto.DealerId
                && d.PlannedDate.HasValue && d.PlannedDate.Value.Date == dto.PlannedDate.Value.Date);
            if (alreadyOnThatDate)
                return BadRequest(new { Success = false, Message = "This dealer is already assigned on that date." });
        }

        var row = new JmdoTaskAllocationDealer
        {
            AllocationId = id,
            DealerRegistrationId = dealer.Id,
            DealerName = dealer.FirmName,
            DealerCode = dealer.DealerCode ?? "",
            PlannedDate = dto.PlannedDate,
            // The JMDO's own Today's/Completed Allocation views filter strictly by
            // Day == DateTime.Today.DayOfWeek - without this, a dealer the MDO adds here never
            // shows up for the JMDO at all, no matter what PlannedDate says.
            PlannedDay = dto.PlannedDate?.DayOfWeek,
            Priority = dto.Priority
        };
        _db.JmdoTaskAllocationDealers.Add(row);
        await _db.SaveChangesAsync();

        return Ok(new JmdoAllocationDealerRowDto
        {
            RowId = row.Id,
            SubDealerId = EffectiveDealerId(row),
            DealerName = row.DealerName,
            DealerCode = row.DealerCode,
            Day = row.PlannedDay,
            PlannedDate = row.PlannedDate,
            Priority = row.Priority
        });
    }

    // DELETE api/JmdoTaskAllocation/{id}/dealers/{rowId}
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpDelete("{id:int}/dealers/{rowId:int}")]
    public async Task<IActionResult> RemoveDealer(int id, int rowId)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var row = await _db.JmdoTaskAllocationDealers.FirstOrDefaultAsync(d => d.Id == rowId && d.AllocationId == id);
        if (row == null)
            return NotFound();

        if (await HasPendingPostponeRequestAsync(row.Id))
            return BadRequest(new { Success = false, Message = "This dealer has a postponement request awaiting review - resolve it before removing the task." });

        _db.JmdoTaskAllocationDealers.Remove(row);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // PUT api/JmdoTaskAllocation/{id}/dealers/{rowId}/date
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPut("{id:int}/dealers/{rowId:int}/date")]
    public async Task<IActionResult> UpdateDealerPlannedDate(int id, int rowId, [FromBody] UpdateDealerPlannedDateDto dto)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var row = await _db.JmdoTaskAllocationDealers.FirstOrDefaultAsync(d => d.Id == rowId && d.AllocationId == id);
        if (row == null)
            return NotFound();

        if (await HasPendingPostponeRequestAsync(row.Id))
            return BadRequest(new { Success = false, Message = "This dealer has a postponement request awaiting review - resolve it before editing the date." });

        if (dto.PlannedDate.HasValue)
        {
            if (!IsWithinAllocationWeek(allocation, dto.PlannedDate.Value))
                return BadRequest(new { Success = false, Message = "The date must fall within the JMDO's allocated week." });

            var isUnavailableDay = await _db.JmdoTaskAllocationUnavailableDays.AnyAsync(u =>
                u.AllocationId == id && u.Day == dto.PlannedDate.Value.DayOfWeek);
            if (isUnavailableDay)
                return BadRequest(new { Success = false, Message = "That date is marked Not Available." });

            // Compared via the translatable (DealerRegistrationId ?? -SubDealerId) expression, not
            // a direct d.DealerRegistrationId == row.DealerRegistrationId comparison - when row is
            // a legacy row (DealerRegistrationId null), EF's null-semantics rewriting of "== null"
            // would otherwise match EVERY other legacy dealer on this allocation, not just this one.
            var targetEffectiveId = EffectiveDealerId(row);
            var alreadyOnThatDate = await _db.JmdoTaskAllocationDealers.AnyAsync(d =>
                d.AllocationId == id && d.Id != rowId && (d.DealerRegistrationId ?? -d.SubDealerId) == targetEffectiveId
                && d.PlannedDate.HasValue && d.PlannedDate.Value.Date == dto.PlannedDate.Value.Date);
            if (alreadyOnThatDate)
                return BadRequest(new { Success = false, Message = "This dealer is already assigned on that date." });
        }

        row.PlannedDate = dto.PlannedDate;
        // Keep Day in sync with the new date - see the identical comment in AddDealer above;
        // the JMDO's weekday-filtered views would otherwise keep showing/hiding this task based
        // on whatever day it was originally planned for, ignoring the MDO's edit entirely.
        row.PlannedDay = dto.PlannedDate?.DayOfWeek;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // PUT api/JmdoTaskAllocation/{id}/dealers/{rowId}/priority
    // Lets the MDO flag a specific dealer as needing priority during review - optional, off by
    // default, never set by the JMDO at submission.
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPut("{id:int}/dealers/{rowId:int}/priority")]
    public async Task<IActionResult> UpdateDealerPriority(int id, int rowId, [FromBody] UpdateDealerPriorityDto dto)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var row = await _db.JmdoTaskAllocationDealers.FirstOrDefaultAsync(d => d.Id == rowId && d.AllocationId == id);
        if (row == null)
            return NotFound();

        row.Priority = dto.Priority;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // POST api/JmdoTaskAllocation/{id}/programs
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPost("{id:int}/programs")]
    public async Task<ActionResult<JmdoAllocationProgramRowDto>> AddProgram(int id, [FromBody] AddProgramToAllocationDto dto)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var program = await _db.CSR1.FirstOrDefaultAsync(p => p.Id == dto.Csr1Id);
        if (program == null)
            return BadRequest(new { Success = false, Message = "Program not found." });

        var already = await _db.JmdoTaskAllocationPrograms.AnyAsync(p => p.AllocationId == id && p.Csr1Id == dto.Csr1Id);
        if (already)
            return BadRequest(new { Success = false, Message = "This program is already on the allocation." });

        var programName = await _db.ProgramMasters
            .Where(pm => pm.Id == program.ProgramId)
            .Select(pm => pm.Name)
            .FirstOrDefaultAsync() ?? "Unnamed Program";

        var row = new JmdoTaskAllocationProgram
        {
            AllocationId = id,
            Csr1Id = program.Id,
            ProgramMasterId = program.ProgramId,
            ProgramName = programName,
            Budget = program.Budget
        };
        _db.JmdoTaskAllocationPrograms.Add(row);
        await _db.SaveChangesAsync();

        return Ok(new JmdoAllocationProgramRowDto
        {
            RowId = row.Id,
            Csr1Id = row.Csr1Id,
            ProgramMasterId = row.ProgramMasterId,
            ProgramName = row.ProgramName,
            Budget = row.Budget,
            SanctionNo = program.SanctionNo,
            SanctionDate = program.CSR1Date
        });
    }

    // DELETE api/JmdoTaskAllocation/{id}/programs/{rowId}
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpDelete("{id:int}/programs/{rowId:int}")]
    public async Task<IActionResult> RemoveProgram(int id, int rowId)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        var row = await _db.JmdoTaskAllocationPrograms.FirstOrDefaultAsync(p => p.Id == rowId && p.AllocationId == id);
        if (row == null)
            return NotFound();

        _db.JmdoTaskAllocationPrograms.Remove(row);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // PUT api/JmdoTaskAllocation/{id}/targets
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPut("{id:int}/targets")]
    public async Task<IActionResult> UpdateTargets(int id, [FromBody] UpdateAllocationTargetsDto dto)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        allocation.SpcmTarget = dto.SpcmTarget;
        allocation.SoilSampleTarget = dto.SoilSampleTarget;
        allocation.UreaTarget = dto.UreaTarget;
        allocation.DapTarget = dto.DapTarget;
        allocation.NpsTarget = dto.NpsTarget;
        allocation.OthersTarget = dto.OthersTarget;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // POST api/JmdoTaskAllocation/{id}/approve
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPost("{id:int}/approve")]
    public async Task<IActionResult> Approve(int id)
    {
        var (allocation, forbidden) = await LoadEditableAllocation(id);
        if (allocation == null) return forbidden!;

        allocation.Status = JmdoTaskAllocationStatus.Approved;
        allocation.ReviewedByUserId = CurrentUserId();
        allocation.ReviewedAt = DateTime.Now;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // PUT api/JmdoTaskAllocation/mine/task-status
    // Called from TaskDetail's Start/Stop buttons. TaskKey reuses the exact string
    // convention the client already builds for itself, so there's one definition of
    // "which task is this" shared by both sides instead of two that could drift apart.
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpPut("mine/task-status")]
    public async Task<IActionResult> UpdateMyTaskStatus([FromBody] UpdateTaskStatusDto dto)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var allocation = await GetMyCurrentAllocationAsync(userId);
        if (allocation == null)
            return NotFound(new { Success = false, Message = "No current allocation found." });

        if (allocation.Status != JmdoTaskAllocationStatus.Approved)
            return BadRequest(new { Success = false, Message = "Allocation is awaiting MDO approval. Tasks can only be started after approval." });

        // Server-side enforcement, not just the client's redirect-to-MarkAttendance UX (TaskDetail.
        // razor/TasksAllocation.razor check first and redirect for a friendly experience, but a
        // client-only check can be bypassed by calling this endpoint directly) - a JMDO cannot start
        // a task without today's attendance on record.
        //
        // Gated on the task's CURRENT stored status, not just the requested one: only a genuine
        // YetToStart -> InProgress transition counts as "starting" a task. A task that's already
        // InProgress being PUT to InProgress again is never a fresh start - it's TaskDetail.razor's
        // own StartedAt backfill (ApplyStatusFromAllocationAsync, for a legacy row that went
        // InProgress before StartedAt existed) resending the same status to fill in a missing
        // timestamp. Gating that resend too would permanently 400 that backfill on any day the
        // JMDO hasn't (yet) marked attendance, even though nothing is actually "starting".
        // Reused below (after the dispatch block/real save) to decide whether this request is a
        // genuine start/completion for tracking purposes too - "genuine" means the task's CURRENT
        // stored status is actually transitioning, not a resend of a status it's already at (see
        // the comment above about TaskDetail's own StartedAt backfill).
        var currentStatus = CurrentTaskStatus(allocation, dto.TaskKey);
        var isGenuineStart = dto.Status == AllocTaskStatus.InProgress
            && (currentStatus == AllocTaskStatus.YetToStart || currentStatus == AllocTaskStatus.InProgress)
            && IsJmdoOrOwner(allocation);
        var isGenuineCompletion = dto.Status == AllocTaskStatus.Completed
            && currentStatus != AllocTaskStatus.Completed
            && IsJmdoOrOwner(allocation);

        if (isGenuineStart && currentStatus == AllocTaskStatus.YetToStart)
        {
            var today = IndiaNow().Date;
            var localToday = DateTime.Today;
            var hasAttendanceToday = await _db.JMDOAttendances
                .AnyAsync(a => a.UserId == userId && (a.Date == today || a.Date == localToday || (a.Date >= today.AddDays(-1) && a.Date <= today.AddDays(1))));
            if (!hasAttendanceToday)
                return BadRequest(new { Success = false, Message = "Mark today's attendance before starting a task." });
        }

        // Stamped the first time a task goes InProgress (never overwritten on later calls)
        // so "Time on task" can be computed as DateTime.Now - StartedAt on every page load
        // instead of resetting to 0 each time the circuit/session is re-established.
        var startedAt = dto.Status == AllocTaskStatus.InProgress ? DateTime.Now : (DateTime?)null;

        // Stamped the moment a task is closed, so "Time on task" freezes at the real
        // CompletedAt - StartedAt duration instead of showing 00:00 on every later page load
        // (the in-browser timer was never persisted anywhere, only StartedAt was).
        var completedAt = dto.Status == AllocTaskStatus.Completed ? DateTime.Now : (DateTime?)null;

        // Only meaningful alongside startedAt - cached once so TaskDetail doesn't need to
        // re-resolve it from the geocoding service every time the page is reopened.
        var placeName = dto.Status == AllocTaskStatus.InProgress ? dto.PlaceName : null;

        var taskKey = dto.TaskKey?.Trim() ?? string.Empty;

        if (taskKey.StartsWith("dealer_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(taskKey.AsSpan("dealer_".Length), out var dealerId))
        {
            var dealer = allocation.Dealers.FirstOrDefault(d => EffectiveDealerId(d) == dealerId);
            if (dealer == null) return NotFound(new { Success = false, Message = "Dealer task not found." });
            if (await HasPendingPostponeRequestAsync(dealer.Id))
                return BadRequest(new { Success = false, Message = "A postponement request for this visit is awaiting review - actions are disabled until it's resolved." });
            dealer.Status = dto.Status;
            if (startedAt.HasValue && dealer.StartedAt is null) dealer.StartedAt = startedAt;
            if (completedAt.HasValue && dealer.CompletedAt is null) dealer.CompletedAt = completedAt;
            if (placeName != null && dealer.StartPlaceName is null) dealer.StartPlaceName = placeName;
        }
        else if (taskKey.StartsWith("prog_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(taskKey.AsSpan("prog_".Length), out var csr1Id))
        {
            var program = allocation.Programs.FirstOrDefault(p => p.Csr1Id == csr1Id);
            if (program == null) return NotFound(new { Success = false, Message = "Program task not found." });
            program.Status = dto.Status;
            if (startedAt.HasValue && program.StartedAt is null) program.StartedAt = startedAt;
            if (completedAt.HasValue && program.CompletedAt is null) program.CompletedAt = completedAt;
            if (placeName != null && program.StartPlaceName is null) program.StartPlaceName = placeName;
        }
        else if (string.Equals(taskKey, "spcm", StringComparison.OrdinalIgnoreCase))
        {
            // SPCM is a weekly count target, not a single visit - don't let a Stop click close
            // the whole week's allocation before the logged count actually reaches it (CreateCloseout
            // already auto-completes the instant it does, so this is mainly a safety net for a
            // direct/early Stop click). InProgress always goes through untouched so Day 2/3 can
            // keep resuming the same task.
            if (dto.Status == AllocTaskStatus.Completed && allocation.SpcmTarget is > 0
                && SpcmAchievedCount(allocation) < allocation.SpcmTarget)
            {
                var remaining = allocation.SpcmTarget.Value - SpcmAchievedCount(allocation);
                return BadRequest(new { Success = false, Message = $"SPCM target not yet reached - {remaining} of {allocation.SpcmTarget} still pending this week. Keep logging records on other days until it's done." });
            }

            allocation.SpcmStatus = dto.Status;
            if (startedAt.HasValue && allocation.SpcmStartedAt is null) allocation.SpcmStartedAt = startedAt;
            if (completedAt.HasValue && allocation.SpcmCompletedAt is null) allocation.SpcmCompletedAt = completedAt;
            if (placeName != null && allocation.SpcmStartPlaceName is null) allocation.SpcmStartPlaceName = placeName;
        }
        else if (string.Equals(taskKey, "soil", StringComparison.OrdinalIgnoreCase)
              || string.Equals(taskKey, "soilsample", StringComparison.OrdinalIgnoreCase))
        {
            // Soil Sample has no logged-quantity mechanism in this flow (its Start button goes
            // straight to the separate /SampleCollection module, not through this page's
            // close-out form), so there's nothing to gate Completed against here - unchanged,
            // pre-existing binary behaviour.
            allocation.SoilSampleStatus = dto.Status;
            if (startedAt.HasValue && allocation.SoilSampleStartedAt is null) allocation.SoilSampleStartedAt = startedAt;
            if (completedAt.HasValue && allocation.SoilSampleCompletedAt is null) allocation.SoilSampleCompletedAt = completedAt;
            if (placeName != null && allocation.SoilSampleStartPlaceName is null) allocation.SoilSampleStartPlaceName = placeName;
        }
        else if (string.Equals(taskKey, "pos", StringComparison.OrdinalIgnoreCase)
              || string.Equals(taskKey, "posliquidation", StringComparison.OrdinalIgnoreCase))
        {
            // Same reasoning as SPCM above, but PoS tracks 4 independent product targets under
            // this one Status - see PosTargetsMet.
            if (dto.Status == AllocTaskStatus.Completed && !PosTargetsMet(allocation))
            {
                return BadRequest(new { Success = false, Message = "PoS Liquidation targets haven't all been reached yet this week. Keep logging records on other days until every product is done." });
            }

            allocation.PosLiquidationStatus = dto.Status;
            if (startedAt.HasValue && allocation.PosLiquidationStartedAt is null) allocation.PosLiquidationStartedAt = startedAt;
            if (completedAt.HasValue && allocation.PosLiquidationCompletedAt is null) allocation.PosLiquidationCompletedAt = completedAt;
            if (placeName != null && allocation.PosLiquidationStartPlaceName is null) allocation.PosLiquidationStartPlaceName = placeName;
        }
        else if (string.Equals(taskKey, "dealer", StringComparison.OrdinalIgnoreCase))
        {
            var dealer = allocation.Dealers.FirstOrDefault();
            if (dealer != null)
            {
                if (await HasPendingPostponeRequestAsync(dealer.Id))
                    return BadRequest(new { Success = false, Message = "A postponement request for this visit is awaiting review - actions are disabled until it's resolved." });
                dealer.Status = dto.Status;
                if (startedAt.HasValue && dealer.StartedAt is null) dealer.StartedAt = startedAt;
                if (completedAt.HasValue && dealer.CompletedAt is null) dealer.CompletedAt = completedAt;
                if (placeName != null && dealer.StartPlaceName is null) dealer.StartPlaceName = placeName;
            }
        }
        else if (string.Equals(taskKey, "mdprogram", StringComparison.OrdinalIgnoreCase))
        {
            var program = allocation.Programs.FirstOrDefault();
            if (program != null)
            {
                program.Status = dto.Status;
                if (startedAt.HasValue && program.StartedAt is null) program.StartedAt = startedAt;
                if (completedAt.HasValue && program.CompletedAt is null) program.CompletedAt = completedAt;
                if (placeName != null && program.StartPlaceName is null) program.StartPlaceName = placeName;
            }
        }
        else return BadRequest(new { Success = false, Message = $"Unrecognized task key '{taskKey}'." });

        await _db.SaveChangesAsync();

        // Tracking is strictly a side effect of a task status change that has already committed -
        // a start never starts "fake", and completion's own release never runs before the real
        // completion is saved (ReleaseTaskTrackingAsync already has its own internal try/catch;
        // GetOrCreateTaskTrackingSessionAsync does not, so it's wrapped here too, so a transient
        // tracking-side failure can never turn an otherwise-successful task start into a 500).
        if (isGenuineStart)
        {
            var canonicalKey = CanonicalTaskKey(allocation, dto.TaskKey);
            if (canonicalKey is not null)
            {
                try
                {
                    await GetOrCreateTaskTrackingSessionAsync(userId, allocation.Id, canonicalKey, dto.Latitude, dto.Longitude, dto.Accuracy);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "GetOrCreateTaskTrackingSessionAsync failed for user {UserId}, allocation {AllocationId}, task {TaskKey} - task start still succeeds.",
                        userId, allocation.Id, canonicalKey);
                }
            }
        }
        else if (isGenuineCompletion)
        {
            var canonicalKey = CanonicalTaskKey(allocation, dto.TaskKey);
            await ReleaseTaskTrackingAsync(userId, allocation.Id, canonicalKey);
        }

        return NoContent();
    }

    // POST api/JmdoTaskAllocation/closeouts
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpPost("closeouts")]
    public async Task<ActionResult<JmdoTaskCloseoutDto>> CreateCloseout([FromBody] CreateJmdoTaskCloseoutDto dto)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var allocation = await GetMyCurrentAllocationAsync(userId);
        if (allocation == null)
            return NotFound(new { Success = false, Message = "No current allocation found." });

        if (dto.Kind == JmdoCloseoutKind.Dealer && dto.SubDealerId is { } closeoutDealerId)
        {
            var dealerRows = allocation.Dealers.Where(d => EffectiveDealerId(d) == closeoutDealerId).ToList();
            foreach (var dealerRow in dealerRows)
            {
                if (await HasPendingPostponeRequestAsync(dealerRow.Id))
                    return BadRequest(new { Success = false, Message = "A postponement request for this visit is awaiting review - actions are disabled until it's resolved." });
            }
        }

        // Book Collection & Payment Details (TaskDetail's SPCM-only close-out form) - required
        // fields, validated server-side so a direct API call can't bypass the client's own
        // required-field check. Screenshot has no existing file to fall back to on a brand-new
        // record (unlike the update endpoint below), so dto.FilePath itself must be present.
        if (dto.Kind == JmdoCloseoutKind.Spcm)
        {
            if (dto.AchievedTarget is not > 0)
                return BadRequest(new { Success = false, Message = "No. of Books Collected is required and must be greater than zero." });
            if (string.IsNullOrWhiteSpace(dto.ReceiptNumber))
                return BadRequest(new { Success = false, Message = "Receipt Number is required." });
            if (dto.Amount is not > 0)
                return BadRequest(new { Success = false, Message = "Amount is required and must be greater than zero." });
            if (dto.PaymentDate is null)
                return BadRequest(new { Success = false, Message = "Payment Date is required." });
            if (string.IsNullOrWhiteSpace(dto.FilePath))
                return BadRequest(new { Success = false, Message = "Payment Screenshot is required." });

            // The Book Collection & Payment Details form has no Outcome control - hardcode it
            // server-side too (defense in depth beyond TaskDetail.razor already doing the same)
            // rather than trust whatever the client happened to send.
            dto.Outcome = "Completed";
        }

        // Reject logging more than what's actually left on the weekly target, rather than
        // silently letting the running total blow past it - a prior closeout plus this one
        // can't add up to more than SpcmTarget/{Urea,Nps,Dap,Other}Target.
        if (dto.Kind == JmdoCloseoutKind.Spcm && dto.AchievedTarget is > 0 && allocation.SpcmTarget is > 0)
        {
            var remaining = allocation.SpcmTarget.Value - SpcmAchievedCount(allocation);
            if (dto.AchievedTarget.Value > remaining)
                return BadRequest(new { Success = false, Message = $"Only {Math.Max(remaining, 0)} left on this week's SPCM target - cannot log {dto.AchievedTarget.Value}." });
        }
        else if (dto.Kind == JmdoCloseoutKind.PosLiquidation)
        {
            var overLimit = new List<string>();
            void CheckProduct(string label, int? value, int? target, Func<JmdoTaskCloseout, int?> selector)
            {
                if (value is not > 0) return;
                var alreadyLogged = allocation.Closeouts.Where(c => c.Kind == JmdoCloseoutKind.PosLiquidation).Sum(c => selector(c) ?? 0);
                var remaining = (target ?? 0) - alreadyLogged;
                if (value.Value > remaining) overLimit.Add($"{label} (only {Math.Max(remaining, 0)} left)");
            }
            CheckProduct("Urea", dto.Urea, allocation.UreaTarget, c => c.Urea);
            CheckProduct("NPKS", dto.Nps, allocation.NpsTarget, c => c.Nps);
            CheckProduct("DAP", dto.Dap, allocation.DapTarget, c => c.Dap);
            CheckProduct("Other", dto.Other, allocation.OthersTarget, c => c.Other);
            if (overLimit.Count > 0)
                return BadRequest(new { Success = false, Message = $"Exceeds this week's remaining target for: {string.Join(", ", overLimit)}." });
        }

        var closeout = new JmdoTaskCloseout
        {
            AllocationId = allocation.Id,
            Kind = dto.Kind,
            SubDealerId = dto.SubDealerId,
            Csr1Id = dto.Csr1Id,
            Outcome = dto.Outcome,
            Remarks = dto.Remarks,
            AchievedTarget = dto.AchievedTarget,
            ReceiptNumber = dto.ReceiptNumber,
            Amount = dto.Amount,
            PaymentDate = dto.PaymentDate,
            TransactionNumber = dto.TransactionNumber,
            BankName = dto.BankName,
            PaymentByName = dto.PaymentByName,
            BooksAccountedInFavourOf = dto.BooksAccountedInFavourOf,
            Urea = dto.Urea,
            Nps = dto.Nps,
            Dap = dto.Dap,
            Other = dto.Other,
            FilePath = dto.FilePath,
            FileName = dto.FileName,
            CreatedByUserId = userId,
            CreatedAt = DateTime.Now
        };

        foreach (var product in dto.Products)
        {
            closeout.Products.Add(new JmdoTaskCloseoutProduct
            {
                ProductGroupId = product.ProductGroupId,
                ProductId = product.ProductId,
                ProductGroupName = product.ProductGroupName,
                ProductName = product.ProductName,
                StockText = product.StockText
            });
        }

        allocation.Closeouts.Add(closeout);
        await _db.SaveChangesAsync();

        // Auto-complete the moment the cumulative logged count actually reaches the weekly
        // target, instead of requiring a separate "Stop Task" click - matches how Dealer/MD
        // Program still require an explicit Stop, but those are single-visit tasks where "saved
        // a record" and "done" are the same moment; SPCM/PoS are multi-day count targets where
        // they aren't, until this point.
        if (dto.Kind == JmdoCloseoutKind.Spcm && allocation.SpcmStatus != AllocTaskStatus.Completed
            && allocation.SpcmTarget is > 0 && SpcmAchievedCount(allocation) >= allocation.SpcmTarget)
        {
            allocation.SpcmStatus = AllocTaskStatus.Completed;
            allocation.SpcmCompletedAt ??= DateTime.Now;
            await _db.SaveChangesAsync();
            // Same release logic a manual Stop click goes through in UpdateMyTaskStatus - this is
            // "Status transitions to Completed" happening here instead of there, nothing more.
            await ReleaseTaskTrackingAsync(userId, allocation.Id, "spcm");
        }
        else if (dto.Kind == JmdoCloseoutKind.PosLiquidation && allocation.PosLiquidationStatus != AllocTaskStatus.Completed
            && (allocation.UreaTarget > 0 || allocation.NpsTarget > 0 || allocation.DapTarget > 0 || allocation.OthersTarget > 0)
            && PosTargetsMet(allocation))
        {
            allocation.PosLiquidationStatus = AllocTaskStatus.Completed;
            allocation.PosLiquidationCompletedAt ??= DateTime.Now;
            await _db.SaveChangesAsync();
            await ReleaseTaskTrackingAsync(userId, allocation.Id, "posliquidation");
        }

        return Ok(new JmdoTaskCloseoutDto
        {
            Id = closeout.Id,
            Kind = closeout.Kind,
            SubDealerId = closeout.SubDealerId,
            Csr1Id = closeout.Csr1Id,
            Outcome = closeout.Outcome,
            Remarks = closeout.Remarks,
            AchievedTarget = closeout.AchievedTarget,
            ReceiptNumber = closeout.ReceiptNumber,
            Amount = closeout.Amount,
            PaymentDate = closeout.PaymentDate,
            TransactionNumber = closeout.TransactionNumber,
            BankName = closeout.BankName,
            PaymentByName = closeout.PaymentByName,
            BooksAccountedInFavourOf = closeout.BooksAccountedInFavourOf,
            Urea = closeout.Urea,
            Nps = closeout.Nps,
            Dap = closeout.Dap,
            Other = closeout.Other,
            FilePath = closeout.FilePath,
            FileName = closeout.FileName,
            CreatedAt = closeout.CreatedAt,
            Products = closeout.Products.Select(p => new ProductLineDto
            {
                ProductGroupId = p.ProductGroupId,
                ProductId = p.ProductId,
                ProductGroupName = p.ProductGroupName,
                ProductName = p.ProductName,
                StockText = p.StockText
            }).ToList()
        });
    }

    // PUT api/JmdoTaskAllocation/closeouts/{id}/spcm
    // SPCM-only real update-by-Id for TaskDetail's "Edit" flow on a saved Book Collection &
    // Payment Details record - CreateCloseout only ever INSERTs, so without this endpoint
    // "editing" meant removing the row from the client's in-memory list and re-POSTing, which
    // left the original row behind in the database (silently duplicating it, double-counting
    // AchievedTarget toward the weekly target, and orphaning its screenshot). This endpoint
    // updates the existing row in place instead - the original record is never at risk from a
    // cancelled or failed edit, since nothing is touched until this call actually succeeds.
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpPut("closeouts/{id:int}/spcm")]
    public async Task<ActionResult<JmdoTaskCloseoutDto>> UpdateSpcmCloseout(int id, [FromBody] CreateJmdoTaskCloseoutDto dto)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var closeout = await _db.JmdoTaskCloseouts
            .Include(c => c.Allocation)
            .ThenInclude(a => a!.Closeouts)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (closeout == null)
            return NotFound();

        if (closeout.Kind != JmdoCloseoutKind.Spcm)
            return BadRequest(new { Success = false, Message = "This endpoint only updates SPCM book collection records." });

        // Same ownership rule DeleteCloseout already uses.
        if (closeout.Allocation?.SubmittedByUserId != userId && !User.IsInRole("Admin"))
            return Forbid();

        var allocation = closeout.Allocation!;

        // Same required-field validation as CreateCloseout's Spcm branch, except the screenshot
        // check falls back to the record's OWN existing file when this update didn't stage a new
        // one - an edit that doesn't touch the screenshot must not be forced to re-upload it.
        if (dto.AchievedTarget is not > 0)
            return BadRequest(new { Success = false, Message = "No. of Books Collected is required and must be greater than zero." });
        if (string.IsNullOrWhiteSpace(dto.ReceiptNumber))
            return BadRequest(new { Success = false, Message = "Receipt Number is required." });
        if (dto.Amount is not > 0)
            return BadRequest(new { Success = false, Message = "Amount is required and must be greater than zero." });
        if (dto.PaymentDate is null)
            return BadRequest(new { Success = false, Message = "Payment Date is required." });
        var effectiveFilePath = string.IsNullOrWhiteSpace(dto.FilePath) ? closeout.FilePath : dto.FilePath;
        if (string.IsNullOrWhiteSpace(effectiveFilePath))
            return BadRequest(new { Success = false, Message = "Payment Screenshot is required." });

        // Same weekly-target ceiling CreateCloseout enforces, adjusted for an in-place update:
        // this record's OWN current contribution must be excluded from "already logged" first,
        // otherwise re-saving the same (or a smaller) value would wrongly look like it exceeds
        // what's left on the target.
        if (allocation.SpcmTarget is > 0)
        {
            var achievedExcludingThis = SpcmAchievedCount(allocation) - (closeout.AchievedTarget ?? 0);
            var remaining = allocation.SpcmTarget.Value - achievedExcludingThis;
            if (dto.AchievedTarget.Value > remaining)
                return BadRequest(new { Success = false, Message = $"Only {Math.Max(remaining, 0)} left on this week's SPCM target - cannot log {dto.AchievedTarget.Value}." });
        }

        closeout.AchievedTarget = dto.AchievedTarget;
        closeout.ReceiptNumber = dto.ReceiptNumber;
        closeout.Amount = dto.Amount;
        closeout.PaymentDate = dto.PaymentDate;
        closeout.TransactionNumber = dto.TransactionNumber;
        closeout.BankName = dto.BankName;
        closeout.PaymentByName = dto.PaymentByName;
        closeout.BooksAccountedInFavourOf = dto.BooksAccountedInFavourOf;
        closeout.Outcome = "Completed";

        // Only overwrite the screenshot when this call actually supplied a new one - preserves
        // the existing file when the client didn't replace it (or if an upload attempt failed
        // before ever reaching this call, in which case dto.FilePath is never sent at all).
        if (!string.IsNullOrWhiteSpace(dto.FilePath))
        {
            closeout.FilePath = dto.FilePath;
            closeout.FileName = dto.FileName;
        }

        await _db.SaveChangesAsync();

        // Same auto-complete/reopen logic CreateCloseout/DeleteCloseout already have - editing
        // AchievedTarget can push the cumulative total either up to target or back below it.
        if (allocation.SpcmTarget is > 0)
        {
            var achievedNow = SpcmAchievedCount(allocation);
            if (allocation.SpcmStatus != AllocTaskStatus.Completed && achievedNow >= allocation.SpcmTarget)
            {
                allocation.SpcmStatus = AllocTaskStatus.Completed;
                allocation.SpcmCompletedAt ??= DateTime.Now;
                await _db.SaveChangesAsync();
                await ReleaseTaskTrackingAsync(userId, allocation.Id, "spcm");
            }
            else if (allocation.SpcmStatus == AllocTaskStatus.Completed && achievedNow < allocation.SpcmTarget)
            {
                allocation.SpcmStatus = AllocTaskStatus.InProgress;
                allocation.SpcmCompletedAt = null;
                await _db.SaveChangesAsync();
            }
        }

        return Ok(new JmdoTaskCloseoutDto
        {
            Id = closeout.Id,
            Kind = closeout.Kind,
            SubDealerId = closeout.SubDealerId,
            Csr1Id = closeout.Csr1Id,
            Outcome = closeout.Outcome,
            Remarks = closeout.Remarks,
            AchievedTarget = closeout.AchievedTarget,
            ReceiptNumber = closeout.ReceiptNumber,
            Amount = closeout.Amount,
            PaymentDate = closeout.PaymentDate,
            TransactionNumber = closeout.TransactionNumber,
            BankName = closeout.BankName,
            PaymentByName = closeout.PaymentByName,
            BooksAccountedInFavourOf = closeout.BooksAccountedInFavourOf,
            Urea = closeout.Urea,
            Nps = closeout.Nps,
            Dap = closeout.Dap,
            Other = closeout.Other,
            FilePath = closeout.FilePath,
            FileName = closeout.FileName,
            CreatedAt = closeout.CreatedAt,
            Products = closeout.Products.Select(p => new ProductLineDto
            {
                ProductGroupId = p.ProductGroupId,
                ProductId = p.ProductId,
                ProductGroupName = p.ProductGroupName,
                ProductName = p.ProductName,
                StockText = p.StockText
            }).ToList()
        });
    }

    // DELETE api/JmdoTaskAllocation/closeouts/{id}
    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpDelete("closeouts/{id:int}")]
    public async Task<IActionResult> DeleteCloseout(int id)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var closeout = await _db.JmdoTaskCloseouts
            .Include(c => c.Allocation)
            .ThenInclude(a => a!.Closeouts)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (closeout == null)
            return NotFound();

        // Only the JMDO who owns the allocation (or Admin) can delete their own close-out records.
        if (closeout.Allocation?.SubmittedByUserId != userId && !User.IsInRole("Admin"))
            return Forbid();

        var allocation = closeout.Allocation;
        var kind = closeout.Kind;

        _db.JmdoTaskCloseouts.Remove(closeout);
        await _db.SaveChangesAsync();

        // Removing a logged record can drop the cumulative count back below target - if that
        // closeout was what had pushed SPCM/PoS to Completed, reopen it rather than leave a
        // "Completed" status that no longer reflects what's actually been logged.
        if (allocation != null)
        {
            allocation.Closeouts.Remove(closeout);

            if (kind == JmdoCloseoutKind.Spcm && allocation.SpcmStatus == AllocTaskStatus.Completed
                && allocation.SpcmTarget is > 0 && SpcmAchievedCount(allocation) < allocation.SpcmTarget)
            {
                allocation.SpcmStatus = AllocTaskStatus.InProgress;
                allocation.SpcmCompletedAt = null;
                await _db.SaveChangesAsync();
            }
            else if (kind == JmdoCloseoutKind.PosLiquidation && allocation.PosLiquidationStatus == AllocTaskStatus.Completed
                && !PosTargetsMet(allocation))
            {
                allocation.PosLiquidationStatus = AllocTaskStatus.InProgress;
                allocation.PosLiquidationCompletedAt = null;
                await _db.SaveChangesAsync();
            }
        }

        return NoContent();
    }

    // POST api/JmdoTaskAllocation/closeout-files/upload
    // Same shape as SubDealerFileController.UploadGst: 5 MB limit, allow-listed
    // extensions, GUID filename under wwwroot so the returned path is directly
    // usable as an <a href> with no separate streaming endpoint needed.
    private const long MaxCloseoutFileSize = 5 * 1024 * 1024;
    private static readonly string[] AllowedCloseoutExtensions = { ".pdf", ".jpg", ".jpeg", ".png" };

    [Authorize(Roles = "Admin,MO,MDO,JMDO")]
    [HttpPost("closeout-files/upload")]
    [RequestSizeLimit(MaxCloseoutFileSize)]
    public async Task<ActionResult<CloseoutFileUploadResponse>> UploadCloseoutFile(IFormFile file, CancellationToken cancellationToken)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        if (file == null || file.Length == 0)
            return BadRequest(new { Success = false, Message = "File is required." });

        if (file.Length > MaxCloseoutFileSize)
            return BadRequest(new { Success = false, Message = "File size must be less than 5 MB." });

        var extension = Path.GetExtension(file.FileName);
        if (!AllowedCloseoutExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new { Success = false, Message = "Only PDF, JPG, and PNG files are allowed." });

        var webRoot = _environment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webRoot))
            webRoot = Path.Combine(_environment.ContentRootPath, "wwwroot");

        var relativeDirectory = Path.Combine("uploads", "jmdo-closeouts", userId);
        var physicalDirectory = Path.Combine(webRoot, relativeDirectory);
        Directory.CreateDirectory(physicalDirectory);

        var safeFileName = $"{Guid.NewGuid():N}{extension}";
        var physicalPath = Path.Combine(physicalDirectory, safeFileName);

        await using (var output = System.IO.File.Create(physicalPath))
        {
            await file.CopyToAsync(output, cancellationToken);
        }

        var relativePath = "/" + Path.Combine(relativeDirectory, safeFileName).Replace("\\", "/");

        return Ok(new CloseoutFileUploadResponse { FilePath = relativePath });
    }

    // GET api/JmdoTaskAllocation/closeout-files/download?path=...&fileName=...
    // The static-served FilePath works fine for "View", but the HTML5 `download`
    // attribute on an <a> is silently ignored by browsers for cross-origin URLs
    // (the Blazor app and this API run on different origins) - it just opens the
    // file like View does. Setting Content-Disposition: attachment server-side
    // forces a real download regardless of origin, so this is a second route onto
    // the exact same file, not a duplicate store.
    // Anonymous, like the static file serving "View" already uses for this same folder -
    // this app authenticates via a Bearer token, which a plain <a href> navigation can't
    // attach, and the file is already reachable without auth via its static URL anyway.
    [AllowAnonymous]
    [HttpGet("closeout-files/download")]
    public IActionResult DownloadCloseoutFile([FromQuery] string path, [FromQuery] string? fileName)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { Success = false, Message = "path is required." });

        var normalizedRelative = path.Trim().Replace("\\", "/").TrimStart('/');
        if (!normalizedRelative.StartsWith("uploads/jmdo-closeouts/", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { Success = false, Message = "Invalid file path." });

        var webRoot = _environment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webRoot))
            webRoot = Path.Combine(_environment.ContentRootPath, "wwwroot");

        var allowedRoot = Path.GetFullPath(Path.Combine(webRoot, "uploads", "jmdo-closeouts"));
        var requestedFile = Path.GetFullPath(Path.Combine(webRoot, normalizedRelative));
        if (!requestedFile.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { Success = false, Message = "Invalid file path." });

        if (!System.IO.File.Exists(requestedFile))
            return NotFound();

        var contentType = Path.GetExtension(requestedFile).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };

        var downloadName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(requestedFile) : fileName;
        return PhysicalFile(requestedFile, contentType, downloadName);
    }

    // ============================================================================================
    // Dealer-visit postpone requests: a JMDO asking to move ONE dealer visit to a different date
    // (possibly a different week), pending MDO approval - see JmdoDealerVisitPostponeRequest's own
    // doc comment for why this is a separate approval workflow from JmdoTaskAllocationStatus (the
    // whole week's submission) and from AllocTaskStatus (the visit's own execution progress).
    // ============================================================================================

    // POST api/JmdoTaskAllocation/postpone-requests
    [Authorize(Roles = "JMDO")]
    [HttpPost("postpone-requests")]
    public async Task<ActionResult<PostponeRequestRowDto>> CreatePostponeRequest([FromBody] CreatePostponeRequestDto dto)
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var row = await _db.JmdoTaskAllocationDealers.Include(d => d.Allocation)
            .FirstOrDefaultAsync(d => d.Id == dto.DealerRowId);
        if (row?.Allocation == null)
            return NotFound(new { Success = false, Message = "Dealer task not found." });

        // A JMDO can only postpone their own visit.
        if (row.Allocation.SubmittedByUserId != userId)
            return Forbid();

        if (row.Status == AllocTaskStatus.Completed)
            return BadRequest(new { Success = false, Message = "This visit is already completed - nothing to postpone." });

        if (dto.RequestedDate.Date < DateTime.Today)
            return BadRequest(new { Success = false, Message = "Cannot postpone to a past date." });

        if (row.PlannedDate.HasValue)
        {
            if (dto.RequestedDate.Date == row.PlannedDate.Value.Date)
                return BadRequest(new { Success = false, Message = "Cannot postpone to the same scheduled date." });

            if (row.PlannedDate.Value.Date > DateTime.Today && dto.RequestedDate.Date < row.PlannedDate.Value.Date)
                return BadRequest(new { Success = false, Message = "Cannot postpone a future visit to an earlier date." });
        }

        if (string.IsNullOrWhiteSpace(dto.Reason))
            return BadRequest(new { Success = false, Message = "A reason is required." });

        // A prior Approved/Rejected request never blocks a new one - only an open Pending request
        // does. This is what makes postponing the same visit more than once possible.
        if (await HasPendingPostponeRequestAsync(row.Id))
            return BadRequest(new { Success = false, Message = "A postponement request for this visit is already awaiting review." });

        var request = new JmdoDealerVisitPostponeRequest
        {
            DealerRowId = row.Id,
            OriginalAllocationId = row.AllocationId,
            OriginalPlannedDate = row.PlannedDate,
            OriginalPlannedDay = row.PlannedDay,
            RequestedByUserId = userId,
            RequestedAt = DateTime.Now,
            RequestedDate = dto.RequestedDate.Date,
            Reason = dto.Reason.Trim(),
            Status = PostponeRequestStatus.Pending
        };

        _db.JmdoDealerVisitPostponeRequests.Add(request);
        await _db.SaveChangesAsync();

        return StatusCode(201, await ToPostponeRowDtoAsync(request, row, row.Allocation));
    }

    // GET api/JmdoTaskAllocation/postpone-requests/mine
    // The JMDO's own full postpone history (every status, not just Pending) - each request row is
    // immutable once created, so this naturally reconstructs the full "originally X -> requested Y
    // (rejected) -> requested Z (approved)" chain for a visit postponed more than once.
    [Authorize(Roles = "JMDO")]
    [HttpGet("postpone-requests/mine")]
    public async Task<ActionResult<List<PostponeRequestRowDto>>> GetMyPostponeRequests()
    {
        var userId = CurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { Success = false, Message = "Could not identify the signed-in user." });

        var requests = await _db.JmdoDealerVisitPostponeRequests.AsNoTracking()
            .Where(r => r.RequestedByUserId == userId)
            .OrderByDescending(r => r.RequestedAt)
            .ToListAsync();

        return Ok(await ToPostponeRowDtosAsync(requests));
    }

    // GET api/JmdoTaskAllocation/postpone-requests/pending
    // Feeds the MDO's "Postpone Requests" tab on AllocationRequests.razor - HQ-scoped the same way
    // GetPending/GetMonitoring are.
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpGet("postpone-requests/pending")]
    public async Task<ActionResult<List<PostponeRequestRowDto>>> GetPendingPostponeRequests()
    {
        var isAdmin = User.IsInRole("Admin");
        var hqId = CurrentHqId();
        if (!isAdmin && hqId is not > 0)
            return Ok(new List<PostponeRequestRowDto>());

        var requests = await _db.JmdoDealerVisitPostponeRequests.AsNoTracking()
            .Where(r => r.Status == PostponeRequestStatus.Pending)
            .OrderBy(r => r.RequestedAt)
            .ToListAsync();

        return Ok(await ToPostponeRowDtosAsync(requests, isAdmin ? null : hqId));
    }

    // POST api/JmdoTaskAllocation/postpone-requests/{id}/approve
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPost("postpone-requests/{id:int}/approve")]
    public async Task<IActionResult> ApprovePostponeRequest(int id, [FromBody] ReviewPostponeRequestDto dto)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();

        // Everything below is re-loaded fresh inside this transaction - never decided from a read
        // taken before it opened, so a race with another review of the same request, the visit
        // being completed, or an MDO's own manual edit on the same row is caught, not overwritten.
        var request = await _db.JmdoDealerVisitPostponeRequests.FirstOrDefaultAsync(r => r.Id == id);
        if (request == null) return NotFound();
        if (request.Status != PostponeRequestStatus.Pending)
            return BadRequest(new { Success = false, Message = "This request has already been reviewed." });

        var dealerRow = await _db.JmdoTaskAllocationDealers.Include(d => d.Allocation)
            .FirstOrDefaultAsync(d => d.Id == request.DealerRowId);
        if (dealerRow?.Allocation == null)
            return NotFound(new { Success = false, Message = "The original dealer task no longer exists." });

        var forbidden = CheckHqScope(dealerRow.Allocation);
        if (forbidden != null) return forbidden;

        if (dealerRow.Status == AllocTaskStatus.Completed)
            return BadRequest(new { Success = false, Message = "This visit was completed before the request could be reviewed." });

        var finalDate = (dto.ApprovedDate ?? request.RequestedDate).Date;
        if (finalDate < DateTime.Today)
            return BadRequest(new { Success = false, Message = "Cannot postpone to a past date." });

        var sourceAllocation = dealerRow.Allocation;
        var sourceWeekStart = WeekStartFor(sourceAllocation.AllocationDate);
        var targetWeekStart = WeekStartFor(finalDate);

        JmdoTaskAllocation targetAllocation;
        if (targetWeekStart == sourceWeekStart)
        {
            // Same week - just move the date in place, no re-parenting, no other allocation touched.
            targetAllocation = sourceAllocation;
        }
        else
        {
            // Rejected is excluded - same "doesn't count as already submitted" rule Create() uses.
            // Reusing a Rejected row here would be actively harmful: GetMineToday explicitly filters
            // Rejected allocations out, so if that week ever becomes "current" the JMDO's Today's
            // Allocation tab would show NoContent again - recreating the exact bug this feature fixes.
            var found = await _db.JmdoTaskAllocations
                .FirstOrDefaultAsync(a => a.SubmittedByUserId == sourceAllocation.SubmittedByUserId
                    && a.AllocationDate >= targetWeekStart && a.AllocationDate < targetWeekStart.AddDays(7)
                    && a.Status != JmdoTaskAllocationStatus.Rejected);

            if (found == null)
            {
                // Born Approved, same as GetMyCurrentAllocationAsync's auto-provision branch - a
                // postponed task must stay actionable, never blocked behind an approval it never asked for.
                targetAllocation = new JmdoTaskAllocation
                {
                    AllocationDate = targetWeekStart,
                    SubmittedByUserId = sourceAllocation.SubmittedByUserId,
                    SubmittedByRole = sourceAllocation.SubmittedByRole,
                    HeadquarterId = sourceAllocation.HeadquarterId,
                    RegionId = sourceAllocation.RegionId,
                    StateId = sourceAllocation.StateId,
                    Status = JmdoTaskAllocationStatus.Approved,
                    CreatedAt = DateTime.Now,
                    SubmittedAt = DateTime.Now
                };
                _db.JmdoTaskAllocations.Add(targetAllocation);
                await _db.SaveChangesAsync(); // need its Id before re-parenting FK rows onto it
            }
            else if (found.Status == JmdoTaskAllocationStatus.Pending)
            {
                // Block outright rather than warn-and-proceed - approving here would leave the
                // visit stuck behind an approval nobody has resolved yet.
                return BadRequest(new { Success = false, Message = "The target week's own allocation is still awaiting approval - approve that first before moving this visit there." });
            }
            else
            {
                targetAllocation = found;
            }
        }

        var effectiveDealerId = EffectiveDealerId(dealerRow);

        // Same uniqueness rule AddDealer/UpdateDealerPlannedDate already enforce, now across allocations.
        var collision = await _db.JmdoTaskAllocationDealers.AnyAsync(d =>
            d.AllocationId == targetAllocation.Id && d.Id != dealerRow.Id
            && (d.DealerRegistrationId ?? -d.SubDealerId) == effectiveDealerId
            && d.PlannedDate.HasValue && d.PlannedDate.Value.Date == finalDate);
        if (collision)
            return BadRequest(new { Success = false, Message = "This dealer is already scheduled on that date in the target week." });

        var oldAllocationId = dealerRow.AllocationId;

        // Re-parent - Status/StartedAt/CompletedAt/StartPlaceName/Priority are left untouched, which
        // is what preserves partial progress (an InProgress visit stays InProgress on the new date).
        // No field on either allocation header (SpcmTarget/SoilSampleTarget/PoS targets, their
        // *Status) is ever touched here - only this one dealer row, and its closeouts, move.
        dealerRow.AllocationId = targetAllocation.Id;
        dealerRow.PlannedDate = finalDate;
        dealerRow.PlannedDay = finalDate.DayOfWeek;

        if (oldAllocationId != targetAllocation.Id)
        {
            // JmdoTaskCloseout is scoped by (AllocationId, SubDealerId) everywhere it's read
            // (GetMineToday/GetMineAll/GetMyReports.LatestOutcome) - leaving old closeouts under the
            // old AllocationId would silently hide real visit history from every view of the new
            // allocation. Only safe to bulk-move when no OTHER row for this same dealer remains
            // under the old allocation (otherwise which closeout belonged to which row is ambiguous -
            // the same pre-existing limitation GetMyReports.LatestOutcome already has); when
            // ambiguous, closeouts are left in place rather than guessed.
            var siblingRowExists = await _db.JmdoTaskAllocationDealers.AnyAsync(d =>
                d.AllocationId == oldAllocationId && d.Id != dealerRow.Id
                && (d.DealerRegistrationId ?? -d.SubDealerId) == effectiveDealerId);

            if (!siblingRowExists)
            {
                var closeoutsToMove = await _db.JmdoTaskCloseouts.Where(c =>
                    c.AllocationId == oldAllocationId && c.Kind == JmdoCloseoutKind.Dealer
                    && c.SubDealerId == effectiveDealerId).ToListAsync();
                foreach (var c in closeoutsToMove) c.AllocationId = targetAllocation.Id;
            }
        }

        request.Status = PostponeRequestStatus.Approved;
        request.ReviewedByUserId = CurrentUserId();
        request.ReviewedAt = DateTime.Now;
        request.ReviewRemarks = dto.ReviewRemarks;
        request.ApprovedDate = finalDate;
        request.ResultingAllocationId = targetAllocation.Id;

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        return NoContent();
    }

    // POST api/JmdoTaskAllocation/postpone-requests/{id}/reject
    [Authorize(Roles = "Admin,MO,MDO")]
    [HttpPost("postpone-requests/{id:int}/reject")]
    public async Task<IActionResult> RejectPostponeRequest(int id, [FromBody] RejectPostponeRequestDto dto)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();

        var request = await _db.JmdoDealerVisitPostponeRequests.FirstOrDefaultAsync(r => r.Id == id);
        if (request == null) return NotFound();
        if (request.Status != PostponeRequestStatus.Pending)
            return BadRequest(new { Success = false, Message = "This request has already been reviewed." });

        var dealerRow = await _db.JmdoTaskAllocationDealers.Include(d => d.Allocation)
            .FirstOrDefaultAsync(d => d.Id == request.DealerRowId);
        if (dealerRow?.Allocation == null)
            return NotFound(new { Success = false, Message = "The original dealer task no longer exists." });

        var forbidden = CheckHqScope(dealerRow.Allocation);
        if (forbidden != null) return forbidden;

        // The dealer row is completely untouched - stays overdue, still visible in Task History,
        // JMDO can submit a new request afterward (building more history, never erasing this one).
        request.Status = PostponeRequestStatus.Rejected;
        request.ReviewedByUserId = CurrentUserId();
        request.ReviewedAt = DateTime.Now;
        request.ReviewRemarks = dto.ReviewRemarks;

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        return NoContent();
    }

    // Shared by Create/Mine/Pending above - batches dealer-row and allocation lookups instead of
    // querying per request row.
    private async Task<List<PostponeRequestRowDto>> ToPostponeRowDtosAsync(
        List<JmdoDealerVisitPostponeRequest> requests, int? hqScopeFilter = null)
    {
        if (requests.Count == 0) return new();

        var dealerRowIds = requests.Select(r => r.DealerRowId).Distinct().ToList();
        var dealerRows = await _db.JmdoTaskAllocationDealers.AsNoTracking()
            .Where(d => dealerRowIds.Contains(d.Id))
            .ToListAsync();
        var dealerRowsById = dealerRows.ToDictionary(d => d.Id);

        var allocationIds = dealerRows.Select(d => d.AllocationId).Distinct().ToList();
        var allocations = await _db.JmdoTaskAllocations.AsNoTracking()
            .Where(a => allocationIds.Contains(a.Id))
            .ToListAsync();
        var allocationsById = allocations.ToDictionary(a => a.Id);

        var result = new List<PostponeRequestRowDto>();
        foreach (var request in requests)
        {
            if (!dealerRowsById.TryGetValue(request.DealerRowId, out var dealerRow)) continue;
            if (!allocationsById.TryGetValue(dealerRow.AllocationId, out var allocation)) continue;
            if (hqScopeFilter is { } hq && allocation.HeadquarterId != hq) continue;
            result.Add(await ToPostponeRowDtoAsync(request, dealerRow, allocation));
        }

        return result;
    }

    private async Task<PostponeRequestRowDto> ToPostponeRowDtoAsync(
        JmdoDealerVisitPostponeRequest request, JmdoTaskAllocationDealer dealerRow, JmdoTaskAllocation allocation)
    {
        var info = await GetJmdoInfoAsync(allocation.SubmittedByUserId);

        // Only meaningful while still Pending and crossing into a different week - lets the MDO see
        // a blocking condition (target week's own allocation not yet approved) before they even
        // open the approval dialog, instead of discovering it only on a failed Approve call.
        string? targetWeekStatus = null;
        if (request.Status == PostponeRequestStatus.Pending)
        {
            var sourceWeekStart = WeekStartFor(allocation.AllocationDate);
            var targetWeekStart = WeekStartFor(request.RequestedDate);
            if (targetWeekStart != sourceWeekStart)
            {
                var targetAllocation = await _db.JmdoTaskAllocations.AsNoTracking()
                    .Where(a => a.SubmittedByUserId == allocation.SubmittedByUserId
                        && a.AllocationDate >= targetWeekStart && a.AllocationDate < targetWeekStart.AddDays(7)
                        && a.Status != JmdoTaskAllocationStatus.Rejected)
                    .FirstOrDefaultAsync();
                targetWeekStatus = targetAllocation?.Status.ToString();
            }
        }

        return new PostponeRequestRowDto
        {
            Id = request.Id,
            DealerRowId = dealerRow.Id,
            DealerId = EffectiveDealerId(dealerRow),
            DealerName = dealerRow.DealerName,
            DealerCode = dealerRow.DealerCode,
            JmdoName = info?.Name ?? "Unknown JMDO",
            JmdoCode = info?.EmployeeCode,
            Location = info?.HeadquarterName,
            OriginalPlannedDay = request.OriginalPlannedDay,
            OriginalPlannedDate = request.OriginalPlannedDate,
            DealerTaskStatus = dealerRow.Status,
            RequestedDate = request.RequestedDate,
            Reason = request.Reason,
            RequestedAt = request.RequestedAt,
            Status = request.Status.ToString(),
            ReviewedAt = request.ReviewedAt,
            ReviewRemarks = request.ReviewRemarks,
            ApprovedDate = request.ApprovedDate,
            TargetWeekAllocationStatus = targetWeekStatus
        };
    }

    // Shared by every edit/approve endpoint: loads the allocation, enforces HQ
    // scope, and rejects edits once it's no longer Pending (already reviewed) -
    // except for Admin, who the business wants to still be able to adjust a
    // dealer/date/target/etc. on an allocation even after the MDO has approved it.
    private async Task<(JmdoTaskAllocation? Allocation, ActionResult? Forbidden)> LoadEditableAllocation(int id)
    {
        var allocation = await _db.JmdoTaskAllocations.FindAsync(id);
        if (allocation == null)
            return (null, NotFound());

        var forbidden = CheckHqScope(allocation);
        if (forbidden != null)
            return (null, forbidden);

        if (allocation.Status != JmdoTaskAllocationStatus.Pending && !User.IsInRole("Admin"))
            return (null, BadRequest(new { Success = false, Message = "This allocation has already been reviewed." }));

        return (allocation, null);
    }

    private ActionResult? CheckHqScope(JmdoTaskAllocation allocation)
    {
        if (User.IsInRole("Admin"))
            return null;

        var hqId = CurrentHqId();
        if (hqId is not > 0 || allocation.HeadquarterId != hqId)
            return Forbid();

        return null;
    }

    private async Task<(string Name, string? EmployeeCode, string? HeadquarterName)?> GetJmdoInfoAsync(string userId)
    {
        var info = await (
            from login in _db.Employeelogins
            join emp in _db.EmployeeInformation on login.EmployeeInformationID equals emp.Id
            join hq in _db.Headquarters on login.HeadquartersId equals hq.Id into hqJoin
            from hq in hqJoin.DefaultIfEmpty()
            where login.UserId == userId
            select new { emp.Name, emp.EmployeeCode, HeadquarterName = hq != null ? hq.HeadquarterName : null }
            ).FirstOrDefaultAsync();

        return info == null ? null : (info.Name, info.EmployeeCode, info.HeadquarterName);
    }

    // The one external dealer id used everywhere outside this file (DTOs, TaskKey, status
    // matching): DealerRegistrationId for a new-style row, or the legacy SubDealerId negated for
    // an old one - negating keeps the two id spaces from ever colliding (DealerRegistration and
    // SubDealerRegistration both start their own ids at 1, so the same positive number can be a
    // real but completely different dealer in each table). See JmdoTaskAllocationDealer's own doc
    // comment for why these were kept as two separate columns instead of one reinterpreted column.
    private static int EffectiveDealerId(JmdoTaskAllocationDealer d) => d.DealerRegistrationId ?? -d.SubDealerId;

    // Read-only lookup mirroring UpdateMyTaskStatus's own TaskKey dispatch (dealer_/prog_/spcm/
    // soil/pos), used only to tell a genuine YetToStart -> InProgress transition apart from a
    // resend of an already-InProgress status (see UpdateMyTaskStatus's attendance-gate comment).
    // Defaults to YetToStart for an unrecognized/not-found key - the same, already-existing
    // NotFound response further down in UpdateMyTaskStatus is what actually surfaces that case to
    // the caller; this only decides whether the attendance gate applies before getting there.
    private static AllocTaskStatus CurrentTaskStatus(JmdoTaskAllocation allocation, string? taskKey)
    {
        var key = taskKey?.Trim() ?? string.Empty;

        if (key.StartsWith("dealer_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.AsSpan("dealer_".Length), out var dealerId))
        {
            return allocation.Dealers.FirstOrDefault(d => EffectiveDealerId(d) == dealerId)?.Status ?? AllocTaskStatus.YetToStart;
        }
        if (key.StartsWith("prog_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.AsSpan("prog_".Length), out var csr1Id))
        {
            return allocation.Programs.FirstOrDefault(p => p.Csr1Id == csr1Id)?.Status ?? AllocTaskStatus.YetToStart;
        }

        return key.ToLowerInvariant() switch
        {
            "spcm" => allocation.SpcmStatus,
            "soil" or "soilsample" => allocation.SoilSampleStatus,
            "pos" or "posliquidation" => allocation.PosLiquidationStatus,
            _ => AllocTaskStatus.YetToStart
        };
    }

    // Canonicalizes the 7 input forms CurrentTaskStatus above already resolves down to 5 real
    // targets, so every JmdoTaskTrackingLink is keyed consistently regardless of which synonym the
    // caller used ("dealer"/"dealer_{id}" must link to the same session as each other; likewise
    // "mdprogram"/"prog_{id}", "soil"/"soilsample", "pos"/"posliquidation"). This also lets
    // CreateCloseout - which only has a JmdoCloseoutKind enum, no raw TaskKey string - independently
    // compute the matching "spcm"/"posliquidation" key without needing one passed in.
    //
    // Only meaningful to call once the caller already knows the task resolves to something real (the
    // dispatch block's own NotFound checks run first in UpdateMyTaskStatus) - returns null for the
    // two bare synonyms only when there's genuinely nothing on the allocation to resolve to, which
    // the tracking helpers below treat as "don't touch tracking for this call" rather than erroring.
    private static string? CanonicalTaskKey(JmdoTaskAllocation allocation, string? taskKey)
    {
        var key = taskKey?.Trim() ?? string.Empty;

        if (key.StartsWith("dealer_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.AsSpan("dealer_".Length), out var dealerId))
        {
            return $"dealer_{dealerId}";
        }
        if (key.StartsWith("prog_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.AsSpan("prog_".Length), out var csr1Id))
        {
            return $"prog_{csr1Id}";
        }
        if (string.Equals(key, "spcm", StringComparison.OrdinalIgnoreCase))
            return "spcm";
        if (string.Equals(key, "soil", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "soilsample", StringComparison.OrdinalIgnoreCase))
            return "soilsample";
        if (string.Equals(key, "pos", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "posliquidation", StringComparison.OrdinalIgnoreCase))
            return "posliquidation";
        if (string.Equals(key, "dealer", StringComparison.OrdinalIgnoreCase))
        {
            var dealer = allocation.Dealers.FirstOrDefault();
            return dealer is null ? null : $"dealer_{EffectiveDealerId(dealer)}";
        }
        if (string.Equals(key, "mdprogram", StringComparison.OrdinalIgnoreCase))
        {
            var program = allocation.Programs.FirstOrDefault();
            return program is null ? null : $"prog_{program.Csr1Id}";
        }

        return null;
    }

    // Ending a task-owned session (ReleaseTaskTrackingAsync below) and reusing it for a new task
    // (here) are two different operations against the same JMDOTrackingSession row from two
    // different call sites. A single atomic UPDATE only protects one side against another call of
    // itself - it does nothing to stop a concurrent reuse from reading the session as Active and
    // inserting a fresh link for it a moment after (or before) a release's UPDATE commits. Both
    // methods therefore take a genuine Postgres row lock (SELECT ... FOR UPDATE inside an explicit
    // transaction) on the same session row and hold it for their whole read-decide-write sequence -
    // whichever call reaches the lock first proceeds against truthful data; the other blocks until
    // the first transaction commits/rolls back, then re-reads guaranteed-fresh state.
    //
    // Commits its own transaction fully before returning, independently of the caller's own
    // SaveChangesAsync for the task's status fields - holding this row lock open across the
    // caller's unrelated status mutations too would needlessly widen its scope for no benefit.
    // Returns null (no tracking touched) if today's attendance row is missing - should be
    // unreachable in practice since this is only ever called once UpdateMyTaskStatus's own
    // attendance gate has already passed for a genuine start.
    private static bool IsValidCoordinate(double? latitude, double? longitude)
    {
        if (latitude is null || longitude is null) return false;
        if (double.IsNaN(latitude.Value) || double.IsInfinity(latitude.Value)) return false;
        if (double.IsNaN(longitude.Value) || double.IsInfinity(longitude.Value)) return false;
        return latitude.Value is >= -90 and <= 90 && longitude.Value is >= -180 and <= 180;
    }

    private async Task<JMDOTrackingSession?> GetOrCreateTaskTrackingSessionAsync(
        string userId, int allocationId, string canonicalKey, double? latitude, double? longitude, double? accuracy)
    {
        var today = IndiaNow().Date;
        var localToday = DateTime.Today;
        var attendance = await _db.JMDOAttendances
            .Where(a => a.UserId == userId && (a.Date == today || a.Date == localToday || (a.Date >= today.AddDays(-1) && a.Date <= today.AddDays(1))))
            .OrderByDescending(a => a.Date)
            .ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync();
        if (attendance is null) return null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var locked = await _db.JMDOTrackingSessions
                    .FromSqlInterpolated($"SELECT * FROM \"JMDOTrackingSessions\" WHERE \"UserId\" = {userId} AND \"Status\" = 0 FOR UPDATE")
                    .ToListAsync();
                var existing = locked.FirstOrDefault();
                var now = IndiaNow();

                if (existing is not null && existing.Ownership == JMDOTrackingSessionOwnership.TaskStarted)
                {
                    // Opportunistic orphan reconciliation: a previous ReleaseTaskTrackingAsync should
                    // have ended this session but didn't commit (crash/swallowed exception between
                    // its own steps). Safe to check now - the row lock above guarantees no concurrent
                    // insert can land a new link while this runs. End it and fall through to "no
                    // existing session" rather than reusing something nothing depends on anymore.
                    // have ended this session but didn't commit. Safe to check now.
                    var hasLinks = await _db.JmdoTaskTrackingLinks.AnyAsync(l => l.TrackingSessionId == existing.Id);
                    if (!hasLinks)
                    {
                        var orphanLastPoint = await _db.JMDOTrackingPoints
                            .Where(p => p.TrackingSessionId == existing.Id)
                            .OrderByDescending(p => p.RecordedAt)
                            .FirstOrDefaultAsync();
                        existing.EndTime = now;
                        existing.Duration = now - existing.StartTime;
                        existing.Status = JMDOTrackingSessionStatus.TaskEnded;
                        existing.EndLatitude = orphanLastPoint?.Latitude;
                        existing.EndLongitude = orphanLastPoint?.Longitude;
                        existing.UpdatedAt = now;
                        await _db.SaveChangesAsync();
                        existing = null;
                    }
                }

                JMDOTrackingSession session;
                if (existing is not null)
                {
                    // Genuinely still depended-on (has links), or Manual - reuse as-is, never touch
                    // its StartLatitude/Longitude/Ownership.
                    session = existing;
                }
                else
                {
                    var startLat = latitude ?? attendance.AttendanceLatitude;
                    var startLng = longitude ?? attendance.AttendanceLongitude;

                    session = new JMDOTrackingSession
                    {
                        AttendanceId = attendance.Id,
                        UserId = userId,
                        UserName = User.Identity?.Name,
                        StartTime = now,
                        StartLatitude = startLat,
                        StartLongitude = startLng,
                        Status = JMDOTrackingSessionStatus.Active,
                        Ownership = JMDOTrackingSessionOwnership.TaskStarted,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    _db.JMDOTrackingSessions.Add(session);
                    await _db.SaveChangesAsync(); // need session.Id before the point/link below
                    try
                    {
                        await _db.SaveChangesAsync();
                    }
                    catch (DbUpdateException)
                    {
                        _db.Entry(session).State = EntityState.Detached;
                        session = await _db.JMDOTrackingSessions
                            .FirstOrDefaultAsync(s => s.UserId == userId && s.Status == JMDOTrackingSessionStatus.Active);
                        if (session is null) throw;
                    }

                    if (startLat.HasValue && startLng.HasValue && IsValidCoordinate(startLat, startLng))
                    {
                        _db.JMDOTrackingPoints.Add(new JMDOTrackingPoint
                        {
                            TrackingSessionId = session.Id,
                            Latitude = startLat.Value,
                            Longitude = startLng.Value,
                            Accuracy = accuracy,
                            RecordedAt = now,
                            CreatedAt = now,
                            DeviceCapturedAt = now
                        });
                        await _db.SaveChangesAsync();
                    }
                }

                var linkExists = await _db.JmdoTaskTrackingLinks
                    .AnyAsync(l => l.AllocationId == allocationId && l.TaskKey == canonicalKey);
                if (!linkExists)
                {
                    _db.JmdoTaskTrackingLinks.Add(new JmdoTaskTrackingLink
                    {
                        UserId = userId,
                        AllocationId = allocationId,
                        TaskKey = canonicalKey,
                        TrackingSessionId = session.Id,
                        CreatedAt = now
                    });
                    try
                    {
                        await _db.SaveChangesAsync();
                    }
                    catch (DbUpdateException)
                    {
                        var staged = _db.ChangeTracker.Entries<JmdoTaskTrackingLink>()
                            .FirstOrDefault(e => e.Entity.AllocationId == allocationId && e.Entity.TaskKey == canonicalKey);
                        if (staged is not null) staged.State = EntityState.Detached;
                    }
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return session;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // A concurrent request won either the per-user-Active-session race or the
                // (AllocationId, TaskKey) link race. Roll back, detach anything this attempt staged
                // so the change tracker isn't left holding phantom Added entities, then retry once -
                // the fresh FOR UPDATE read will see whatever the other request just committed.
                await tx.RollbackAsync();
                foreach (var entry in _db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
                    entry.State = EntityState.Detached;
            }
        }

        return null;
    }

    // Shared by both the manual-Completed path in UpdateMyTaskStatus and CreateCloseout's SPCM/PoS
    // auto-complete - one method, two call sites, never a divergent copy. Never throws: a
    // tracking-cleanup failure must never undo or block a task completion that's already been
    // saved by the time this runs (always called after the caller's own SaveChangesAsync commits).
    private async Task ReleaseTaskTrackingAsync(string userId, int allocationId, string? canonicalKey)
    {
        if (string.IsNullOrEmpty(canonicalKey)) return;

        try
        {
            var link = await _db.JmdoTaskTrackingLinks
                .FirstOrDefaultAsync(l => l.AllocationId == allocationId && l.TaskKey == canonicalKey);
            if (link is null) return; // nothing was ever linked - closure must never be blocked by this
            if (link is null) return;

            var sessionId = link.TrackingSessionId;
            _db.JmdoTaskTrackingLinks.Remove(link);
            await _db.SaveChangesAsync(); // persisted before anything else runs
            await _db.SaveChangesAsync();

            var ownershipCheck = await _db.JMDOTrackingSessions
                .AsNoTracking()
                .Where(s => s.Id == sessionId)
                .Select(s => (JMDOTrackingSessionOwnership?)s.Ownership)
                .FirstOrDefaultAsync();
            if (ownershipCheck is null or JMDOTrackingSessionOwnership.Manual)
                return; // never touch a manually-started session from task closure

            await using var tx = await _db.Database.BeginTransactionAsync();

            // Same row lock GetOrCreateTaskTrackingSessionAsync takes on this same session row -
            // this is what actually serializes the two methods against each other.
            var locked = await _db.JMDOTrackingSessions
                .FromSqlInterpolated($"SELECT * FROM \"JMDOTrackingSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE")
                .ToListAsync();
            var session = locked.FirstOrDefault();
            if (session is null || session.Status != JMDOTrackingSessionStatus.Active
                || session.Ownership == JMDOTrackingSessionOwnership.Manual)
            {
                await tx.CommitAsync();
                return;
            }

            var remaining = await _db.JmdoTaskTrackingLinks.CountAsync(l => l.TrackingSessionId == sessionId);
            if (remaining > 0)
            {
                // A concurrent task-start legitimately claimed this session while this request was
                // between deleting its own link and acquiring the lock - leave it Active.
                await tx.CommitAsync();
                return;
            }

            var lastPoint = await _db.JMDOTrackingPoints
                .Where(p => p.TrackingSessionId == sessionId)
                .OrderByDescending(p => p.RecordedAt)
                .FirstOrDefaultAsync();

            var now = IndiaNow();
            session.EndTime = now;
            session.Duration = now - session.StartTime;
            session.Status = JMDOTrackingSessionStatus.TaskEnded;
            session.EndLatitude = lastPoint?.Latitude; // from the session's own last point - never a
            session.EndLongitude = lastPoint?.Longitude; // fabricated "current" fix
            session.EndLatitude = lastPoint?.Latitude;
            session.EndLongitude = lastPoint?.Longitude;
            session.UpdatedAt = now;

            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch (Exception ex)
        {
            // Swallowed on purpose - the orphan check in GetOrCreateTaskTrackingSessionAsync (next
            // time this user starts anything) and the existing 24h stale-sweep
            // (JMDOTrackingController.CloseStaleSessionsAsync) both self-heal a session this leaves
            // behind; a thrown exception here must never surface as a failed task completion.
            _logger.LogWarning(ex,
                "ReleaseTaskTrackingAsync failed for user {UserId}, allocation {AllocationId}, task {TaskKey} - leaving cleanup to the self-healing paths.",
                userId, allocationId, canonicalKey);
        }
    }

    // District/Taluk aren't snapshotted on JmdoTaskAllocationDealer (only DealerName/DealerCode
    // are) - resolved from the live dealer-master row, DealerRegistration for a new-style row or
    // SubDealerRegistration for a legacy one, keyed by EffectiveDealerId so callers can look up
    // either kind the same way.
    private async Task<Dictionary<int, (int? DistrictId, string? Taluk)>> GetDealerLocationsAsync(
        IEnumerable<JmdoTaskAllocationDealer> dealers)
    {
        var result = new Dictionary<int, (int?, string?)>();

        var newIds = dealers.Where(d => d.DealerRegistrationId.HasValue)
            .Select(d => d.DealerRegistrationId!.Value).Distinct().ToList();
        if (newIds.Count > 0)
        {
            var rows = await _db.DealerRegistrations.AsNoTracking()
                .Where(d => newIds.Contains(d.Id))
                .Select(d => new { d.Id, d.DistrictId, d.Taluk })
                .ToListAsync();
            foreach (var r in rows) result[r.Id] = (r.DistrictId, r.Taluk);
        }

        var legacyIds = dealers.Where(d => !d.DealerRegistrationId.HasValue)
            .Select(d => d.SubDealerId).Distinct().ToList();
        if (legacyIds.Count > 0)
        {
            var rows = await _db.SubDealerRegistrations.AsNoTracking()
                .Where(d => legacyIds.Contains(d.Id))
                .Select(d => new { d.Id, d.DistrictId, d.Taluk })
                .ToListAsync();
            foreach (var r in rows) result[-r.Id] = (r.DistrictId, r.Taluk);
        }

        return result;
    }

    // Only ever looked up for new-style rows (DealerRegistrationId set) - a legacy row
    // (pre-dealer-source-switch) has no reliable DealerRegistration-keyed transaction history to
    // find, so it's simply left out of the id list passed to IDealerInsightService and the card
    // shows "—", exactly as it always has.
    private static IEnumerable<int> DealerRegistrationIdsOf(IEnumerable<JmdoTaskAllocationDealer> dealers) =>
        dealers.Where(d => d.DealerRegistrationId.HasValue).Select(d => d.DealerRegistrationId!.Value);

    // Batched lookup of "does this dealer row have a Pending postpone request", keyed by
    // JmdoTaskAllocationDealer.Id - one query per response-building call site, not per row.
    private async Task<Dictionary<int, (int Id, DateTime RequestedDate)>> GetPendingPostponeByRowIdAsync(
        IEnumerable<int> dealerRowIds)
    {
        var ids = dealerRowIds.Distinct().ToList();
        if (ids.Count == 0) return new();

        return await _db.JmdoDealerVisitPostponeRequests.AsNoTracking()
            .Where(r => r.Status == PostponeRequestStatus.Pending && ids.Contains(r.DealerRowId))
            .ToDictionaryAsync(r => r.DealerRowId, r => (r.Id, r.RequestedDate));
    }

    // Server-side enforcement that a dealer row with an open postpone request can't be acted on
    // by any other write path (Start/Stop, close-out, MDO's own date edit/removal) while that
    // request is unresolved - the UI hiding those actions is a courtesy, not the real guard.
    private async Task<bool> HasPendingPostponeRequestAsync(int dealerRowId) =>
        await _db.JmdoDealerVisitPostponeRequests.AnyAsync(
            r => r.DealerRowId == dealerRowId && r.Status == PostponeRequestStatus.Pending);

    private static JmdoTaskAllocationResponseDto ToResponseDto(
        JmdoTaskAllocation allocation,
        List<JmdoTaskAllocationDealer> dealers,
        List<JmdoTaskAllocationProgram> programs,
        List<JmdoTaskCloseout>? closeouts = null,
        Dictionary<int, (string? SanctionNo, DateTime? CSR1Date)>? csr1Lookup = null,
        Dictionary<int, DealerInsightDto>? dealerInsights = null,
        Dictionary<int, (int Id, DateTime RequestedDate)>? pendingPostponeByRowId = null,
        List<JmdoTaskAllocationUnavailableDay>? unavailableDays = null) => new()
    {
        Id = allocation.Id,
        AllocationDate = allocation.AllocationDate,
        Status = allocation.Status.ToString(),
        SubmittedAt = allocation.SubmittedAt,
        DealerCount = dealers.Count,
        ProgramCount = programs.Count,
        UnavailableDays = (unavailableDays ?? new List<JmdoTaskAllocationUnavailableDay>())
            .OrderBy(u => u.Day)
            .Select(u => new JmdoUnavailableDayDto
            {
                Day = u.Day,
                ReasonId = u.UnavailabilityReasonId,
                ReasonName = u.ReasonName,
                Date = u.UnavailableDate
            }).ToList(),
        DealerAssignments = dealers.Select(d =>
        {
            DealerInsightDto? insight = null;
            if (d.DealerRegistrationId.HasValue)
                dealerInsights?.TryGetValue(d.DealerRegistrationId.Value, out insight);
            (int Id, DateTime RequestedDate)? pending = null;
            if (pendingPostponeByRowId != null && pendingPostponeByRowId.TryGetValue(d.Id, out var pendingValue))
                pending = pendingValue;
            return new JmdoDealerAssignmentResponseDto
            {
                DealerId = EffectiveDealerId(d),
                DealerName = d.DealerName,
                DealerCode = d.DealerCode,
                Day = d.PlannedDay,
                PlannedDate = d.PlannedDate,
                Status = d.Status,
                StartedAt = d.StartedAt,
                CompletedAt = d.CompletedAt,
                StartPlaceName = d.StartPlaceName,
                Priority = d.Priority,
                IfmsId = insight?.IfmsId,
                PosLiquidationQty = insight?.PosLiquidationQty,
                PosLiquidationDate = insight?.PosLiquidationDate,
                PendingAckQty = insight?.PendingAckQty,
                RowId = d.Id,
                PendingPostponeRequestId = pending?.Id,
                PendingPostponeRequestedDate = pending?.RequestedDate
            };
        }).ToList(),
        Programs = programs.Select(p =>
        {
            var meta = csr1Lookup != null && csr1Lookup.TryGetValue(p.Csr1Id, out var m) ? m : default;
            return new JmdoAllocationProgramRowDto
            {
                RowId = p.Id,
                Csr1Id = p.Csr1Id,
                ProgramMasterId = p.ProgramMasterId,
                ProgramName = p.ProgramName,
                Budget = p.Budget,
                Status = p.Status,
                StartedAt = p.StartedAt,
                CompletedAt = p.CompletedAt,
                StartPlaceName = p.StartPlaceName,
                SanctionNo = meta.SanctionNo,
                SanctionDate = meta.CSR1Date
            };
        }).ToList(),
        SpcmTarget = allocation.SpcmTarget,
        SoilSampleTarget = allocation.SoilSampleTarget,
        UreaTarget = allocation.UreaTarget,
        DapTarget = allocation.DapTarget,
        NpsTarget = allocation.NpsTarget,
        OthersTarget = allocation.OthersTarget,
        SpcmStatus = allocation.SpcmStatus,
        SoilSampleStatus = allocation.SoilSampleStatus,
        PosLiquidationStatus = allocation.PosLiquidationStatus,
        SpcmStartedAt = allocation.SpcmStartedAt,
        SoilSampleStartedAt = allocation.SoilSampleStartedAt,
        PosLiquidationStartedAt = allocation.PosLiquidationStartedAt,
        SpcmCompletedAt = allocation.SpcmCompletedAt,
        SoilSampleCompletedAt = allocation.SoilSampleCompletedAt,
        PosLiquidationCompletedAt = allocation.PosLiquidationCompletedAt,
        SpcmStartPlaceName = allocation.SpcmStartPlaceName,
        SoilSampleStartPlaceName = allocation.SoilSampleStartPlaceName,
        PosLiquidationStartPlaceName = allocation.PosLiquidationStartPlaceName,
        Closeouts = (closeouts ?? new()).Select(c => new JmdoTaskCloseoutDto
        {
            Id = c.Id,
            Kind = c.Kind,
            SubDealerId = c.SubDealerId,
            Csr1Id = c.Csr1Id,
            Outcome = c.Outcome,
            Remarks = c.Remarks,
            AchievedTarget = c.AchievedTarget,
            ReceiptNumber = c.ReceiptNumber,
            Amount = c.Amount,
            PaymentDate = c.PaymentDate,
            TransactionNumber = c.TransactionNumber,
            BankName = c.BankName,
            PaymentByName = c.PaymentByName,
            BooksAccountedInFavourOf = c.BooksAccountedInFavourOf,
            Urea = c.Urea,
            Nps = c.Nps,
            Dap = c.Dap,
            Other = c.Other,
            FilePath = c.FilePath,
            FileName = c.FileName,
            CreatedAt = c.CreatedAt,
            Products = c.Products.Select(p => new ProductLineDto
            {
                ProductGroupId = p.ProductGroupId,
                ProductId = p.ProductId,
                ProductGroupName = p.ProductGroupName,
                ProductName = p.ProductName,
                StockText = p.StockText
            }).ToList()
        }).ToList()
    };
}
