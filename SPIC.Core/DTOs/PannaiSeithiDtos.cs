using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

// Pannai Seithi API contract (api/PannaiSeithi), shared by SpicAPI and the Blazor client.
// Receipt FORMS / receipt BOOKS (stock) are never mixed with magazine ISSUES: quantities named
// *Qty / Receipts are receipt forms, Books = receipt books (ReceiptsPerBook forms each), Issues =
// magazine issues of a plan (Years x 6).

public sealed class PsMeDto
{
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? RoleLabel { get; set; }
    public bool IsSuper { get; set; }
    public bool IsAdminSas { get; set; }
    public bool IsHod { get; set; }
    public bool IsStateMdo { get; set; }
    public bool IsSmm { get; set; }
    public bool IsRm { get; set; }
    public bool IsField { get; set; }
    public bool IsOffice { get; set; }
    public int? StateId { get; set; }
    public List<int> RegionIds { get; set; } = new();
    /// <summary>Unresolved business rules reported to the UI so dependent screens can say so instead
    /// of inventing behaviour (see docs/pannai-seithi-audit.md section 7).</summary>
    public string? ReviewWindowBasis { get; set; }
    public int? ExpiringSoonDays { get; set; }
}

public sealed class PsOption
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Code { get; set; }
}

public sealed class PsPerson
{
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Role { get; set; }
    public int? StateId { get; set; }
    public int? RegionId { get; set; }
    public string? RegionName { get; set; }
    public int? HqId { get; set; }
    public string? HqName { get; set; }
}

// ---------------------------------------------------------------- setup (ADMIN SAS)

public sealed class PsPlanDto
{
    public int Id { get; set; }
    public int FyStartYear { get; set; }
    public string FyLabel => $"{FyStartYear} - {(FyStartYear + 1) % 100:00}";
    public int Years { get; set; }
    public int Issues { get; set; }
    public decimal Price { get; set; }
    public bool IsActive { get; set; }
    public string Label => $"{Years} Year{(Years > 1 ? "s" : "")} ({Issues} Issues)";
}

public sealed class PsPlanUpsertDto
{
    public int FyStartYear { get; set; }
    public int Years { get; set; }
    public decimal Price { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class PsStockDto
{
    public int Id { get; set; }
    public string StockNo { get; set; } = "";
    public int FyStartYear { get; set; }
    public string ReceiptCode { get; set; } = "";
    public int PlanId { get; set; }
    public string PlanLabel { get; set; } = "";
    public decimal PlanPrice { get; set; }
    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public int ReceiptsPerBook { get; set; }
    public int TotalReceipts { get; set; }
    public int AllocatedReceipts { get; set; }
    public int AvailableReceipts { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedByName { get; set; } = "";
    public string? Remarks { get; set; }
}

public sealed class PsNextSerialDto
{
    public string ReceiptCode { get; set; } = "";
    public int NextFrom { get; set; }
}

public sealed class PsStockCreateDto
{
    public int FyStartYear { get; set; }
    public int PlanId { get; set; }
    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public int ReceiptsPerBook { get; set; } = 50;
    public string? Remarks { get; set; }
}

public sealed class PsIssueDto
{
    public int Id { get; set; }
    public DateOnly IssueMonth { get; set; }
    public string Title { get; set; } = "";
    public string Label => string.IsNullOrWhiteSpace(Title) ? IssueMonth.ToString("MMM yyyy") : $"{Title} ({IssueMonth:MMM yyyy})";
}


// ---------------------------------------------------------------- allocations

public sealed class PsAllocationDto
{
    public int Id { get; set; }
    public string AllocationNo { get; set; } = "";
    public int? ParentId { get; set; }
    public string? ParentNo { get; set; }
    public PannaiLevel Level { get; set; }
    public string LevelLabel { get; set; } = "";
    public int StockId { get; set; }
    public string ReceiptCode { get; set; } = "";
    public int FyStartYear { get; set; }
    public string FyLabel => $"FY {FyStartYear} - {(FyStartYear + 1) % 100:00}";
    public int PlanId { get; set; }
    public string PlanLabel { get; set; } = "";
    public decimal PlanPrice { get; set; }
    public int ReceiptsPerBook { get; set; }

    public string ToUserId { get; set; } = "";
    public string ToName { get; set; } = "";
    public string? ToRole { get; set; }
    public int? StateId { get; set; }
    public string? StateName { get; set; }
    public int? RegionId { get; set; }
    public string? RegionName { get; set; }
    public int? HqId { get; set; }
    public string? HqName { get; set; }

    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public int TotalReceipts { get; set; }
    public int Books { get; set; }
    public DateOnly? TargetDate { get; set; }
    public int? DaysLeft { get; set; }
    public DateTime AllocatedAt { get; set; }
    public string AllocatedByName { get; set; } = "";
    public string? Remarks { get; set; }

    /// <summary>Receipt forms handed further down (sum of child allocations).</summary>
    public int AllocatedOnward { get; set; }
    /// <summary>TotalReceipts - AllocatedOnward.</summary>
    public int Available { get; set; }
    /// <summary>Receipt forms collected and submitted by field staff under this allocation.</summary>
    public int Collected { get; set; }
    public int Verified { get; set; }
    public int PendingVerification { get; set; }
    /// <summary>TotalReceipts - Collected (forms not yet collected anywhere below).</summary>
    public int Pending { get; set; }
    public int SubmissionCount { get; set; }
    public int ChildCount { get; set; }
    /// <summary>Not Started / In Progress / Complete, derived from Collected vs TotalReceipts.</summary>
    public string ProgressStatus { get; set; } = "";
    /// <summary>Free sub-ranges still available for onward allocation (non-contiguous ranges are
    /// listed separately, never shown as one misleading continuous range).</summary>
    public List<PsRange> FreeRanges { get; set; } = new();
}

public sealed class PsRange
{
    public int From { get; set; }
    public int To { get; set; }
    public int Count => To - From + 1;
    public string Label => $"{From} - {To}";
}

public sealed class PsAllocationLineDto
{
    public int? ParentId { get; set; }
    public int? StockId { get; set; }
    public string ToUserId { get; set; } = "";
    public int? RegionId { get; set; }
    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public DateOnly? TargetDate { get; set; }
    public string? Remarks { get; set; }
}

public sealed class PsAllocationBatchDto
{
    public PannaiLevel Level { get; set; }
    public List<PsAllocationLineDto> Lines { get; set; } = new();
}

public sealed class PsAllocationDetailDto
{
    public PsAllocationDto Allocation { get; set; } = new();
    public List<PsAllocationDto> Children { get; set; } = new();
    public List<PsSubmissionDto> Submissions { get; set; } = new();
    public PsProposalDto? Proposal { get; set; }
    /// <summary>Parent chain from the top (ADMIN SAS stock -> HOD -> State -> RM), for the Allocation Flow drawer.</summary>
    public List<PsAllocationDto> Ancestors { get; set; } = new();
}

// ---------------------------------------------------------------- State MDO proposal / SMM review

public sealed class PsProposalDto
{
    public int Id { get; set; }
    public int StateAllocationId { get; set; }
    public string StateAllocationNo { get; set; } = "";
    public int StateTotal { get; set; }
    public PannaiProposalStatus Status { get; set; }
    public string CreatedByName { get; set; } = "";
    public DateTime? SubmittedAt { get; set; }
    public string? FinalizedByName { get; set; }
    public DateTime? FinalizedAt { get; set; }
    public string? Remarks { get; set; }
    public List<PsProposalLineDto> Lines { get; set; } = new();
}

public sealed class PsProposalLineDto
{
    public int RegionId { get; set; }
    public string RegionName { get; set; } = "";
    public int ProposedQty { get; set; }
    public int? FinalQty { get; set; }
    /// <summary>Already allocated to RMs in this region from this state allocation.</summary>
    public int AllocatedToRm { get; set; }
}

public sealed class PsProposalSaveDto
{
    public string? Remarks { get; set; }
    public List<PsProposalLineInput> Lines { get; set; } = new();
}

public sealed class PsProposalLineInput
{
    public int RegionId { get; set; }
    public int Qty { get; set; }
}

// ---------------------------------------------------------------- submissions

public sealed class PsSubmissionDto
{
    public int Id { get; set; }
    public string SubmissionNo { get; set; } = "";
    public int AllocationId { get; set; }
    public string AllocationNo { get; set; } = "";
    public int AllocationFrom { get; set; }
    public int AllocationTo { get; set; }
    public string ReceiptCode { get; set; } = "";
    public int FyStartYear { get; set; }
    public string PlanLabel { get; set; } = "";
    public decimal PlanPrice { get; set; }
    public DateOnly? TargetDate { get; set; }
    public int? RegionId { get; set; }
    public string? RegionName { get; set; }
    public string? HqName { get; set; }

    public string SubmittedByUserId { get; set; } = "";
    public string SubmittedByName { get; set; } = "";
    public string? SubmittedByRole { get; set; }
    public DateTime SubmittedAt { get; set; }
    /// <summary>RM whose Rm-level allocation this submission's receipts came from (derived, not stored).
    /// Filled only where a screen shows it (SMM dashboard Recent Submissions).</summary>
    public string? RmName { get; set; }

    public int CollectedFrom { get; set; }
    public int CollectedTo { get; set; }
    public int CollectedQty => CollectedTo - CollectedFrom + 1;
    public string CollectedRange => $"{CollectedFrom} - {CollectedTo}";
    public int BooksCollected { get; set; }
    public decimal CollectionAmount { get; set; }
    /// <summary>Forms collected x plan price - shown for comparison, never silently replacing the
    /// amount actually entered.</summary>
    public decimal ExpectedAmount { get; set; }
    public int AllocationCollectedTillDate { get; set; }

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
    public int? ReceivedQty => ReceivedFrom is int f && ReceivedTo is int t ? t - f + 1 : null;
    public string? OfficeRemarks { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    /// <summary>Lowest / highest registration number ever issued for this submission - bounding
    /// endpoints only, NOT a claim that every number in between belongs to it (see
    /// RegistrationIsContiguous / RegistrationRangesLabel). Kept for API backward compatibility.</summary>
    public string? RegistrationFrom { get; set; }
    public string? RegistrationTo { get; set; }
    /// <summary>True when this submission's registration numbers were all issued in one block (every
    /// submission verified before partial verification existed, and most after it too). False means
    /// another submission drew numbers from the shared (FY, region) counter in between this
    /// submission's own registration batches - use RegistrationRangesLabel to display it correctly.</summary>
    public bool RegistrationIsContiguous { get; set; } = true;
    /// <summary>Correct display value for this submission's registration numbers, e.g. a single
    /// "26SLM01 - 26SLM48" when contiguous, or "26SLM01 - 26SLM48, 26SLM59 - 26SLM60" when not.
    /// Every UI/export should use this instead of hand-formatting RegistrationFrom/RegistrationTo.</summary>
    public string? RegistrationRangesLabel { get; set; }

    /// <summary>Individually registered receipts (COUNT of PannaiSubscription rows) - the correct
    /// "verified quantity" whether or not any exception exists; never derived from
    /// ReceivedTo-ReceivedFrom+1, which cannot represent a range with holes.</summary>
    public int VerifiedQty { get; set; }
    /// <summary>Open (not Resolved/Cancelled) PannaiReceiptException rows for this submission.</summary>
    public int OpenExceptionCount { get; set; }
    public List<PsReceiptExceptionDto> Exceptions { get; set; } = new();

    public int EntriesCompleted { get; set; }
    public int EntriesInProgress { get; set; }
    public int EntriesTotal { get; set; }

    public bool CanEdit { get; set; }
    public bool CanReview { get; set; }
    public List<PsFileDto> Files { get; set; } = new();
}

public sealed class PsResendAttemptDto
{
    public int Id { get; set; }
    public int AttemptNo { get; set; }
    public PannaiResendResponseType ResponseType { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ResendCourierNo { get; set; }
    public DateOnly? ResendCourierDate { get; set; }
    public PsFileDto? ProofFile { get; set; }
    /// <summary>Shared by every attempt created in the same grouped-resend call - the UI's only safe
    /// shipment-grouping key. Null for single-exception resends (never grouped).</summary>
    public Guid? ResendGroupId { get; set; }
    public string SentByName { get; set; } = "";
    public DateTime SentAt { get; set; }
    public PannaiResendReviewOutcome? ReviewOutcome { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewRemarks { get; set; }
}

public sealed class PsReceiptExceptionDto
{
    public int Id { get; set; }
    public int SubmissionId { get; set; }
    public int ReceiptNo { get; set; }
    public PannaiExceptionReason Reason { get; set; }
    public PannaiExceptionStatus Status { get; set; }
    public string RaisedByName { get; set; } = "";
    public DateTime RaisedAt { get; set; }
    public string? Remarks { get; set; }
    public string? ResolvedByName { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? CancelledByName { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancellationReason { get; set; }
    public int CurrentAttemptCount { get; set; }
    public List<PsResendAttemptDto> Attempts { get; set; } = new();
}

/// <summary>Office ID: raise one exception per listed receipt number (one missing serial, several, or
/// a contiguous range - the client expands a range into individual numbers before sending).</summary>
public sealed class PsRaiseExceptionDto
{
    public List<int> ReceiptNumbers { get; set; } = new();
    public PannaiExceptionReason Reason { get; set; }
    public string? Remarks { get; set; }
}

public sealed class PsCancelExceptionDto
{
    public string CancellationReason { get; set; } = "";
}

/// <summary>Employee: respond to one open exception, either with a resend (courier fields + a
/// previously-uploaded ResendProof file id) or a dispute (no courier fields).</summary>
public sealed class PsResendRequestDto
{
    public PannaiResendResponseType ResponseType { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ResendCourierNo { get; set; }
    public DateOnly? ResendCourierDate { get; set; }
    public int? ProofFileId { get; set; }
}

/// <summary>Office ID: review one resend attempt. Accepted registers that one receipt number (exactly
/// once) and resolves the exception; StillMissing/Rejected leave it open for another attempt.</summary>
public sealed class PsReviewAttemptDto
{
    public PannaiResendReviewOutcome Outcome { get; set; }
    public string? ReviewRemarks { get; set; }
}

/// <summary>Employee: respond to several open exceptions of the same submission in one physical
/// courier parcel - one shared courier number/date/proof file, but still one PannaiReceiptResendAttempt
/// row per exception (the one-exception-per-receipt design is preserved; this only shares the courier
/// evidence across the attempts it creates in this single call).</summary>
public sealed class PsGroupedResendRequestDto
{
    public List<int> ExceptionIds { get; set; } = new();
    public PannaiResendResponseType ResponseType { get; set; }
    public string? EmployeeRemarks { get; set; }
    public string? ResendCourierNo { get; set; }
    public DateOnly? ResendCourierDate { get; set; }
    public int? ProofFileId { get; set; }
}

public sealed class PsSubmissionCreateDto
{
    public int AllocationId { get; set; }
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
    public string? EmployeeRemarks { get; set; }
}

public enum PsReviewAction { SaveDraft = 0, Verify = 1, Clarification = 2 }

public sealed class PsReviewDto
{
    public PsReviewAction Action { get; set; }
    public string? ReceivedCourierNo { get; set; }
    public DateOnly? ReceivedDate { get; set; }
    public int? ReceivedFrom { get; set; }
    public int? ReceivedTo { get; set; }
    public string? Remarks { get; set; }
}

public sealed class PsFileDto
{
    public int Id { get; set; }
    public PannaiFileKind Kind { get; set; }
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime UploadedAt { get; set; }
}

// ---------------------------------------------------------------- subscribers (Phase B)

public sealed class PsSubscriptionDto
{
    public int Id { get; set; }
    public int SubmissionId { get; set; }
    public string SubmissionNo { get; set; } = "";
    public int ReceiptNo { get; set; }
    public string ReceiptCode { get; set; } = "";
    public string RegistrationNo { get; set; } = "";
    public int RegionId { get; set; }
    public string? RegionName { get; set; }
    public int PlanId { get; set; }
    public string PlanLabel { get; set; } = "";
    public int PlanIssues { get; set; }
    public int PlanYears { get; set; }

    public int? SubscriberId { get; set; }
    public string? Name { get; set; }
    public string? FatherName { get; set; }
    public string? DoorStreet { get; set; }
    public string? VillagePost { get; set; }
    public string? District { get; set; }
    public string? Pincode { get; set; }
    public string? Mobile { get; set; }

    public DateOnly? StartMonth { get; set; }
    public DateOnly? ValidTill { get; set; }
    public PannaiSubscriptionType? Type { get; set; }
    public int? PreviousSubscriptionId { get; set; }
    public string? PreviousRegistrationNo { get; set; }
    public string? RenewedByRegistrationNo { get; set; }
    public PannaiEntryStatus EntryStatus { get; set; }
    public DateTime? EnteredAt { get; set; }
    public string? EnteredByName { get; set; }

    /// <summary>Active / Expired - derived from ValidTill vs today.</summary>
    public string? ValidityStatus { get; set; }
    public int? DaysSinceExpiry { get; set; }
    public int IssuesLabelled { get; set; }
    public string? EmployeeName { get; set; }
}

public enum PsEntryMode
{
    /// <summary>Brand-new subscriber (rejected with 409 when the mobile already has subscriptions,
    /// so the Office ID must choose one of the explicit options below).</summary>
    New = 0,
    /// <summary>The mobile matches someone else's record: keep that record unchanged and register a
    /// separate subscriber (no merge).</summary>
    KeepExistingAndContinue = 1,
    /// <summary>Additional subscription for the same existing subscriber.</summary>
    Additional = 2,
    /// <summary>Renewal of an expired subscription (linked, history preserved).</summary>
    Renewal = 3
}

public sealed class PsEntryDto
{
    public PsEntryMode Mode { get; set; }
    public int? LinkSubscriberId { get; set; }
    public int? PreviousSubscriptionId { get; set; }
    public bool SaveAsDraft { get; set; }
    public string Name { get; set; } = "";
    public string? FatherName { get; set; }
    public string? DoorStreet { get; set; }
    public string? VillagePost { get; set; }
    public string? District { get; set; }
    public string? Pincode { get; set; }
    public string Mobile { get; set; } = "";
    public DateOnly? StartMonth { get; set; }
}

public sealed class PsMobileCheckDto
{
    public string Mobile { get; set; } = "";
    public List<PsSubscriberMatchDto> Matches { get; set; } = new();
}

public sealed class PsSubscriberMatchDto
{
    public int SubscriberId { get; set; }
    public string Name { get; set; } = "";
    public string? FatherName { get; set; }
    public string? VillagePost { get; set; }
    public List<PsSubscriptionDto> Subscriptions { get; set; } = new();
    public bool HasActive { get; set; }
    /// <summary>Latest expired subscription not yet renewed - the one a renewal would link to.</summary>
    public int? RenewableSubscriptionId { get; set; }
}

public sealed class PsSubscriptionReportDto
{
    public int Total { get; set; }
    public int Active { get; set; }
    public int Expired { get; set; }
    public int Expired0To30 { get; set; }
    public int Expired31Plus { get; set; }
    public int? ExpiringSoon { get; set; }
    public int VerifiedReceipts { get; set; }
    public int EntriesCompleted { get; set; }
    public int EntriesPending { get; set; }
    public int NewCount { get; set; }
    public int AdditionalCount { get; set; }
    public int RenewalCount { get; set; }
    public List<PsSubscriptionDto> Rows { get; set; } = new();
}

// ---------------------------------------------------------------- dispatch (Phase C)

public sealed class PsDispatchReviewDto
{
    public PsIssueDto? Issue { get; set; }
    public int RegionId { get; set; }
    public string? RegionName { get; set; }
    public string? WindowNote { get; set; }
    public bool BatchDispatched { get; set; }
    public int Total { get; set; }
    public int Active { get; set; }
    public int Expired0To30 { get; set; }
    public int Expired31Plus { get; set; }
    public int Eligible { get; set; }
    public int Excluded { get; set; }
    public int AlreadyLabelled { get; set; }
    public int ReadyForDispatch { get; set; }
    public List<PsDispatchRowDto> Rows { get; set; } = new();
}

public sealed class PsDispatchRowDto
{
    public int SubscriptionId { get; set; }
    public string RegistrationNo { get; set; } = "";
    public int ReceiptNo { get; set; }
    public string Name { get; set; } = "";
    public string Mobile { get; set; } = "";
    public string PlanLabel { get; set; } = "";
    public DateOnly? StartMonth { get; set; }
    public DateOnly? ValidTill { get; set; }
    public string ValidityStatus { get; set; } = "";
    public int? DaysSinceExpiry { get; set; }
    public bool EligibleForIssue { get; set; }
    public string? IneligibleReason { get; set; }
    public bool Excluded { get; set; }
    public bool Labelled { get; set; }
    public string? LabelStatus { get; set; }
}

public sealed class PsExcludeDto
{
    public int IssueId { get; set; }
    public int RegionId { get; set; }
    public List<int> SubscriptionIds { get; set; } = new();
    public bool Exclude { get; set; } = true;
}

public sealed class PsIssueRegionDto
{
    public int IssueId { get; set; }
    public int RegionId { get; set; }
}

public sealed class PsGenerateResultDto
{
    public int Created { get; set; }
    public int AlreadyExisting { get; set; }
    public int Excluded { get; set; }
}

public sealed class PsLabelDto
{
    public int Id { get; set; }
    public int SubscriptionId { get; set; }
    public int RegionId { get; set; }
    public string? RegionName { get; set; }
    public string RegistrationNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string? FatherName { get; set; }
    public string? DoorStreet { get; set; }
    public string? VillagePost { get; set; }
    public string? District { get; set; }
    public string? Pincode { get; set; }
    public string? Mobile { get; set; }
    public PannaiLabelStatus Status { get; set; }
    public int PrintCount { get; set; }
    public DateTime GeneratedAt { get; set; }
    public DateTime? LastPrintedAt { get; set; }
}

public sealed class PsPrintDto
{
    public List<int> LabelIds { get; set; } = new();
}

// ---------------------------------------------------------------- dashboards and reports

public sealed class PsKpiDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public long Value { get; set; }
    public string? Hint { get; set; }
    public string Tone { get; set; } = "green";
    /// <summary>Receipt-book equivalent of Value (e.g. "200 Books"), shown as the card footer on the
    /// RM / SMM dashboards; null when the view does not count books.</summary>
    public string? Books { get; set; }
}

public sealed class PsBreakdownRowDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Sub { get; set; }
    public string? Role { get; set; }
    public int Allocated { get; set; }
    public int Collected { get; set; }
    public int Verified { get; set; }
    public int Pending { get; set; }
    public decimal CollectionValue { get; set; }
    public int AllocationCount { get; set; }
}

public sealed class PsDashboardDto
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public List<PsKpiDto> Kpis { get; set; } = new();
    public int Allocated { get; set; }
    public int Collected { get; set; }
    public int PendingCollection { get; set; }
    public string BreakdownTitle { get; set; } = "";
    public List<PsBreakdownRowDto> Breakdown { get; set; } = new();
    public List<PsBreakdownRowDto> ByRole { get; set; } = new();
    public List<PsSubmissionDto> RecentSubmissions { get; set; } = new();
    public int ExpiredSubscribers { get; set; }

    /// <summary>Header selectors (SMM dashboard design): the receipt codes / states the caller may see,
    /// and the value the figures were filtered by (null = all).</summary>
    public List<PsDashboardFilterOption> ReceiptCodes { get; set; } = new();
    public List<PsDashboardFilterOption> States { get; set; } = new();
    public string? ReceiptCode { get; set; }
    public int? StateId { get; set; }
    /// <summary>Receipts allocated onward to the next level (SMM → RMs, RM → field staff); the base of
    /// the "Overall Submission" donut on those dashboards.</summary>
    public int AllocatedOnward { get; set; }
}

public sealed class PsPaymentRegistrationRowDto
{
    public PsSubmissionDto Submission { get; set; } = new();
    public int VerifiedQty { get; set; }
    public int FormsCompleted { get; set; }
    public int CurrentIssueLabels { get; set; }
    /// <summary>Pending / Labels Generated / Dispatched / Not Eligible for the selected issue.</summary>
    public string DispatchStatus { get; set; } = "";
}

public sealed class PsPaymentRegistrationDto
{
    public PsIssueDto? Issue { get; set; }
    public int TotalSubmissions { get; set; }
    public int FormsSubmitted { get; set; }
    public int VerifiedReceipts { get; set; }
    public decimal CollectionValue { get; set; }
    public decimal PaymentReceived { get; set; }
    public int EntriesCompleted { get; set; }
    public int CurrentIssueLabels { get; set; }
    public int DispatchPending { get; set; }
    public int DispatchLabelsGenerated { get; set; }
    public int DispatchDispatched { get; set; }
    public List<PsPaymentRegistrationRowDto> Rows { get; set; } = new();
}
