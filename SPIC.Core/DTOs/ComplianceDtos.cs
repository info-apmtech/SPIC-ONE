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
