namespace SPIC.MauiBlazorApp.Shared.Services;

// Pannai Seithi Receipt Management - UI PROTOTYPE models (2026-12-05).
// There is no backend module for this feature anywhere in the solution (no entity, controller,
// migration or API) - confirmed by a solution-wide search before this file was added. Per explicit
// product decision this round, the 3 pages are built as a UI-only scaffold: these types model the
// shape a real backend would return, but every instance lives only in PannaiSeithiMockState (in
// memory, per circuit) - nothing here is persisted, and nothing is read from or written to a
// database. Do not wire a real API to these types without first designing the entities/migration
// this module genuinely needs (allocations, submissions, uploaded files) and getting that approved,
// per the ticket's own "no new DB tables without approval" / "report the gap, don't pretend it's
// integrated" constraints.

/// <summary>One receipt-book allocation handed to the signed-in user by an RM. One real allocation =
/// one unique Id; two allocations are NEVER merged just because their receipt ranges look similar -
/// every lookup in this module is by Id, never by range text.</summary>
public sealed class PannaiSeithiAllocation
{
    public int Id { get; set; }
    public int ReceiptFrom { get; set; }
    public int ReceiptTo { get; set; }
    public int ReceiptsPerBook { get; set; } = 50;
    public string AllocatedByName { get; set; } = "";
    public DateTime AllocatedOn { get; set; }
    public string Region { get; set; } = "";
    public string Hq { get; set; } = "";
    public string MarketingOfficerName { get; set; } = "";
    public string FinancialYearLabel { get; set; } = "";

    /// <summary>Inclusive range size - the single formula every total/balance figure in this module
    /// derives from. Never a separate hand-entered "books x per-book" product.</summary>
    public int TotalReceipts => ReceiptTo - ReceiptFrom + 1;
    public int Books => (int)Math.Ceiling(TotalReceipts / (double)ReceiptsPerBook);
    public string RangeLabel => $"{ReceiptFrom} - {ReceiptTo}";
}

public enum PannaiPaymentMethod { OnlineTransfer, Cheque, DemandDraft }

/// <summary>Allocation-level progress, derived (never stored) from Allocated vs Submitted - see
/// PannaiSeithiMockState.AllocationStatus. Not the same thing as a submission's OfficeStatus.</summary>
public enum PannaiAllocationStatus { NotStarted, InProgress, Completed }

/// <summary>Office-side review status. Only two values exist anywhere in this prototype
/// (Pending, Verified) - the exact set a real backend would own is NOT invented beyond what's
/// needed to render the reference screenshots; a third "Rejected"/"Returned" style status should
/// come from the real workflow design, not be guessed here.</summary>
public enum PannaiOfficeStatus { Pending, Verified }

/// <summary>One "sold receipts + payment + courier" submission against exactly one allocation
/// (by AllocationId, never by matching range text).</summary>
public sealed class PannaiSeithiSubmission
{
    public int Id { get; set; }
    public int AllocationId { get; set; }
    public DateTime SubmissionDate { get; set; }

    public int SoldFrom { get; set; }
    public int SoldTo { get; set; }
    /// <summary>Inclusive continuous range only: To - From + 1. Never derived from book count.</summary>
    public int SoldQty => SoldTo - SoldFrom + 1;

    public decimal CollectionAmount { get; set; }
    public int BooksCollected { get; set; }

    public PannaiPaymentMethod PaymentMethod { get; set; }
    public DateTime PaymentDate { get; set; }
    public string? TransactionOrChequeOrDdNumber { get; set; }
    public string? BankName { get; set; }
    public string PaymentByName { get; set; } = "";
    public string? AccountedInFavourOf { get; set; }
    public string? PaymentProofFileName { get; set; }

    public string CourierService { get; set; } = "";
    public string CourierNumber { get; set; } = "";
    public DateTime CourierDate { get; set; }
    public string? CourierProofFileName { get; set; }

    public string SubmittedByName { get; set; } = "";
    public PannaiOfficeStatus OfficeStatus { get; set; } = PannaiOfficeStatus.Pending;
    public DateTime? VerifiedAt { get; set; }
    public string? VerifiedRemarks { get; set; }

    public string SoldRangeLabel => $"{SoldFrom} - {SoldTo}";

    /// <summary>Display code only (e.g. "SPC26") - cosmetic, not a real identifier anything keys off.</summary>
    public string SubmissionCode => $"SPC{Id:00}";
}
