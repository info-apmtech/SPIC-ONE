using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SPIC.Core.Entities;

public class CSR2
{
    [Key] public int Id { get; set; }
    [Required] public int CSR1Id { get; set; }
    public CSR1? CSR1 { get; set; }
    public CSR2Status Status { get; set; } = CSR2Status.Draft;
    public DateTime? ActualEventDate { get; set; }
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    // Multi-day event support (2026-11-30): ActualEventDate above doubles as the From/Start date for
    // a multi-day event; EventEndDate is only ever populated when IsMultiDayEvent is true. StartTime/
    // EndTime are not required (and are cleared server-side on save) for multi-day events - a
    // multi-day training program has no single start/end time, only a date range.
    public bool IsMultiDayEvent { get; set; }
    public DateTime? EventEndDate { get; set; }
    [MaxLength(100)] public string? EventCoordinatorEmployeeId { get; set; }
    [MaxLength(500)] public string? ActualLocation { get; set; }
    public int? ExpectedParticipantsCount { get; set; }
    [MaxLength(2000)] public string? Remarks { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [MaxLength(100)] public string? CreatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    [MaxLength(100)] public string? UpdatedBy { get; set; }
    public DateTime? SubmittedAt { get; set; }
    [MaxLength(100)] public string? SubmittedBy { get; set; }
    // Validation audit
    [MaxLength(100)]
    public string? ValidateBy { get; set; }

    public DateTime? ValidateAt { get; set; }

    // Approval audit
    [MaxLength(100)]
    public string? ApprovedBy { get; set; }

    public DateTime? ApprovedAt { get; set; }
    public ICollection<CSR2Participant> Participants { get; set; } = new List<CSR2Participant>();
    public ICollection<CSR2Employee> Employees { get; set; } = new List<CSR2Employee>();
    public ICollection<CSR2Media> Media { get; set; } = new List<CSR2Media>();
    public ICollection<CSR2Expense> Expenses { get; set; } = new List<CSR2Expense>();
    public ICollection<CSR2Products1> Products1 { get; set; }
    = new List<CSR2Products1>();

    public ICollection<CSR2Products2> Products2 { get; set; }
        = new List<CSR2Products2>();

    public ICollection<CSR2Products3> Products3 { get; set; }
        = new List<CSR2Products3>();

    public ICollection<CSR2ApprovalDetails> ApprovalDetails { get; set; }
       = new List<CSR2ApprovalDetails>();

    [Column(TypeName = "date")]
    public DateTime? NoteApprovalDate { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal? NoteApprovalAmount { get; set; }

    [MaxLength(255)]
    public string? NoteApprovalFileName { get; set; }

    [Column(TypeName = "bytea")]
    public byte[]? NoteApprovalFileData { get; set; }
}

public class CSR2Products1
{
    [Key]
    public int Id { get; set; }

    [Required]
    public int CSR2Id { get; set; }

    public CSR2? CSR2 { get; set; }

    [Column(TypeName = "integer[]")]
    public int[] CropId { get; set; } = Array.Empty<int>();

    [Column(TypeName = "integer[]")]
    public int[] ProductId { get; set; } = Array.Empty<int>();

    public bool IsActive { get; set; } = true;
}


public class CSR2Products2
{
    [Key]
    public int Id { get; set; }

    [Required]
    public int CSR2Id { get; set; }

    public CSR2? CSR2 { get; set; }

    [Column(TypeName = "integer[]")]
    public int[] CropId { get; set; } = Array.Empty<int>();

    [Column(TypeName = "integer[]")]
    public int[] ProductId { get; set; } = Array.Empty<int>();

    public bool IsActive { get; set; } = true;
}


public class CSR2Products3
{
    [Key]
    public int Id { get; set; }

    [Required]
    public int CSR2Id { get; set; }

    public CSR2? CSR2 { get; set; }

    [Column(TypeName = "integer[]")]
    public int[] CropId { get; set; } = Array.Empty<int>();

    [Column(TypeName = "integer[]")]
    public int[] ProductId { get; set; } = Array.Empty<int>();

    public bool IsActive { get; set; } = true;
}

public class CSR2Participant
{
    [Key]
    public int Id { get; set; }

    [Required]
    public int CSR2Id { get; set; }

    public CSR2? CSR2 { get; set; }

    // Farmer / Dealer master Id when participant is selected from master.
    // Null when participant is manually entered as "Other".
    public int? ParticipantSourceId { get; set; }

    // Examples: SasFarmers, Dealer, etc.
    // Null for manually entered "Other" participant.
    [MaxLength(50)]
    public string? ParticipantSource { get; set; }

    [MaxLength(150)]
    public string? Name { get; set; }

    [MaxLength(20)]
    public string? PhoneNumber { get; set; }

    [Required, MaxLength(50)]
    public string Role { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class CSR2Employee
{
    [Key] public int Id { get; set; }
    [Required] public int CSR2Id { get; set; }
    public CSR2? CSR2 { get; set; }
    // Stores Employeelogins.UserId.
    [Required, MaxLength(100)] public string EmployeeInformationId { get; set; } = "";
    [Required, MaxLength(80)] public string RoleName { get; set; } = "";
}

public class CSR2Media
{
    [Key] public int Id { get; set; }
    [Required] public int CSR2Id { get; set; }
    public CSR2? CSR2 { get; set; }
    [Required, MaxLength(20)] public string MediaType { get; set; } = "Photo";
    [Required, MaxLength(260)] public string OriginalFileName { get; set; } = "";
    [Required, MaxLength(150)] public string ContentType { get; set; } = "";
    public long FileSizeBytes { get; set; }
    [Required, MaxLength(600)] public string StorageKey { get; set; } = "";
    [MaxLength(500)] public string? Caption { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    [MaxLength(100)] public string? UploadedBy { get; set; }
}

public class CSR2Expense
{
    [Key] public int Id { get; set; }
    [Required] public int CSR2Id { get; set; }
    public CSR2? CSR2 { get; set; }
    // FK -> ExpenseInformations.Id. Duplicate values are allowed for multiple bill rows.
    [Required] public int ExpenseInformationId { get; set; }
    public ExpenseInformation? ExpenseInformation { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal? ActualAmount { get; set; }
    [MaxLength(100)] public string? BillNo { get; set; }
    public DateTime? ExpenseDate { get; set; }
    public ICollection<CSR2ExpenseProof> Proofs { get; set; } = new List<CSR2ExpenseProof>();
}

public class CSR2ExpenseProof
{
    [Key] public int Id { get; set; }
    [Required] public int CSR2ExpenseId { get; set; }
    public CSR2Expense? CSR2Expense { get; set; }
    [Required, MaxLength(260)] public string OriginalFileName { get; set; } = "";
    [Required, MaxLength(150)] public string ContentType { get; set; } = "";
    public long FileSizeBytes { get; set; }
    [Required, MaxLength(600)] public string StorageKey { get; set; } = "";
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}

public class CSR2ApprovalDetails
{
    [Key]
    public int Id { get; set; }

    [Required]
    public int CSR2Id { get; set; }

    [ForeignKey(nameof(CSR2Id))]
    public CSR2? CSR2 { get; set; }

    [MaxLength(100)]
    public string? ApprovedBy { get; set; }

    public DateTime? ApprovedAt { get; set; }

    [MaxLength(50)]
    public string? ApproverLevel { get; set; }

    [MaxLength(100)]
    public string? CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(100)]
    public string? UpdatedBy { get; set; }

    public DateTime? UpdatedAt { get; set; }
}


public enum CSR2Status
{
    Draft = 0,
    Submitted = 1,
    Validated = 2,
    Approved = 3,
    Rejected = 4,
    Level1Approved = 5,
    Level2Approved = 6,
    Level3Approved = 7
}
