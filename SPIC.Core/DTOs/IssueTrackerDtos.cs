using SPIC.Core.Entities;

namespace SPIC.Core.DTOs;

public sealed class IssueCaptchaDto
{
    public string Token { get; set; } = "";
    /// <summary>A PNG as a data: URL.</summary>
    public string Image { get; set; } = "";
}

public sealed class IssueOtpRequestDto
{
    public string? Phone { get; set; }
    public string? CaptchaToken { get; set; }
    public string? CaptchaAnswer { get; set; }
}

public sealed class IssueOtpResponseDto
{
    public int ExpiresInSeconds { get; set; }
    public int ResendInSeconds { get; set; }
    /// <summary>Development without a real SMS provider only.</summary>
    public string? DevCode { get; set; }
}

public sealed class IssueCreatedDto
{
    public int Id { get; set; }
    public string ReferenceNo { get; set; } = "";
}

public sealed class IssueErrorDto
{
    public string Message { get; set; } = "";
}

public sealed class IssueListItemDto
{
    public int Id { get; set; }
    public string ReferenceNo { get; set; } = "";
    public string Module { get; set; } = "";
    public string Description { get; set; } = "";
    public IssueStatus Status { get; set; }
    public IssueSource Source { get; set; }
    public string ReporterName { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public int AttachmentCount { get; set; }
}

public sealed class IssueListDto
{
    /// <summary>True for the person who handles issues: sees every issue and may change its status.</summary>
    public bool CanManage { get; set; }
    public List<IssueListItemDto> Items { get; set; } = new();
}

public sealed class IssueDetailDto
{
    public IssueListItemDto Issue { get; set; } = new();
    public string? ReporterPhone { get; set; }
    public string? ReporterEmail { get; set; }
    public bool CanManage { get; set; }
    public List<IssueAttachmentDto> Attachments { get; set; } = new();
    public List<IssueHistoryDto> History { get; set; } = new();
}

public sealed class IssueAttachmentDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
}

public sealed class IssueHistoryDto
{
    public IssueStatus FromStatus { get; set; }
    public IssueStatus ToStatus { get; set; }
    public string? Remark { get; set; }
    public string ByName { get; set; } = "";
    public DateTime AtUtc { get; set; }
}

public sealed class IssueStatusUpdateDto
{
    public IssueStatus Status { get; set; }
    public string? Remark { get; set; }
}

public sealed class IssueReporterDto
{
    public string Name { get; set; } = "";
    public string? Phone { get; set; }
    public string? Email { get; set; }
}
