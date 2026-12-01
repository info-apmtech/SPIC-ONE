using System;
using System.Collections.Generic;
using SPIC.Core.Entities;

namespace SPIC.Core.DTOs
{
    public class JmdoDealerDayAssignmentDto
    {
        public int DealerId { get; set; }
        public DayOfWeek Day { get; set; }
    }

    public class JmdoUnavailableDayDto
    {
        public DayOfWeek Day { get; set; }
        public int ReasonId { get; set; }
        public string? ReasonName { get; set; }
        public DateTime? Date { get; set; }
    }

    public class JmdoTaskAllocationCreateDto
    {
        public List<JmdoDealerDayAssignmentDto> DealerAssignments { get; set; } = new();
        public List<JmdoUnavailableDayDto> UnavailableDays { get; set; } = new();
        public int? SpcmTarget { get; set; }
        public int? SoilSampleTarget { get; set; }
        public List<int> ProgramIds { get; set; } = new();
        public int? UreaTarget { get; set; }
        public int? DapTarget { get; set; }
        public int? NpsTarget { get; set; }
        public int? OthersTarget { get; set; }
        // Which Sun-Sat week this submission plans for - any date within that week works, the
        // server only uses it to find that week's Sunday. Null means "this week" (the original,
        // only-ever-current-week behaviour), so existing callers need no change.
        public DateTime? WeekStart { get; set; }
    }

    public class JmdoDealerAssignmentResponseDto
    {
        public int DealerId { get; set; }
        public string DealerName { get; set; } = "";
        public string DealerCode { get; set; } = "";
        public DayOfWeek? Day { get; set; }
        public DateTime? PlannedDate { get; set; }
        public AllocTaskStatus Status { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? StartPlaceName { get; set; }
        // Set by the MDO during review, not by the JMDO at submission - optional, defaults to Normal.
        public DealerTaskPriority Priority { get; set; }

        /// <summary>JmdoTaskAllocationDealer.Id - the specific row, unlike DealerId (EffectiveDealerId)
        /// which is ambiguous if the same dealer is scheduled more than once in a week. This is what
        /// the postpone-request endpoints key on.</summary>
        public int RowId { get; set; }

        /// <summary>Non-null only while a postpone request for this row is Pending - lets the UI show
        /// a "Postpone Requested" badge instead of the normal Start/Stop action.</summary>
        public int? PendingPostponeRequestId { get; set; }
        public DateTime? PendingPostponeRequestedDate { get; set; }

        // Resolved from this dealer's own Excel-upload transaction history (DptReport/
        // SalesCompanySale/SalesWholesaler/WholesalerStockAsOnToday/SalesAndReceipt), matched by
        // DealerRegistrationId - null when this dealer has no matching upload history yet.
        public int? IfmsId { get; set; }
        public decimal? PosLiquidationQty { get; set; }
        public DateTime? PosLiquidationDate { get; set; }
        public decimal? PendingAckQty { get; set; }
        public string? PendingAckStatus { get; set; }
    }

    public class JmdoTaskAllocationResponseDto
    {
        public int Id { get; set; }
        public DateTime AllocationDate { get; set; }
        public string Status { get; set; } = "";
        public DateTime SubmittedAt { get; set; }

        public int DealerCount { get; set; }
        public int ProgramCount { get; set; }
        public List<JmdoDealerAssignmentResponseDto> DealerAssignments { get; set; } = new();
        public List<JmdoUnavailableDayDto> UnavailableDays { get; set; } = new();
        public List<JmdoAllocationProgramRowDto> Programs { get; set; } = new();
        public int? SpcmTarget { get; set; }
        public int? SoilSampleTarget { get; set; }
        public int? UreaTarget { get; set; }
        public int? DapTarget { get; set; }
        public int? NpsTarget { get; set; }
        public int? OthersTarget { get; set; }

        // Field-work progress - distinct from the "Status" above, which is the MDO's
        // approval status of the whole week's submission.
        public AllocTaskStatus SpcmStatus { get; set; }
        public AllocTaskStatus SoilSampleStatus { get; set; }
        public AllocTaskStatus PosLiquidationStatus { get; set; }
        public DateTime? SpcmStartedAt { get; set; }
        public DateTime? SoilSampleStartedAt { get; set; }
        public DateTime? PosLiquidationStartedAt { get; set; }
        public DateTime? SpcmCompletedAt { get; set; }
        public DateTime? SoilSampleCompletedAt { get; set; }
        public DateTime? PosLiquidationCompletedAt { get; set; }
        public string? SpcmStartPlaceName { get; set; }
        public string? SoilSampleStartPlaceName { get; set; }
        public string? PosLiquidationStartPlaceName { get; set; }

        public List<JmdoTaskCloseoutDto> Closeouts { get; set; } = new();
    }

    // One row on the MDO's "Allocation Requests" list (pending-approval queue). Admin also sees
    // already-approved rows here (so they have somewhere to reopen one for a post-approval edit),
    // hence Status is included - MDO/MO only ever see Pending rows, so it's always "Pending" for them.
    public class PendingAllocationRowDto
    {
        public int AllocationId { get; set; }
        public string Status { get; set; } = "";
        public string JmdoName { get; set; } = "";
        public string? JmdoCode { get; set; }
        public string? Location { get; set; }
        public DateTime SubmittedAt { get; set; }
        public int DealerCount { get; set; }
        public int? SpcmTarget { get; set; }
        public int? SoilSampleTarget { get; set; }
        public int ProgramCount { get; set; }
        public int? UreaTarget { get; set; }
        public int? DapTarget { get; set; }
        public int? NpsTarget { get; set; }
        public int? OthersTarget { get; set; }
        // How many of the 4 PoS liquidation target fields (Urea/DAP/NPS/Others)
        // were filled in - there's no single "liquidation quantity" field to sum.
        public int PosLiquidationFieldCount { get; set; }
        // Minimal per-dealer info so the client can filter rows by District/Taluk/Dealer the
        // same way TasksAllocation.razor's own Dealer tab filters its dealer grid - this list
        // only needs to be enough to drive those three dropdowns, not full dealer details.
        public List<PendingAllocationDealerFilterDto> Dealers { get; set; } = new();
    }

    public class PendingAllocationDealerFilterDto
    {
        public int SubDealerId { get; set; }
        public string DealerName { get; set; } = "";
        public string DealerCode { get; set; } = "";
        public int? DistrictId { get; set; }
        public string? Taluk { get; set; }
    }

    // Full detail for the MDO's Review page - one allocation, editable before approval.
    public class JmdoAllocationDetailDto
    {
        public int Id { get; set; }
        public string Status { get; set; } = "";
        public string JmdoName { get; set; } = "";
        public string? JmdoCode { get; set; }
        public string? Location { get; set; }
        public DateTime SubmittedAt { get; set; }
        // The week's Sunday this allocation is for - lets the review page constrain dealer task
        // dates to the JMDO's actual allocated week instead of any arbitrary date.
        public DateTime AllocationDate { get; set; }
        public int? HeadquarterId { get; set; }
        public List<JmdoAllocationDealerRowDto> Dealers { get; set; } = new();
        public List<JmdoAllocationProgramRowDto> Programs { get; set; } = new();
        public int? SpcmTarget { get; set; }
        public int? SoilSampleTarget { get; set; }
        public int? UreaTarget { get; set; }
        public int? DapTarget { get; set; }
        public int? NpsTarget { get; set; }
        public int? OthersTarget { get; set; }
    }

    public class JmdoAllocationDealerRowDto
    {
        public int RowId { get; set; }
        public int SubDealerId { get; set; }
        public string DealerName { get; set; } = "";
        public string DealerCode { get; set; } = "";
        // Weekday the JMDO picked at submission (Step 1's Sun-Sat tabs).
        public DayOfWeek? Day { get; set; }
        // Exact calendar date the MDO pins this task to during review - set
        // separately from Day, which stays whatever the JMDO originally picked.
        public DateTime? PlannedDate { get; set; }
        // Set by the MDO during review, not by the JMDO at submission - optional, defaults to Normal.
        public DealerTaskPriority Priority { get; set; }
        // Resolved from the live DealerRegistration row (not snapshotted at submission like
        // DealerName/DealerCode) so the District/Taluk filters on this page reflect the dealer's
        // current location, not whatever it was when the JMDO submitted.
        public int? DistrictId { get; set; }
        public string? Taluk { get; set; }

        // Same meaning as JmdoDealerAssignmentResponseDto's fields - see there.
        public int? IfmsId { get; set; }
        public decimal? PosLiquidationQty { get; set; }
        public DateTime? PosLiquidationDate { get; set; }
        public decimal? PendingAckQty { get; set; }
        public string? PendingAckStatus { get; set; }
    }

    public class JmdoAllocationProgramRowDto
    {
        public int RowId { get; set; }
        public int Csr1Id { get; set; }
        public int ProgramMasterId { get; set; }
        public string ProgramName { get; set; } = "";
        public decimal Budget { get; set; }
        public AllocTaskStatus Status { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? StartPlaceName { get; set; }
        public string? SanctionNo { get; set; }
        public DateTime? SanctionDate { get; set; }
    }

    public class AddDealerToAllocationDto
    {
        public int DealerId { get; set; }
        public DateTime? PlannedDate { get; set; }
        public DealerTaskPriority Priority { get; set; } = DealerTaskPriority.Normal;
    }

    public class UpdateDealerPlannedDateDto
    {
        public DateTime? PlannedDate { get; set; }
    }

    public class UpdateDealerPriorityDto
    {
        public DealerTaskPriority Priority { get; set; }
    }

    public class AddProgramToAllocationDto
    {
        public int Csr1Id { get; set; }
    }

    public class UpdateAllocationTargetsDto
    {
        public int? SpcmTarget { get; set; }
        public int? SoilSampleTarget { get; set; }
        public int? UreaTarget { get; set; }
        public int? DapTarget { get; set; }
        public int? NpsTarget { get; set; }
        public int? OthersTarget { get; set; }
    }

    // Sent from TaskDetail's Start/Stop buttons. TaskKey reuses the exact same string
    // convention the client already builds for itself ("dealer_{subDealerId}",
    // "prog_{csr1Id}", "spcm", "soil", "pos") so the server and client never need two
    // separate ideas of "which task is this".
    public class UpdateTaskStatusDto
    {
        public string TaskKey { get; set; } = "";
        public AllocTaskStatus Status { get; set; }
        // Reverse-geocoded on the client at the moment of capture (Start) and sent up alongside
        // the status change, so the server can cache it next to StartedAt - only meaningful when
        // Status is InProgress.
        public string? PlaceName { get; set; }
        // The same GPS fix TaskDetail already captures for PlaceName above, reused (not re-captured)
        // as the start point if this start needs to create a brand-new task-owned tracking session -
        // only meaningful when Status is InProgress, and only used when no existing Active session
        // is found to reuse. See JmdoTaskAllocationController.GetOrCreateTaskTrackingSessionAsync.
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? Accuracy { get; set; }
    }

    // Request body for POST api/JmdoTaskAllocation/postpone-requests - a JMDO asking to move
    // one dealer visit to a different date (possibly a different week), pending MDO approval.
    public class CreatePostponeRequestDto
    {
        public int DealerRowId { get; set; }
        public DateTime RequestedDate { get; set; }
        public string Reason { get; set; } = "";
    }

    // Request body for the Approve endpoint - ApprovedDate lets the MDO pin a different date
    // than what the JMDO originally requested, same "reviewer can adjust before confirming"
    // precedent as UpdateDealerPlannedDateDto; null means "use the JMDO's own RequestedDate".
    public class ReviewPostponeRequestDto
    {
        public DateTime? ApprovedDate { get; set; }
        public string? ReviewRemarks { get; set; }
    }

    public class RejectPostponeRequestDto
    {
        public string? ReviewRemarks { get; set; }
    }

    // One row on the MDO's "Postpone Requests" tab (AllocationRequests.razor) or the JMDO's own
    // postpone history list.
    public class PostponeRequestRowDto
    {
        public int Id { get; set; }
        public int DealerRowId { get; set; }
        public int DealerId { get; set; } // EffectiveDealerId, display only
        public string DealerName { get; set; } = "";
        public string DealerCode { get; set; } = "";
        public string JmdoName { get; set; } = "";
        public string? JmdoCode { get; set; }
        public string? Location { get; set; }
        public DayOfWeek? OriginalPlannedDay { get; set; }
        public DateTime? OriginalPlannedDate { get; set; }
        // The visit's CURRENT execution status (not the postpone request's own Status below) -
        // lets the reviewer see e.g. "InProgress" so they know real progress is on the line.
        public AllocTaskStatus DealerTaskStatus { get; set; }
        public DateTime RequestedDate { get; set; }
        public string Reason { get; set; } = "";
        public DateTime RequestedAt { get; set; }
        public string Status { get; set; } = ""; // PostponeRequestStatus as a string
        public DateTime? ReviewedAt { get; set; }
        public string? ReviewRemarks { get; set; }
        public DateTime? ApprovedDate { get; set; }
        // Null when the target week's own allocation doesn't exist yet (a fresh Approved one will
        // be auto-provisioned on approval - always actionable) or when the request would stay
        // within the same week (no target allocation to report on). "Pending" here means the
        // reviewer should approve THAT allocation first - Approve blocks outright in that case.
        public string? TargetWeekAllocationStatus { get; set; }
    }

    public class ProductLineDto
    {
        public int? ProductGroupId { get; set; }
        public int? ProductId { get; set; }
        public string ProductGroupName { get; set; } = "";
        public string ProductName { get; set; } = "";
        public string StockText { get; set; } = "";
    }

    // One "Save Record" submission from TaskDetail's close-out form.
    public class JmdoTaskCloseoutDto
    {
        public int Id { get; set; }
        public JmdoCloseoutKind Kind { get; set; }
        public int? SubDealerId { get; set; }
        public int? Csr1Id { get; set; }
        public string Outcome { get; set; } = "";
        public string? Remarks { get; set; }
        public int? AchievedTarget { get; set; }
        // Kind == Spcm only - Book Collection & Payment Details.
        public string? ReceiptNumber { get; set; }
        public decimal? Amount { get; set; }
        public DateTime? PaymentDate { get; set; }
        public string? TransactionNumber { get; set; }
        public string? BankName { get; set; }
        public string? PaymentByName { get; set; }
        public string? BooksAccountedInFavourOf { get; set; }
        public int? Urea { get; set; }
        public int? Nps { get; set; }
        public int? Dap { get; set; }
        public int? Other { get; set; }
        public string? FilePath { get; set; }
        public string? FileName { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<ProductLineDto> Products { get; set; } = new();
    }

    // Reused as the body for both POST closeouts (create) and PUT closeouts/{id}/spcm (update) -
    // see JmdoTaskAllocationController.
    public class CreateJmdoTaskCloseoutDto
    {
        public JmdoCloseoutKind Kind { get; set; }
        public int? SubDealerId { get; set; }
        public int? Csr1Id { get; set; }
        public string Outcome { get; set; } = "";
        public string? Remarks { get; set; }
        public int? AchievedTarget { get; set; }
        // Kind == Spcm only - Book Collection & Payment Details.
        public string? ReceiptNumber { get; set; }
        public decimal? Amount { get; set; }
        public DateTime? PaymentDate { get; set; }
        public string? TransactionNumber { get; set; }
        public string? BankName { get; set; }
        public string? PaymentByName { get; set; }
        public string? BooksAccountedInFavourOf { get; set; }
        public int? Urea { get; set; }
        public int? Nps { get; set; }
        public int? Dap { get; set; }
        public int? Other { get; set; }
        public string? FilePath { get; set; }
        public string? FileName { get; set; }
        public List<ProductLineDto> Products { get; set; } = new();
    }

    public class CloseoutFileUploadResponse
    {
        public string FilePath { get; set; } = "";
    }

    // One flattened row per individual task (one dealer visit, one MD program, or one of the
    // Spcm/SoilSample/PosLiquidation targets) for the Task Monitoring report - GetPending shows
    // one row per ALLOCATION (a JMDO's whole week submission); this shows one row per task inside
    // it, which is what "who has this task, where it stands, since when" actually needs.
    public class TaskMonitoringRowDto
    {
        public int AllocationId { get; set; }
        public string JmdoName { get; set; } = "";
        public string? JmdoCode { get; set; }
        public string TaskType { get; set; } = ""; // Dealer / SPCM / Soil Sample / MD Program / PoS Liquidation
        public string? Location { get; set; } // Headquarter name, same source as PendingAllocationRowDto.Location
        public int? StateId { get; set; }
        public int? RegionId { get; set; }
        public DateTime? Due { get; set; }
        // Requested (allocation still Pending MDO approval) / Yet to Start / In Progress / Completed -
        // Rejected allocations are excluded entirely upstream (their tasks are dead, not "requested").
        public string Status { get; set; } = "";
    }

    // GET api/JmdoTaskAllocation/mine/summary - the signed-in JMDO's own allocation for the current
    // Sunday-Saturday week, counted with the same "what is a task" rules as the Monitoring report.
    // Allocated always equals Completed + InProgress + Pending (Pending = YetToStart only).
    public class JmdoTaskSummaryDto
    {
        public DateTime WeekStart { get; set; } // Sunday
        public DateTime WeekEnd { get; set; }   // Saturday (inclusive)

        public bool HasAllocation { get; set; }
        public JmdoTaskAllocationStatus? AllocationStatus { get; set; }

        public int Allocated { get; set; }
        public int Completed { get; set; }
        public int InProgress { get; set; }
        public int Pending { get; set; }

        // Nearby covers dealer tasks only - no other task type has coordinates.
        public int PendingDealerTasks { get; set; }
        public int PendingDealerTasksWithCoordinates { get; set; }
        /// <summary>Null when no valid device location was supplied (not "zero nearby").</summary>
        public int? NearbyPendingDealerTasks { get; set; }
        public double NearbyRadiusKm { get; set; }

        // The same tasks as Allocated above, split so each is counted exactly once:
        //   Days            - dealer visits, under their planned day (PlannedDate, else PlannedDay), Sunday first, always 7;
        //   WeeklyTasks     - MD Program / SPCM / Soil Sample / PoS: no day exists for these in the data model;
        //   UnscheduledDealerTasks - dealer visits with no day, or a PlannedDate outside this week.
        // Sum of Days + WeeklyTasks + UnscheduledDealerTasks == the totals above.
        public List<JmdoTaskDayCountsDto> Days { get; set; } = new();
        public JmdoTaskCountsDto WeeklyTasks { get; set; } = new();
        public JmdoTaskCountsDto UnscheduledDealerTasks { get; set; } = new();
    }

    // Allocated == Completed + InProgress + Pending (Pending = YetToStart only).
    public class JmdoTaskCountsDto
    {
        public int Allocated { get; set; }
        public int Completed { get; set; }
        public int InProgress { get; set; }
        public int Pending { get; set; }
    }

    public class JmdoTaskDayCountsDto : JmdoTaskCountsDto
    {
        public DateTime Date { get; set; }
    }

    // GET api/JmdoTaskAllocation/mine/reports - the signed-in JMDO's "My Reports" page: task
    // closures this calendar month across every allocation they've ever submitted, plus the two
    // counts (Soil Samples / Farmers Added) that live outside the allocation tables entirely
    // (SampleCollection / SasFarmer).
    public class JmdoFieldReportsDto
    {
        public int CompletedThisMonth { get; set; }
        // Null when nothing completed this month has both a StartedAt and CompletedAt to measure -
        // Soil Sample never has a StartedAt (see JmdoFieldReportRowDto.Type), so a month of only
        // Soil Sample closures correctly shows "no data" rather than a misleading 0.
        public double? AvgCloseTimeHours { get; set; }
        public int SoilSamplesLoggedThisMonth { get; set; }
        public int FarmersAddedThisMonth { get; set; }
        public List<JmdoFieldReportRowDto> Rows { get; set; } = new();
    }

    public class JmdoFieldReportRowDto
    {
        public DateTime Date { get; set; }
        public string Task { get; set; } = "";
        public string Type { get; set; } = ""; // Dealer / SPCM / Soil Sample Collection / MD Programs / PoS Liquidation
        public string Outcome { get; set; } = ""; // Fully Completed / Partially Completed / Not Completed / Completed
    }
}
