namespace SPIC.Core.Entities;

// ------------------------------------------------------------------------------------------------
// JMDO Task Allocation: a field officer's daily "Request" submission from the Tasks Allocation
// wizard (dealer tasks, SPCM/Soil targets, MD programs, PoS liquidation targets), awaiting a
// single MDO/RM approval step. Shape mirrors SampleCollection/SampleItem (SampleCollection.cs) -
// header row + FK'd child tables, never JSON/CSV columns for row-like children.
// ------------------------------------------------------------------------------------------------

/// <summary>Single-step JMDO -> MDO/RM approval, same 3-value shape as WelfareApprovalStatus/SamplePaymentStatus.</summary>
public enum JmdoTaskAllocationStatus { Pending = 0, Approved = 1, Rejected = 2 }

/// <summary>A JMDO's field-work progress on one task (a dealer visit, an MD program, or one of the
/// Spcm/Soil/PosLiquidation targets) - distinct from JmdoTaskAllocationStatus, which is the MDO's
/// approval status of the whole week's submission, not progress on any individual task within it.</summary>
public enum AllocTaskStatus { YetToStart = 0, InProgress = 1, Completed = 2 }

/// <summary>Set by the MDO on a dealer task during review, not by the JMDO at submission - defaults
/// to Normal, only raised to High when the MDO specifically flags that dealer as needing priority.</summary>
public enum DealerTaskPriority { Normal = 0, High = 1 }

public class JmdoTaskAllocation
{
    public int Id { get; set; }

    /// <summary>Calendar date this allocation is for (server "today" at creation) - one submission per day.</summary>
    public DateTime AllocationDate { get; set; } = DateTime.Today;

    public string SubmittedByUserId { get; set; } = string.Empty;
    public string? SubmittedByRole { get; set; }

    // From the submitter's JWT claims at creation time, for location-scoped review queues later.
    public int? HeadquarterId { get; set; }
    public int? RegionId { get; set; }
    public int? StateId { get; set; }

    public int? SpcmTarget { get; set; }
    public int? SoilSampleTarget { get; set; }
    public int? UreaTarget { get; set; }
    public int? DapTarget { get; set; }
    public int? NpsTarget { get; set; }
    public int? OthersTarget { get; set; }

    // Spcm/Soil/PosLiquidation are one-per-week-allocation (unlike dealers/programs, which get
    // their own child rows), so their field-work progress lives directly on the header.
    public AllocTaskStatus SpcmStatus { get; set; } = AllocTaskStatus.YetToStart;
    public AllocTaskStatus SoilSampleStatus { get; set; } = AllocTaskStatus.YetToStart;
    public AllocTaskStatus PosLiquidationStatus { get; set; } = AllocTaskStatus.YetToStart;

    // Stamped when the matching Status above is set to InProgress, so "Time on task" can be
    // computed as DateTime.Now - StartedAt on every page load instead of resetting to 0.
    public DateTime? SpcmStartedAt { get; set; }
    public DateTime? SoilSampleStartedAt { get; set; }
    public DateTime? PosLiquidationStartedAt { get; set; }

    // Reverse-geocoded from the GPS fix taken at the same moment as StartedAt, and cached here
    // (rather than re-resolved from lat/lng on every page load) so it survives navigating away
    // and back without hitting the geocoding service again.
    public string? SpcmStartPlaceName { get; set; }
    public string? SoilSampleStartPlaceName { get; set; }
    public string? PosLiquidationStartPlaceName { get; set; }

    // Stamped when the matching Status above is set to Completed, so the closed task's "Time on
    // task" can be computed once as CompletedAt - StartedAt instead of showing 00:00 forever.
    public DateTime? SpcmCompletedAt { get; set; }
    public DateTime? SoilSampleCompletedAt { get; set; }
    public DateTime? PosLiquidationCompletedAt { get; set; }

    public JmdoTaskAllocationStatus Status { get; set; } = JmdoTaskAllocationStatus.Pending;

    public string? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewRemarks { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime SubmittedAt { get; set; } = DateTime.Now;

    public ICollection<JmdoTaskAllocationDealer> Dealers { get; set; } = new List<JmdoTaskAllocationDealer>();
    public ICollection<JmdoTaskAllocationProgram> Programs { get; set; } = new List<JmdoTaskAllocationProgram>();
    public ICollection<JmdoTaskCloseout> Closeouts { get; set; } = new List<JmdoTaskCloseout>();
    public ICollection<JmdoTaskAllocationUnavailableDay> UnavailableDays { get; set; } = new List<JmdoTaskAllocationUnavailableDay>();
}

/// <summary>One picked dealer task. Name/Code are a snapshot at submission time, independent of the
/// live dealer-master row, so edits to the dealer master don't change what was submitted.</summary>
public class JmdoTaskAllocationDealer
{
    public int Id { get; set; }
    public int AllocationId { get; set; }
    public JmdoTaskAllocation? Allocation { get; set; }

    /// <summary>LEGACY. SubDealerRegistration.Id, for every row created before the dealer source
    /// switched to DealerRegistration - never written for new rows (left 0). Rows from before the
    /// switch keep resolving through SubDealerRegistration exactly as they always did; a plain
    /// rename of this column to "DealerRegistrationId" would have silently reinterpreted these old
    /// values as DealerRegistration ids, which happen to be a completely different id space (same
    /// number can be a real but different dealer in each table) - kept separate on purpose.</summary>
    public int SubDealerId { get; set; }

    /// <summary>DealerRegistration.Id, for every row created after the switch - null on legacy
    /// rows. EffectiveDealerId(d) = DealerRegistrationId ?? -SubDealerId is the one external id
    /// used everywhere else (DTOs, TaskKey, status matching) - negated on the legacy side so a
    /// legacy and a new-style id can never collide even if the same allocation somehow holds both.</summary>
    public int? DealerRegistrationId { get; set; }

    public string DealerName { get; set; } = string.Empty;
    public string DealerCode { get; set; } = string.Empty;

    /// <summary>Weekday this dealer visit is planned for (Sun-Sat tabs in the wizard). Nullable so
    /// rows created before this field existed don't need a backfilled value.</summary>
    public DayOfWeek? PlannedDay { get; set; }

    /// <summary>Exact calendar date the MDO pins this task to during review/approval - the JMDO only
    /// picks a weekday (PlannedDay) at submission time; this is set later and separately.</summary>
    public DateTime? PlannedDate { get; set; }

    /// <summary>Set by the MDO during review when this specific dealer needs priority - optional,
    /// defaults to Normal.</summary>
    public DealerTaskPriority Priority { get; set; } = DealerTaskPriority.Normal;

    /// <summary>The JMDO's field-work progress on this specific dealer visit (Start/Stop on TaskDetail).</summary>
    public AllocTaskStatus Status { get; set; } = AllocTaskStatus.YetToStart;

    /// <summary>Stamped when Status is set to InProgress - lets "Time on task" resume from the
    /// real elapsed time instead of 0 on every page load.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Stamped when Status is set to Completed - lets "Time on task" be computed once as
    /// CompletedAt - StartedAt instead of showing 00:00 after the task is closed.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Reverse-geocoded from the GPS fix taken at StartedAt - cached here so it survives
    /// navigating away and back without a repeat geocoding call.</summary>
    public string? StartPlaceName { get; set; }
}

/// <summary>One picked MD/training program. Name/Budget are a snapshot at submission time, same
/// reasoning as JmdoTaskAllocationDealer.</summary>
public class JmdoTaskAllocationProgram
{
    public int Id { get; set; }
    public int AllocationId { get; set; }
    public JmdoTaskAllocation? Allocation { get; set; }

    public int Csr1Id { get; set; }

    /// <summary>ProgramMaster.Id - the real FK behind ProgramName, same value as the CSR1 row's own
    /// ProgramId at submission time. ProgramName stays as a display snapshot; this is what queries
    /// and joins back to ProgramMasters should use instead of matching on the string.</summary>
    public int ProgramMasterId { get; set; }
    public string ProgramName { get; set; } = string.Empty;
    public decimal Budget { get; set; }

    /// <summary>The JMDO's field-work progress on this specific MD program (Start/Stop on TaskDetail).</summary>
    public AllocTaskStatus Status { get; set; } = AllocTaskStatus.YetToStart;

    /// <summary>Stamped when Status is set to InProgress - lets "Time on task" resume from the
    /// real elapsed time instead of 0 on every page load.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Stamped when Status is set to Completed - lets "Time on task" be computed once as
    /// CompletedAt - StartedAt instead of showing 00:00 after the task is closed.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Reverse-geocoded from the GPS fix taken at StartedAt - cached here so it survives
    /// navigating away and back without a repeat geocoding call.</summary>
    public string? StartPlaceName { get; set; }
}

/// <summary>Which kind of task a JmdoTaskCloseout record closes out - mirrors TaskDetail.razor's
/// own TaskKind, since each kind's close-out form captures different extra fields.</summary>
public enum JmdoCloseoutKind { Dealer = 0, Spcm = 1, MdProgram = 2, PosLiquidation = 3 }

/// <summary>One "Save Record" submission from TaskDetail's close-out form. A task can accumulate
/// several of these over time (the UI supports adding more than one visit record per task), so this
/// is its own child table under JmdoTaskAllocation rather than a single set of columns.</summary>
public class JmdoTaskCloseout
{
    public int Id { get; set; }
    public int AllocationId { get; set; }
    public JmdoTaskAllocation? Allocation { get; set; }

    public JmdoCloseoutKind Kind { get; set; }

    /// <summary>Which JmdoTaskAllocationDealer this closes out, for Kind == Dealer - matches
    /// JmdoTaskAllocationDealer's EffectiveDealerId (DealerRegistrationId for new rows, negated
    /// SubDealerId for legacy rows), not a live dealer-master id of its own.</summary>
    public int? SubDealerId { get; set; }

    /// <summary>Which JmdoTaskAllocationProgram this closes out, for Kind == MdProgram.</summary>
    public int? Csr1Id { get; set; }

    public string Outcome { get; set; } = string.Empty;
    public string? Remarks { get; set; }

    /// <summary>Kind == Spcm only - also doubles as "No. of Books Collected" on the Book
    /// Collection & Payment Details form.</summary>
    public int? AchievedTarget { get; set; }

    /// <summary>Kind == Spcm only - Book Collection & Payment Details.</summary>
    public string? ReceiptNumber { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "numeric(18,2)")]
    public decimal? Amount { get; set; }
    public DateTime? PaymentDate { get; set; }
    public string? TransactionNumber { get; set; }
    public string? BankName { get; set; }
    public string? PaymentByName { get; set; }
    public string? BooksAccountedInFavourOf { get; set; }

    /// <summary>Kind == PosLiquidation only.</summary>
    public int? Urea { get; set; }
    public int? Nps { get; set; }
    public int? Dap { get; set; }
    public int? Other { get; set; }

    /// <summary>Web-relative path under wwwroot (e.g. "/uploads/jmdo-closeouts/{userId}/{guid}.pdf"),
    /// same convention as SubDealerFileController - null when no file was attached.</summary>
    public string? FilePath { get; set; }
    public string? FileName { get; set; }

    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public ICollection<JmdoTaskCloseoutProduct> Products { get; set; } = new List<JmdoTaskCloseoutProduct>();
}

/// <summary>JMDO -> MDO approval for moving ONE dealer visit to a different date (possibly a
/// different week) - orthogonal to AllocTaskStatus (execution progress on the visit) and to
/// JmdoTaskAllocationStatus (the MDO's approval of the whole week's submission). A request row is
/// created once and only ever transitions Pending -> Approved or Pending -> Rejected; it is never
/// deleted or reused, so postponing the same visit more than once builds up a full audit trail
/// instead of overwriting the previous attempt.</summary>
public enum PostponeRequestStatus { Pending = 0, Approved = 1, Rejected = 2 }

public class JmdoDealerVisitPostponeRequest
{
    public int Id { get; set; }

    /// <summary>JmdoTaskAllocationDealer.Id - the specific row this request is about. Deliberately
    /// NOT EffectiveDealerId, which is ambiguous if the same dealer is scheduled more than once in
    /// a week on different days.</summary>
    public int DealerRowId { get; set; }
    public JmdoTaskAllocationDealer? DealerRow { get; set; }

    /// <summary>Snapshot taken at request time - the row's own AllocationId/PlannedDate/PlannedDay
    /// change on approval, so this is the only surviving record of "what this was before". Never
    /// updated after creation.</summary>
    public int OriginalAllocationId { get; set; }
    public DateTime? OriginalPlannedDate { get; set; }
    public DayOfWeek? OriginalPlannedDay { get; set; }

    public string RequestedByUserId { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; } = DateTime.Now;
    public DateTime RequestedDate { get; set; }
    public string Reason { get; set; } = string.Empty;

    public PostponeRequestStatus Status { get; set; } = PostponeRequestStatus.Pending;

    public string? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewRemarks { get; set; }

    /// <summary>Stamped only on Approve - the MDO may pin a different date than RequestedDate,
    /// same "reviewer can adjust before confirming" precedent as UpdateDealerPlannedDate.</summary>
    public DateTime? ApprovedDate { get; set; }

    /// <summary>The allocation the dealer row actually ended up under after approval - same as
    /// OriginalAllocationId when the move stayed within the same week, different when it crossed
    /// into another week's allocation.</summary>
    public int? ResultingAllocationId { get; set; }
}

/// <summary>One product line added via TaskDetail's "Add another Product" popup - only populated
/// when the parent JmdoTaskCloseout.Kind == Dealer. Name/Group/Stock are a free-text snapshot at
/// save time, same reasoning as JmdoTaskAllocationDealer's DealerName/DealerCode.</summary>
public class JmdoTaskCloseoutProduct
{
    public int Id { get; set; }
    public int CloseoutId { get; set; }
    public JmdoTaskCloseout? Closeout { get; set; }

    /// <summary>ProductGroup.Id / Product.Id - the real FKs behind the names below, taken from the
    /// dropdown selection in TaskDetail's "Add another Product" popup. Null only for rows saved
    /// before this field existed; ProductGroupName/ProductName stay as the display snapshot.</summary>
    public int? ProductGroupId { get; set; }
    public int? ProductId { get; set; }

    public string ProductGroupName { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string StockText { get; set; } = string.Empty;
}

/// <summary>Admin-managed master of unavailability reasons for weekly task allocation.</summary>
public class UnavailabilityReason
{
    public int Id { get; set; }
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(150)]
    public string ReasonName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>Date-level unavailability record on a weekly JMDO task allocation (no fake dealer rows).</summary>
public class JmdoTaskAllocationUnavailableDay
{
    public int Id { get; set; }
    public int AllocationId { get; set; }
    public JmdoTaskAllocation? Allocation { get; set; }
    public DayOfWeek Day { get; set; }
    public DateTime UnavailableDate { get; set; }
    public int UnavailabilityReasonId { get; set; }
    public UnavailabilityReason? UnavailabilityReason { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(150)]
    public string ReasonName { get; set; } = string.Empty;
}
