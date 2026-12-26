using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

// Pannai Seithi - Office ID screens that summarise field staff (Collection & Courier Submissions,
// Employee Collection & Courier Details, Collection Performance Report, Receipt Tracking with its
// Allocation Flow and Employee summary drawers, Subscriber Data Entry list). Every figure is
// computed by the server from the allocation / submission records in the caller's scope.

/// <summary>One field employee (MO / RMDO / MDO / JMDO) with the totals of their field allocations.</summary>
public sealed class PsOfficeEmployeeRowDto
{
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Role { get; set; }
    public int? RegionId { get; set; }
    public string? RegionName { get; set; }
    public int? HqId { get; set; }
    public string? HqName { get; set; }

    /// <summary>Distinct financial years / plans / receipt codes of the employee's allocations.</summary>
    public List<int> FyStartYears { get; set; } = new();
    public List<string> FyLabels { get; set; } = new();
    public List<string> PlanLabels { get; set; } = new();
    public List<string> ReceiptCodes { get; set; } = new();

    public int AllocationCount { get; set; }
    /// <summary>Lowest and highest receipt number allocated (the ranges may not be contiguous).</summary>
    public int? RangeFrom { get; set; }
    public int? RangeTo { get; set; }
    public int Allocated { get; set; }
    /// <summary>Receipt forms collected and submitted.</summary>
    public int Collected { get; set; }
    /// <summary>Receipt forms Office ID has verified.</summary>
    public int Verified { get; set; }
    /// <summary>Collected forms still waiting for verification (pending or clarification).</summary>
    public int PendingVerification { get; set; }
    /// <summary>Allocated - Collected.</summary>
    public int Balance { get; set; }
    public decimal CollectionValue { get; set; }

    public int SubmissionCount { get; set; }
    public int VerifiedSubmissions { get; set; }
    public int PendingSubmissions { get; set; }
    public int ClarificationSubmissions { get; set; }
    /// <summary>Some receipts registered, at least one receipt-level exception still open.</summary>
    public int PartiallyVerifiedSubmissions { get; set; }

    public DateTime? LastAllocatedAt { get; set; }
    /// <summary>Nearest target date among allocations that still have a balance (else the latest).</summary>
    public DateOnly? TargetDate { get; set; }
    public int? DaysLeft { get; set; }
    /// <summary>Target date passed while forms are still uncollected.</summary>
    public bool Overdue { get; set; }
    /// <summary>Not Started / In Progress / Complete (Collected vs Allocated).</summary>
    public string ProgressStatus { get; set; } = "";
}

public sealed class PsCountOption
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class PsOfficeEmployeesDto
{
    /// <summary>Employees per region for the region tabs (counted before the region filter).</summary>
    public List<PsCountOption> Regions { get; set; } = new();
    public List<PsOfficeEmployeeRowDto> Rows { get; set; } = new();
}

/// <summary>Submission counts per verification status (Office ID list KPIs) without loading the rows.</summary>
public sealed class PsSubmissionCountsDto
{
    public int Total { get; set; }
    public int Pending { get; set; }
    public int Clarification { get; set; }
    public int Verified { get; set; }
    public int PartiallyVerified { get; set; }
    public int CollectedForms { get; set; }
}

/// <summary>Employee Collection &amp; Courier Details: the employee's field allocations with their submissions.</summary>
public sealed class PsOfficeEmployeeDetailDto
{
    public PsOfficeEmployeeRowDto Employee { get; set; } = new();
    public List<PsAllocationDto> Allocations { get; set; } = new();
    public List<PsSubmissionDto> Submissions { get; set; } = new();
}

/// <summary>Allocation Flow drawer: one row per region, every stage from receipt stock to field staff.</summary>
public sealed class PsRegionFlowDto
{
    public int RegionId { get; set; }
    public string RegionName { get; set; } = "";
    public List<string> FyLabels { get; set; } = new();
    /// <summary>Receipt stock (ADMIN SAS) that feeds this region's allocations.</summary>
    public int TotalStock { get; set; }
    /// <summary>ADMIN SAS -> HOD MD&amp;CS allocations that feed this region.</summary>
    public int HodApproved { get; set; }
    /// <summary>State MDO's submitted proposal quantity for this region (null = not proposed).</summary>
    public int? StateProposed { get; set; }
    /// <summary>SMM's finalised quantity for this region (null = not finalised yet).</summary>
    public int? SmmFinal { get; set; }
    public int RmReceived { get; set; }
    public int RmDistributed { get; set; }
    public int RmBalance { get; set; }
    public int Collected { get; set; }
    public int Verified { get; set; }
    public int PendingVerification { get; set; }
    /// <summary>Distributed to field staff - collected.</summary>
    public int FieldBalance { get; set; }
}

public sealed class PsAllocationFlowDto
{
    public List<PsRegionFlowDto> Regions { get; set; } = new();
}

/// <summary>Subscriber Data Entry list row: a verified submission plus when its entries last changed.</summary>
public sealed class PsEntrySubmissionRowDto
{
    public PsSubmissionDto Submission { get; set; } = new();
    public DateTime? LastUpdatedAt { get; set; }
}
