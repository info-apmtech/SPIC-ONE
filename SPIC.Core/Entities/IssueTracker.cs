namespace SPIC.Core.Entities;

// Issue Tracker (docs/issue-tracker.md). All times are UTC.

public enum IssueStatus
{
    Open = 0,
    InProgress = 1,
    Completed = 2
}

public enum IssueSource
{
    /// <summary>Raised from the login page, proven by captcha + SMS code.</summary>
    Public = 0,
    /// <summary>Raised by a signed-in user.</summary>
    Internal = 1
}

public class IssueTicket
{
    public int Id { get; set; }
    public IssueSource Source { get; set; }
    public IssueStatus Status { get; set; }
    public string Module { get; set; } = "";
    public string Description { get; set; } = "";
    public string ReporterName { get; set; } = "";
    public string? ReporterPhone { get; set; }
    public string? ReporterEmail { get; set; }
    /// <summary>The signed-in reporter's user id; null for a public report.</summary>
    public string? ReporterUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public List<IssueAttachment> Attachments { get; set; } = new();
    public List<IssueHistory> History { get; set; } = new();
}

public class IssueAttachment
{
    public int Id { get; set; }
    public int IssueTicketId { get; set; }
    public string FileName { get; set; } = "";
    /// <summary>File name on disk inside the issue's private folder (never taken from the client).</summary>
    public string StoredName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
}

public class IssueHistory
{
    public int Id { get; set; }
    public int IssueTicketId { get; set; }
    public IssueStatus FromStatus { get; set; }
    public IssueStatus ToStatus { get; set; }
    public string? Remark { get; set; }
    public string ByUserId { get; set; } = "";
    public string ByName { get; set; } = "";
    public DateTime AtUtc { get; set; }
}

/// <summary>SMS code for a public report. Only the hash is kept; rows are removed after a day.</summary>
public class IssueOtpChallenge
{
    public int Id { get; set; }
    public string Phone { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public int Attempts { get; set; }
    public string? RequestIp { get; set; }
}

/// <summary>A captcha that was already answered (right or wrong): each one may be tried once.</summary>
public class IssueCaptchaUse
{
    public string Nonce { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
}
