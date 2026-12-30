using System.ComponentModel.DataAnnotations;

namespace SPIC.Core.Entities;

// Compliance module (2026-12-11, docs/superpowers/specs/2026-12-11-compliance-module-design.md).
// Timestamps are local (India) time, stored as "timestamp without time zone", like UnavailabilityReason.

public enum ComplianceStage { State = 1, Central = 2, Government = 3 }

public enum ComplianceStatus
{
    Draft = 0, PendingState = 1, PendingCentral = 2, PendingGovernment = 3, Approved = 4, Rejected = 5, DirectPending = 6,  DirectInProcess = 7
}

/// <summary>Derived, never stored.</summary>
public enum ComplianceValidity { NotApplicable = 0, Valid = 1, ExpiringSoon = 2, Expired = 3 }

public enum ComplianceFieldKey
{
    State, Region, HQ, Entity, Specialty, DateOfIssue, DateOfExpiry, ReminderDays, UploadDoc, Remarks,
    Fertilizer, // new keys are appended: the API sends them as numbers
    DealerId
}

/// <summary>The certificate's Entity field: which company it is for.</summary>
public enum ComplianceEntityCompany { Spic = 1, GreenStar = 2, Both = 3 }

public enum ComplianceHistoryAction
{
    Created, Edited, Submitted, Approved, Rejected, Resubmitted, Completed, RenewalStarted, FileAdded, FileRemoved, Deleted
}

public enum ComplianceNotificationType
{
    ApprovalNeeded, StageApproved, Rejected, Completed, ExpiringSoon, Expired
}

/// <summary>Admin-managed certificate / document type and its approval chain.</summary>
public class ComplianceDocumentType
{
    public int Id { get; set; }
    [Required, MaxLength(150)] public string Name { get; set; } = string.Empty;
    [MaxLength(500)] public string? Description { get; set; }
    public int DefaultReminderDays { get; set; }
    public bool RequiresStateApproval { get; set; }
    public bool RequiresCentralApproval { get; set; }
    public bool RequiresGovernmentApproval { get; set; }
    public bool IsActive { get; set; } = true;
    [MaxLength(100)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    [MaxLength(100)] public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public List<ComplianceDocumentTypeField> Fields { get; set; } = new();
}

/// <summary>Which form fields a document type shows, and which of them are required.</summary>
public class ComplianceDocumentTypeField
{
    public int Id { get; set; }
    public int DocumentTypeId { get; set; }
    public ComplianceDocumentType? DocumentType { get; set; }
    public ComplianceFieldKey FieldKey { get; set; }
    public bool IsVisible { get; set; }
    public bool IsRequired { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>Small master for the certificate's Specialty field.</summary>
public class ComplianceSpecialty
{
    public int Id { get; set; }
    [Required, MaxLength(150)] public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    [MaxLength(100)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    [MaxLength(100)] public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>Single row (Id = 1): which designation approves at each stage, and who watches everything.</summary>
public class ComplianceSetting
{
    public int Id { get; set; }
    public int? StateApproverDesignationId { get; set; }
    public int? CentralApproverDesignationId { get; set; }
    public int? GovernmentApproverDesignationId { get; set; }
    public int? WatcherDesignationId { get; set; }
    [MaxLength(100)] public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public List<ComplianceSettingState> LimitStates { get; set; } = new();
}

/// <summary>States an approver stage is limited to (none = all states).</summary>
public class ComplianceSettingState
{
    public int Id { get; set; }
    public int SettingId { get; set; }
    public ComplianceSetting? Setting { get; set; }
    public int StateId { get; set; }
}

/// <summary>One row per certificate version.</summary>
public class ComplianceCertificate
{
    public int Id { get; set; }

    /// <summary>Same for every version of one certificate.</summary>
    public Guid CertificateGroupId { get; set; }
    public int VersionNo { get; set; } = 1;
    public int? PreviousVersionId { get; set; }
    public bool IsRenewal { get; set; }
    public bool IsCurrent { get; set; } = true;

    public int DocumentTypeId { get; set; }
    public ComplianceDocumentType? DocumentType { get; set; }

    public int? StateId { get; set; }
    public int? RegionId { get; set; }
    public int? HeadquarterId { get; set; }

    public ComplianceEntityCompany? EntityCompany { get; set; }

    /// <summary>The chosen dealer (DealerId field); the name and code are snapshots taken when it was chosen.</summary>
    public int? EntityDealerId { get; set; }
    [MaxLength(300)] public string? EntityName { get; set; }
    [MaxLength(100)] public string? EntityCode { get; set; }

    public int[] SpecialtyIds { get; set; } = Array.Empty<int>();
    /// <summary>Products.Id of the chosen fertilisers.</summary>
    public int[] FertilizerProductIds { get; set; } = Array.Empty<int>();
    public DateTime? DateOfIssue { get; set; }
    public DateTime? DateOfExpiry { get; set; }
    public int? ReminderDays { get; set; }
    [MaxLength(1000)] public string? Remarks { get; set; }

    public ComplianceStatus Status { get; set; } = ComplianceStatus.Draft;

    // Approval flags copied from the document type at submit, so later configuration changes
    // do not re-route a certificate already in flight.
    public bool ReqState { get; set; }
    public bool ReqCentral { get; set; }
    public bool ReqGovernment { get; set; }

    /// <summary>"Submission of Renewal" date on the approval screens.</summary>
    public DateTime? SubmittedAt { get; set; }

    [MaxLength(2000)] public string? StateComments { get; set; }
    [MaxLength(2000)] public string? CentralComments { get; set; }
    [MaxLength(2000)] public string? GovernmentComments { get; set; }
    [MaxLength(2000)] public string? CheckList { get; set; }
    [MaxLength(100)] public string? FeeReceiptNo { get; set; }

    [MaxLength(100)] public string? StateApprovedByUserId { get; set; }
    [MaxLength(200)] public string? StateApprovedByName { get; set; }
    public DateTime? StateApprovedAt { get; set; }
    [MaxLength(100)] public string? CentralApprovedByUserId { get; set; }
    [MaxLength(200)] public string? CentralApprovedByName { get; set; }
    public DateTime? CentralApprovedAt { get; set; }
    [MaxLength(100)] public string? GovernmentApprovedByUserId { get; set; }
    [MaxLength(200)] public string? GovernmentApprovedByName { get; set; }
    public DateTime? GovernmentApprovedAt { get; set; }

    public ComplianceStage? RejectedStage { get; set; }
    [MaxLength(2000)] public string? RejectionReason { get; set; }

    public DateTime? ExpiringNotifiedAt { get; set; }
    public DateTime? ExpiredNotifiedAt { get; set; }

    [Required, MaxLength(100)] public string CreatedByUserId { get; set; } = string.Empty;
    [MaxLength(200)] public string? CreatedByName { get; set; }
    [MaxLength(100)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    [MaxLength(100)] public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public List<ComplianceCertificateFile> Files { get; set; } = new();
    public List<ComplianceCertificateHistory> History { get; set; } = new();

    [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "numeric(18,2)")]
    public decimal? DirectRenewalReceiptAmount { get; set; }
    public DateTime? DirectRenewalReceiptDate { get; set; }
    [MaxLength(1000)] public string? DirectRenewalRemarks { get; set; }
    public DateTime? DirectRenewalCompletedAt { get; set; }
    public int? DirectRenewalNewCertificateId { get; set; }
}

public class ComplianceCertificateFile
{
    public int Id { get; set; }
    public int CertificateId { get; set; }
    public ComplianceCertificate? Certificate { get; set; }
    [Required, MaxLength(260)] public string FileName { get; set; } = string.Empty;
    [Required, MaxLength(500)] public string StoredPath { get; set; } = string.Empty;
    [MaxLength(150)] public string? ContentType { get; set; }
    public long SizeBytes { get; set; }
    [Required, MaxLength(100)] public string UploadedByUserId { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; } = DateTime.Now;

    // Removing a file after submit is a soft delete; the file stays in the audit trail.
    public bool IsDeleted { get; set; }
    [MaxLength(100)] public string? DeletedBy { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public class ComplianceCertificateHistory
{
    public int Id { get; set; }
    public int CertificateId { get; set; }
    public ComplianceCertificate? Certificate { get; set; }
    public ComplianceHistoryAction Action { get; set; }
    public ComplianceStage? Stage { get; set; }
    [MaxLength(2000)] public string? Comments { get; set; }
    [Required, MaxLength(100)] public string ByUserId { get; set; } = string.Empty;
    [MaxLength(200)] public string? ByName { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
}

/// <summary>In-app notice for one user (modelled on PublicityNotification).</summary>
public class ComplianceNotification
{
    public int Id { get; set; }
    [Required, MaxLength(100)] public string TargetUserId { get; set; } = string.Empty;
    [MaxLength(200)] public string Title { get; set; } = string.Empty;
    [MaxLength(500)] public string Message { get; set; } = string.Empty;
    public int CertificateId { get; set; }
    public ComplianceNotificationType Type { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? ReadAt { get; set; }
}
