namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Pannai Seithi Receipt Management - UI PROTOTYPE state (2026-12-05). Scoped (one instance per
/// circuit/session), in-memory only, seeded once on first use. This is the single source every
/// summary card / table / form on the 3 Pannai Seithi pages reads from, so the figures always
/// reconcile with each other (nothing is a separately hardcoded total).
///
/// NOT a persistence layer: nothing here survives a refresh or reaches a database. A real
/// implementation needs actual entities (allocation, submission, uploaded-file rows), a migration
/// and an API - out of scope for this prototype round by explicit product decision. Every write
/// method below is clearly a local, in-memory mutation only.
/// </summary>
public sealed class PannaiSeithiMockState
{
    private readonly List<PannaiSeithiAllocation> _allocations;
    private readonly List<PannaiSeithiSubmission> _submissions;
    private int _nextSubmissionId = 1;

    public int? SelectedAllocationId { get; set; }

    public PannaiSeithiMockState()
    {
        // Three DISTINCT allocations (different receipt ranges, different unique ids) - deliberately
        // NOT the reference screenshot's repeated "10001-10150" row shown 6 times, which the ticket
        // itself flags as sample-data inconsistency. Real allocations are never merged just because
        // ranges look similar; here they are simply different ranges so that rule is visibly true.
        _allocations = new()
        {
            new() { Id = 1, ReceiptFrom = 10001, ReceiptTo = 10150, AllocatedByName = "R. Suresh (RM)", AllocatedOn = new DateTime(2026, 10, 25), Region = "Trichy", Hq = "Trichy HQ", MarketingOfficerName = "R. Karthik", FinancialYearLabel = "2026 - 2027" },
            new() { Id = 2, ReceiptFrom = 10151, ReceiptTo = 10300, AllocatedByName = "R. Suresh (RM)", AllocatedOn = new DateTime(2026, 10, 25), Region = "Trichy", Hq = "Trichy HQ", MarketingOfficerName = "R. Karthik", FinancialYearLabel = "2026 - 2027" },
            new() { Id = 3, ReceiptFrom = 10301, ReceiptTo = 10450, AllocatedByName = "R. Suresh (RM)", AllocatedOn = new DateTime(2026, 10, 25), Region = "Trichy", Hq = "Trichy HQ", MarketingOfficerName = "R. Karthik", FinancialYearLabel = "2026 - 2027" },
        };

        // Submissions sum to 270 sold across the 3 allocations, leaving 180 available overall - the
        // corrected math the ticket explicitly asked for (450 - 270 = 180, not the screenshot's 108).
        // Spread unevenly on purpose so the 3 allocation-progress states (Completed/In Progress/Not
        // Started - see AllocationStatus) each have a real example: #1 fully sold (150/150), #2
        // partly sold (120/150, 30 left), #3 untouched (0/150).
        _submissions = new()
        {
            New(1, new DateTime(2026, 10, 26), 10001, 10050, 15000m, PannaiPaymentMethod.OnlineTransfer, "SBI", "TXN100000001", PannaiOfficeStatus.Verified, "CE1001", 1),
            New(1, new DateTime(2026, 10, 27), 10051, 10100, 15000m, PannaiPaymentMethod.Cheque,        "ICICI Bank", "CHQ100045", PannaiOfficeStatus.Verified, "CE1002", 1),
            New(1, new DateTime(2026, 10, 28), 10101, 10150, 15000m, PannaiPaymentMethod.DemandDraft,    "HDFC Bank", "DD100210", PannaiOfficeStatus.Verified, "CE1003", 1),
            New(2, new DateTime(2026, 10, 26), 10151, 10200, 15000m, PannaiPaymentMethod.Cheque,        "SBI", "CHQ100046", PannaiOfficeStatus.Pending,  "CE1004", 1),
            New(2, new DateTime(2026, 10, 27), 10201, 10240, 12000m, PannaiPaymentMethod.OnlineTransfer, "SBI", "TXN100000002", PannaiOfficeStatus.Verified, "CE1005", 1),
            New(2, new DateTime(2026, 10, 30), 10241, 10270, 9000m,  PannaiPaymentMethod.Cheque,        "SBI", "CHQ100047", PannaiOfficeStatus.Pending,  "CE1006", 1),
        };
    }

    private PannaiSeithiSubmission New(int allocationId, DateTime date, int from, int to, decimal amount,
        PannaiPaymentMethod method, string bank, string reference, PannaiOfficeStatus status, string courierNo, int books) => new()
    {
        Id = _nextSubmissionId++,
        AllocationId = allocationId,
        SubmissionDate = date,
        SoldFrom = from,
        SoldTo = to,
        CollectionAmount = amount,
        BooksCollected = books,
        PaymentMethod = method,
        PaymentDate = date,
        TransactionOrChequeOrDdNumber = reference,
        BankName = bank,
        PaymentByName = "R. Karthik",
        AccountedInFavourOf = "SPIC Office",
        CourierService = "DTDC",
        CourierNumber = courierNo,
        CourierDate = date.AddDays(-1),
        SubmittedByName = "R. Karthik (MO)",
        OfficeStatus = status,
        VerifiedAt = status == PannaiOfficeStatus.Verified ? date.AddDays(1) : null,
        VerifiedRemarks = status == PannaiOfficeStatus.Verified ? "Physical receipts and courier details verified and confirmed." : null
    };

    public IReadOnlyList<PannaiSeithiAllocation> Allocations => _allocations;

    public PannaiSeithiAllocation? GetAllocation(int id) => _allocations.FirstOrDefault(a => a.Id == id);

    public IReadOnlyList<PannaiSeithiSubmission> SubmissionsFor(int allocationId) =>
        _submissions.Where(s => s.AllocationId == allocationId).OrderByDescending(s => s.SubmissionDate).ToList();

    /// <summary>Sum of SoldQty across every submission already recorded against this allocation.</summary>
    public int SubmittedQty(int allocationId) => _submissions.Where(s => s.AllocationId == allocationId).Sum(s => s.SoldQty);

    /// <summary>Allocated - Submitted. The single formula every "Available Balance" figure uses.</summary>
    public int AvailableBalance(int allocationId)
    {
        var allocation = GetAllocation(allocationId);
        return allocation is null ? 0 : allocation.TotalReceipts - SubmittedQty(allocationId);
    }

    /// <summary>Completed = balance 0 and at least one submission; Not Started = nothing submitted
    /// yet; In Progress = anything in between. Derived, never stored - always consistent with the
    /// same Allocated/Submitted figures the rest of the module shows.</summary>
    public PannaiAllocationStatus AllocationStatus(int allocationId)
    {
        var submitted = SubmittedQty(allocationId);
        if (submitted == 0) return PannaiAllocationStatus.NotStarted;
        return AvailableBalance(allocationId) <= 0 ? PannaiAllocationStatus.Completed : PannaiAllocationStatus.InProgress;
    }

    public PannaiSeithiSubmission? GetSubmission(int id) => _submissions.FirstOrDefault(s => s.Id == id);

    /// <summary>Saves reviewer remarks without changing OfficeStatus (a draft note, not a decision).</summary>
    public void SaveDraftRemarks(int submissionId, string? remarks)
    {
        var s = GetSubmission(submissionId);
        if (s is not null) s.VerifiedRemarks = remarks;
    }

    /// <summary>Marks a submission Verified with remarks and a timestamp. This is an Office-side
    /// review action, not something the submitting MO does to their own request - kept here only
    /// because this round has no separate reviewer role/page; a real implementation must check the
    /// caller is actually authorized to verify, server-side, before accepting this.</summary>
    public void VerifySubmission(int submissionId, string? remarks)
    {
        var s = GetSubmission(submissionId);
        if (s is null) return;
        s.OfficeStatus = PannaiOfficeStatus.Verified;
        s.VerifiedAt = DateTime.Now;
        s.VerifiedRemarks = remarks;
    }

    public int TotalAllocatedAcrossAll => _allocations.Sum(a => a.TotalReceipts);
    public int TotalSubmittedAcrossAll => _allocations.Sum(a => SubmittedQty(a.Id));
    public int TotalAvailableAcrossAll => TotalAllocatedAcrossAll - TotalSubmittedAcrossAll;
    public int TotalBooksAcrossAll => _allocations.Sum(a => a.Books);

    /// <summary>Validates and (if valid) records a new submission in memory. Mirrors the business
    /// rules the ticket calls out; a real implementation must re-check every one of these
    /// server-side too, since client-side checks alone are never a security/consistency boundary.</summary>
    public (bool Ok, string? Error) TrySubmit(PannaiSeithiSubmission draft)
    {
        var allocation = GetAllocation(draft.AllocationId);
        if (allocation is null) return (false, "The selected allocation could not be found.");

        if (draft.SoldFrom < allocation.ReceiptFrom || draft.SoldTo > allocation.ReceiptTo)
            return (false, $"The sold receipt range must fall within the allocated range {allocation.RangeLabel}.");

        if (draft.SoldTo < draft.SoldFrom)
            return (false, "\"To Sold Receipt No.\" cannot be before \"From Sold Receipt No.\".");

        // Overlap check against every existing submission for the SAME allocation (never across
        // different allocations - two allocations never share a receipt range by construction, but
        // this still scopes strictly by AllocationId, never by range-text matching).
        var overlaps = SubmissionsFor(draft.AllocationId)
            .Any(s => draft.SoldFrom <= s.SoldTo && s.SoldFrom <= draft.SoldTo);
        if (overlaps)
            return (false, "This receipt range overlaps a submission already recorded for this allocation.");

        if (draft.SoldQty > AvailableBalance(draft.AllocationId))
            return (false, $"Only {AvailableBalance(draft.AllocationId)} receipts are still available for this allocation.");

        draft.Id = _nextSubmissionId++;
        _submissions.Add(draft);
        return (true, null);
    }
}
