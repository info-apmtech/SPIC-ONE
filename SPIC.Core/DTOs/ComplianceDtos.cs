using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

// Compliance module API contracts (2026-12-11). Enums serialize as integers like the rest of the API.

public class CmpDocumentTypeFieldDto
{
    public ComplianceFieldKey FieldKey { get; set; }
    public bool IsVisible { get; set; }
    public bool IsRequired { get; set; }
    public int SortOrder { get; set; }
}

public class CmpDocumentTypeDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int DefaultReminderDays { get; set; }
    public bool RequiresStateApproval { get; set; }
    public bool RequiresCentralApproval { get; set; }
    public bool RequiresGovernmentApproval { get; set; }
    public bool IsActive { get; set; }
    /// <summary>Number of certificates (any version) of this type; a type with certificates cannot be deleted.</summary>
    public int CertificateCount { get; set; }
    public List<CmpDocumentTypeFieldDto> Fields { get; set; } = new();
}

public class CmpDocumentTypeSaveDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int DefaultReminderDays { get; set; }
    public bool RequiresStateApproval { get; set; }
    public bool RequiresCentralApproval { get; set; }
    public bool RequiresGovernmentApproval { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>Null or empty on create = all ten keys with the defaults; null on update = leave the fields as they are.</summary>
    public List<CmpDocumentTypeFieldDto>? Fields { get; set; }
}

public class CmpStatusDto
{
    public bool IsActive { get; set; }
}

public class CmpSpecialtyDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
}

public class CmpConfigRowDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool RequiresState { get; set; }
    public bool RequiresCentral { get; set; }
    public bool RequiresGovernment { get; set; }
    public int ReminderDays { get; set; }
    public bool IsActive { get; set; }
}

public class CmpSettingsDto
{
    public int? StateApproverDesignationId { get; set; }
    public int? CentralApproverDesignationId { get; set; }
    public int? GovernmentApproverDesignationId { get; set; }
    public int? WatcherDesignationId { get; set; }
    public List<int> StateApproverStateIds { get; set; } = new();
}

public class CmpLookupDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Code { get; set; }
    public string? Extra { get; set; }
}

public class CmpDealerLookupDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Code { get; set; }
    public string? GreenStarCode { get; set; }
}

public class CmpPageAccessDto
{
    public bool View { get; set; }
    public bool Entry { get; set; }
    public bool Update { get; set; }
    public bool Delete { get; set; }
}

public class CmpMeDto
{
    public bool IsAdmin { get; set; }
    public bool IsWatcher { get; set; }
    public List<ComplianceStage> Stages { get; set; } = new();
    /// <summary>Entry permission on the Certificates page (may create / renew).</summary>
    public bool CanEntry { get; set; }
    /// <summary>Keyed by the PagePermission name (ComplianceDashboard, ComplianceDocumentTypes, ...).</summary>
    public Dictionary<string, CmpPageAccessDto> Pages { get; set; } = new();
}

// ---------------------------------------------------------------- certificates, files, approvals (Task 4)

/// <summary>One page of a list. PageSize defaults to 10 and is capped at 100.</summary>
public class CmpPaged<T>
{
    public List<T> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public class CmpFileDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string? ContentType { get; set; }
    public string UploadedByUserId { get; set; } = string.Empty;
    public string? UploadedByName { get; set; }
    public DateTime UploadedAt { get; set; }
    public bool IsDeleted { get; set; }
    public string? DeletedByName { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>List row: every display name the UI needs, plus derived validity and the file list.</summary>
public class CmpCertificateRowDto
{
    public int Id { get; set; }
    public Guid CertificateGroupId { get; set; }
    public int VersionNo { get; set; }
    public int? PreviousVersionId { get; set; }
    public bool IsRenewal { get; set; }
    public bool IsCurrent { get; set; }

    public int DocumentTypeId { get; set; }
    public string DocumentTypeName { get; set; } = string.Empty;
    public int? StateId { get; set; }
    public string? StateName { get; set; }
    public int? RegionId { get; set; }
    public string? RegionName { get; set; }
    public int? HeadquarterId { get; set; }
    public string? HeadquarterName { get; set; }
    public int? EntityDealerId { get; set; }
    public string? EntityName { get; set; }
    public string? EntityCode { get; set; }
    public int? SpecialtyId { get; set; }
    public string? SpecialtyName { get; set; }

    public DateTime? DateOfIssue { get; set; }
    public DateTime? DateOfExpiry { get; set; }
    public int? ReminderDays { get; set; }
    public string? Remarks { get; set; }

    public ComplianceStatus Status { get; set; }
    /// <summary>The stage the certificate waits at; null unless pending.</summary>
    public ComplianceStage? PendingStage { get; set; }
    public ComplianceValidity Validity { get; set; }
    /// <summary>Days to expiry from today's India date (negative once expired); null without an expiry date.</summary>
    public int? DaysLeft { get; set; }
    public ComplianceStage? RejectedStage { get; set; }
    public string? RejectionReason { get; set; }
    public DateTime? SubmittedAt { get; set; }

    public string CreatedByUserId { get; set; } = string.Empty;
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public List<CmpFileDto> Files { get; set; } = new();
}

/// <summary>One required stage of a certificate's chain. State: Waiting, Pending, Approved or Rejected.</summary>
public class CmpStageStepDto
{
    public ComplianceStage Stage { get; set; }
    public string State { get; set; } = "Waiting";
    public string? ByName { get; set; }
    public DateTime? At { get; set; }
    public string? Comments { get; set; }
}

public class CmpHistoryDto
{
    public int Id { get; set; }
    public ComplianceHistoryAction Action { get; set; }
    public ComplianceStage? Stage { get; set; }
    public string? Comments { get; set; }
    public string? ByName { get; set; }
    public DateTime At { get; set; }
}

public class CmpVersionDto
{
    public int Id { get; set; }
    public int VersionNo { get; set; }
    public bool IsRenewal { get; set; }
    public bool IsCurrent { get; set; }
    public ComplianceStatus Status { get; set; }
    public DateTime? DateOfIssue { get; set; }
    public DateTime? DateOfExpiry { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class CmpCertificateDetailDto : CmpCertificateRowDto
{
    /// <summary>Approval flags: copied at submit; for a Draft, the type's current configuration (preview).</summary>
    public bool ReqState { get; set; }
    public bool ReqCentral { get; set; }
    public bool ReqGovernment { get; set; }

    public string? StateComments { get; set; }
    public string? CentralComments { get; set; }
    public string? GovernmentComments { get; set; }
    public string? CheckList { get; set; }
    public string? FeeReceiptNo { get; set; }

    public List<CmpStageStepDto> Stages { get; set; } = new();
    public List<CmpHistoryDto> History { get; set; } = new();
    /// <summary>Every version of this certificate the caller may see, newest first.</summary>
    public List<CmpVersionDto> Versions { get; set; } = new();

    // What the caller may do (the server enforces the same rules).
    public bool CanEdit { get; set; }
    public bool CanSubmit { get; set; }
    public bool CanDelete { get; set; }
    public bool CanRenew { get; set; }
    public bool CanUpload { get; set; }
    public bool CanApprove { get; set; }
    /// <summary>"Approve" or "Approve & Complete" when CanApprove; otherwise null.</summary>
    public string? ApproveLabel { get; set; }
}

public class CmpCertificateSaveDto
{
    public int DocumentTypeId { get; set; }
    public int? StateId { get; set; }
    public int? RegionId { get; set; }
    public int? HeadquarterId { get; set; }
    public int? EntityDealerId { get; set; }
    public int? SpecialtyId { get; set; }
    public DateTime? DateOfIssue { get; set; }
    public DateTime? DateOfExpiry { get; set; }
    public int? ReminderDays { get; set; }
    public string? Remarks { get; set; }
    /// <summary>Submit after saving. On create this is skipped (left Draft) when the type requires a file.</summary>
    public bool Submit { get; set; }
}

public class CmpIdDto
{
    public int Id { get; set; }
}

public class CmpApproveDto
{
    public ComplianceStage Stage { get; set; }
    public string? Comments { get; set; }
    /// <summary>Government stage only.</summary>
    public string? CheckList { get; set; }
    /// <summary>Government stage only.</summary>
    public string? FeeReceiptNo { get; set; }
}

public class CmpRejectDto
{
    public ComplianceStage Stage { get; set; }
    public string Comments { get; set; } = string.Empty;
}

/// <summary>Certificates pending at each stage for the caller (0 for a stage they do not hold).</summary>
public class CmpApprovalCountsDto
{
    public int State { get; set; }
    public int Central { get; set; }
    public int Government { get; set; }
}
