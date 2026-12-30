namespace SPIC.Core.Entities;

// Pannai Seithi magazine subscription - receipt allocation, collection, subscriber registration and
// dispatch (2026-12-19, docs/pannai-seithi-audit.md). New tables only; nothing here references or
// alters an existing table except by plain foreign-key-free ids (UserId strings, State/Region ids),
// the same loose coupling the Publicity module uses.
//
// Hierarchy (one PannaiAllocation row per hand-off, ParentId links the chain):
//   ADMIN SAS stock -> HOD MD&CS (Level Hod) -> State MDO (Level State) -> [State MDO region proposal,
//   SMM review + finalise] -> RM (Level Rm, allocated by SMM) -> MO / RMDO / JMDO (Level Field, by RM).
// Every child range must lie inside its parent and never overlap a sibling - enforced server-side
// inside a serializable transaction (PannaiSeithiController.Allocations).

public enum PannaiLevel { Hod = 1, State = 2, Rm = 3, Field = 4 }

public enum PannaiProposalStatus { Draft = 0, Submitted = 1, Finalized = 2 }

public enum PannaiPaymentMethod { OnlineTransfer = 0, Cheque = 1, DemandDraft = 2 }

/// <summary>Office ID review state of a field collection submission (designs: Pending / Verified /
/// Clarification badges). PartiallyVerified: some individual receipts are registered
/// (PannaiSubscription rows exist) but at least one PannaiReceiptException is still open - the
/// submission only reaches Verified once every submitted receipt has a registration record (no other
/// terminal outcome exists).</summary>
public enum PannaiSubmissionStatus { Pending = 0, Clarification = 1, Verified = 2, PartiallyVerified = 3 }

public enum PannaiFileKind { PaymentProof = 0, CourierProof = 1, ResendProof = 2, ReceiptCopy = 3 }

/// <summary>Only the receipt-level reasons raise a PannaiReceiptException; Quantity Mismatch, Courier
/// Issue and Payment Issue reuse the existing whole-submission Request Clarification workflow instead
/// (PannaiSeithiController.Submissions.Review, PsReviewAction.Clarification) and never appear here.</summary>
public enum PannaiExceptionReason { Missing = 0, Damaged = 1, Wrong = 2, Extra = 3, Other = 4 }

public enum PannaiExceptionStatus { Raised = 0, AwaitingEmployee = 1, Resent = 2, ReceivedByOffice = 3, Resolved = 4, Cancelled = 5 }

public enum PannaiResendResponseType { Resend = 0, Dispute = 1 }

public enum PannaiResendReviewOutcome { Accepted = 0, StillMissing = 1, Rejected = 2 }

public enum PannaiSubscriptionType { New = 0, Additional = 1, Renewal = 2 }

public enum PannaiEntryStatus { NotStarted = 0, InProgress = 1, Complete = 2 }

public enum PannaiLabelStatus { LabelsGenerated = 0, Dispatched = 1 }

/// <summary>Year-wise subscription plan configured by ADMIN SAS. Issues is always Years x 6 (one issue
/// every two months) - validated on save. Price is entered by ADMIN SAS, never assumed in code.</summary>
public class PannaiPlan
{
    public int Id { get; set; }
    public int FyStartYear { get; set; }
    public int Years { get; set; }
    public int Issues { get; set; }
    public decimal Price { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedByName { get; set; } = "";
}

/// <summary>Receipt books created by ADMIN SAS: one continuous receipt-number range under a receipt
/// code (e.g. SPC26) for one FY and plan.</summary>
public class PannaiReceiptStock
{
    public int Id { get; set; }
    public string StockNo { get; set; } = "";
    public int FyStartYear { get; set; }
    public string ReceiptCode { get; set; } = "";
    public int PlanId { get; set; }
    public PannaiPlan? Plan { get; set; }
    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public int ReceiptsPerBook { get; set; } = 50;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedByUserId { get; set; } = "";
    public string CreatedByName { get; set; } = "";
    public string? Remarks { get; set; }
}

public class PannaiAllocation
{
    public int Id { get; set; }
    public string AllocationNo { get; set; } = "";
    public int StockId { get; set; }
    public PannaiReceiptStock? Stock { get; set; }
    public int? ParentId { get; set; }
    public PannaiAllocation? Parent { get; set; }
    public PannaiLevel Level { get; set; }

    public string ToUserId { get; set; } = "";
    public string ToName { get; set; } = "";
    public AppRole? ToRole { get; set; }
    public int? StateId { get; set; }
    public int? RegionId { get; set; }
    public int? HqId { get; set; }

    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public DateOnly? TargetDate { get; set; }

    public DateTime AllocatedAt { get; set; } = DateTime.UtcNow;
    public string AllocatedByUserId { get; set; } = "";
    public string AllocatedByName { get; set; } = "";
    public string? Remarks { get; set; }
}

/// <summary>State MDO's region-wise distribution proposal for one state-level allocation. SMM reviews,
/// may change quantities (FinalQty) and finalises; only then can SMM allocate ranges to RMs, and never
/// more than a region's FinalQty.</summary>
public class PannaiRegionProposal
{
    public int Id { get; set; }
    public int StateAllocationId { get; set; }
    public PannaiAllocation? StateAllocation { get; set; }
    public PannaiProposalStatus Status { get; set; }
    public string CreatedByUserId { get; set; } = "";
    public string CreatedByName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAt { get; set; }
    public string? FinalizedByUserId { get; set; }
    public string? FinalizedByName { get; set; }
    public DateTime? FinalizedAt { get; set; }
    public string? Remarks { get; set; }
    public List<PannaiRegionProposalLine> Lines { get; set; } = new();
}

public class PannaiRegionProposalLine
{
    public int Id { get; set; }
    public int ProposalId { get; set; }
    public int RegionId { get; set; }
    public int ProposedQty { get; set; }
    public int? FinalQty { get; set; }
}

/// <summary>One "collected receipts + payment + courier" submission by field staff against one field
/// allocation, verified by Office ID.</summary>
public class PannaiSubmission
{
    public int Id { get; set; }
    public string SubmissionNo { get; set; } = "";
    public int AllocationId { get; set; }
    public PannaiAllocation? Allocation { get; set; }
    public int? RegionId { get; set; }

    public string SubmittedByUserId { get; set; } = "";
    public string SubmittedByName { get; set; } = "";
    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;

    public int CollectedFrom { get; set; }
    public int CollectedTo { get; set; }
    public int BooksCollected { get; set; }
    public decimal CollectionAmount { get; set; }

    public PannaiPaymentMethod PaymentMethod { get; set; }
    public DateOnly PaymentDate { get; set; }
    public string? PaymentReference { get; set; }
    public string? BankName { get; set; }
    public string? PaymentBy { get; set; }
    public string? AccountedInFavourOf { get; set; }

    public string CourierService { get; set; } = "";
    public string CourierNumber { get; set; } = "";
    public DateOnly? CourierDate { get; set; }

    public PannaiSubmissionStatus Status { get; set; }
    public string? ReceivedCourierNo { get; set; }
    public DateOnly? ReceivedDate { get; set; }
    public int? ReceivedFrom { get; set; }
    public int? ReceivedTo { get; set; }
    public string? OfficeRemarks { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ReviewedByUserId { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? RegistrationFrom { get; set; }
    public string? RegistrationTo { get; set; }

    public List<PannaiFile> Files { get; set; } = new();
}

/// <summary>A proof/evidence file. SubmissionId is set for every Payment/Courier/Resend proof (the
/// original usage); AllocationId + ReceiptNo are set instead for a Kind.ReceiptCopy row, one per
/// receipt number of an allocation - the two usages are mutually exclusive, never both set.</summary>
public class PannaiFile
{
    public int Id { get; set; }
    public int? SubmissionId { get; set; }
    public PannaiFileKind Kind { get; set; }
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public string UploadedByName { get; set; } = "";

    public int? AllocationId { get; set; }
    public PannaiAllocation? Allocation { get; set; }
    public int? ReceiptNo { get; set; }
}

/// <summary>Region-wise registration-number counter, one row per (FY, region); incremented under a row
/// lock so concurrent verifications can never issue the same number (RegistrationNo is also unique).</summary>
public class PannaiRegistrationCounter
{
    public int FyStartYear { get; set; }
    public int RegionId { get; set; }
    public int LastSeq { get; set; }
}

public class PannaiSubscriber
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? FatherName { get; set; }
    public string? DoorStreet { get; set; }
    public string? VillagePost { get; set; }
    public string? District { get; set; }
    public string? Pincode { get; set; }
    public string Mobile { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedByName { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>One verified receipt = one registration number = one subscription. Created when Office ID
/// verifies a submission (EntryStatus NotStarted), completed by subscriber data entry. Never deleted:
/// expiry, renewal and dispatch exclusion all leave this row and its history intact.</summary>
public class PannaiSubscription
{
    public int Id { get; set; }
    public int SubmissionId { get; set; }
    public PannaiSubmission? Submission { get; set; }
    public int ReceiptNo { get; set; }
    public string RegistrationNo { get; set; } = "";
    /// <summary>Raw numeric sequence the registration counter returned when this row's RegistrationNo
    /// was formatted (null only for rows created before this column existed - those are always from a
    /// single contiguous registration call, so they never need grouping by sequence). Lets a
    /// submission's registration numbers be grouped into their real contiguous runs even when later
    /// resolved across more than one counter draw (see RegistrationRangesLabel).</summary>
    public int? RegistrationSeq { get; set; }
    public int RegionId { get; set; }
    public int FyStartYear { get; set; }
    public int PlanId { get; set; }
    public PannaiPlan? Plan { get; set; }

    public int? SubscriberId { get; set; }
    public PannaiSubscriber? Subscriber { get; set; }
    public DateOnly? StartMonth { get; set; }
    public DateOnly? ValidTill { get; set; }
    public PannaiSubscriptionType? Type { get; set; }
    public int? PreviousSubscriptionId { get; set; }

    public PannaiEntryStatus EntryStatus { get; set; }
    public string? EnteredByName { get; set; }
    public DateTime? EnteredAt { get; set; }
}

/// <summary>One receipt number Office ID has flagged as missing/damaged/wrong/extra on one submission.
/// Current-state row only - the attempt/history trail lives in PannaiReceiptResendAttempt. At most one
/// row may be open (Status not Cancelled) per (SubmissionId, ReceiptNo) at a time - enforced by a
/// filtered unique index, see AppDbContext.</summary>
public class PannaiReceiptException
{
    public int Id { get; set; }
    public int SubmissionId { get; set; }
    public PannaiSubmission? Submission { get; set; }
    public int ReceiptNo { get; set; }
    public PannaiExceptionReason Reason { get; set; }
    public PannaiExceptionStatus Status { get; set; }
    public string RaisedByUserId { get; set; } = "";
    public string RaisedByName { get; set; } = "";
    public DateTime RaisedAt { get; set; } = DateTime.UtcNow;
    public string? Remarks { get; set; }
    public string? ResolvedByUserId { get; set; }
    public string? ResolvedByName { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? CancelledByUserId { get; set; }
    public string? CancelledByName { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancellationReason { get; set; }
    public int CurrentAttemptCount { get; set; }
    public List<PannaiReceiptResendAttempt> Attempts { get; set; } = new();
}

/// <summary>One employee response to an open exception - a physical resend (ResponseType.Resend) or a
/// dispute with no new courier (ResponseType.Dispute). Append-only: a new attempt is always a new row,
/// never an edit to a previous one; the only field ever written after insert is this SAME row's own
/// ReviewOutcome/ReviewedBy/ReviewedAt/ReviewRemarks, written at most once.</summary>
public class PannaiReceiptResendAttempt
{
    public int Id { get; set; }
    public int ExceptionId { get; set; }
    public PannaiReceiptException? Exception { get; set; }
    public int AttemptNo { get; set; }
    public PannaiResendResponseType ResponseType { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ResendCourierNo { get; set; }
    public DateOnly? ResendCourierDate { get; set; }
    public int? ProofFileId { get; set; }
    public PannaiFile? ProofFile { get; set; }
    /// <summary>Set only by the grouped-resend endpoint, shared by every attempt it creates in one call -
    /// the only reliable key for "these attempts are one physical courier shipment". Null for every
    /// attempt from the single-exception respond endpoint (never grouped) and for all pre-existing data.
    /// Never group attempts by matching courier number alone: two unrelated shipments can coincidentally
    /// share one.</summary>
    public Guid? ResendGroupId { get; set; }
    public string SentByUserId { get; set; } = "";
    public string SentByName { get; set; } = "";
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public PannaiResendReviewOutcome? ReviewOutcome { get; set; }
    public string? ReviewedByUserId { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewRemarks { get; set; }
}

/// <summary>Magazine issue calendar, entered by ADMIN SAS (one issue every two months). Issue months are
/// data, not code, so the calendar is never guessed.</summary>
public class PannaiIssue
{
    public int Id { get; set; }
    public DateOnly IssueMonth { get; set; }
    public string Title { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedByName { get; set; } = "";
}

/// <summary>Process for Dispatch run for one issue in one region.</summary>
public class PannaiDispatchBatch
{
    public int Id { get; set; }
    public int IssueId { get; set; }
    public PannaiIssue? Issue { get; set; }
    public int RegionId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedByName { get; set; } = "";
    public DateTime? DispatchedAt { get; set; }
    public string? DispatchedByName { get; set; }
}

/// <summary>"Select to Exclude": a subscription left out of ONE dispatch batch only. The subscription
/// itself is untouched.</summary>
public class PannaiDispatchExclusion
{
    public int Id { get; set; }
    public int BatchId { get; set; }
    public int SubscriptionId { get; set; }
    public DateTime ExcludedAt { get; set; } = DateTime.UtcNow;
    public string ExcludedByName { get; set; } = "";
}

/// <summary>One subscriber + one issue = one address label (unique index). Reprints only bump
/// PrintCount, so they never change unique label, subscriber or dispatch counts.</summary>
public class PannaiDispatchLabel
{
    public int Id { get; set; }
    public int IssueId { get; set; }
    public int SubscriptionId { get; set; }
    public PannaiSubscription? Subscription { get; set; }
    public int BatchId { get; set; }
    public PannaiLabelStatus Status { get; set; }
    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;
    public string GeneratedByName { get; set; } = "";
    public int PrintCount { get; set; }
    public DateTime? LastPrintedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
}
