using SPIC.Core.Entities;

namespace SPIC.Core.IssueTracker;

/// <summary>Every Issue Tracker rule that needs no database, so the harness can pin it.</summary>
public static class IssueRules
{
    public const int MaxModuleLength = 100;
    public const int MaxDescriptionLength = 2000;
    public const int MaxNameLength = 100;
    public const int MaxRemarkLength = 1000;
    public const int MaxImages = 3;
    public const long MaxImageBytes = 2 * 1024 * 1024;
    /// <summary>Whole multipart request: the images plus the text fields.</summary>
    public const long MaxRequestBytes = MaxImages * MaxImageBytes + 256 * 1024;

    public static string ReferenceNo(int id) => "ISS-" + id.ToString("D6");

    public static string StatusLabel(IssueStatus status) => status switch
    {
        IssueStatus.InProgress => "In progress",
        IssueStatus.Completed => "Completed",
        _ => "Open"
    };

    /// <summary>May the user open the tracker and raise issues while signed in?</summary>
    public static bool CanRaise(AppRole? role, string? designationRoleAccess) =>
        role is AppRole.Admin or AppRole.SuperAdmin
        || (role is not null and not AppRole.Farmer
            && RoleAccessPermissions.HasPage(designationRoleAccess, PagePermission.IssueTracker));

    /// <summary>Who sees every issue and changes its status.</summary>
    public static bool CanManage(AppRole? role) => role == AppRole.SuperAdmin;

    public static string? FieldsError(string? module, string? description)
    {
        if (string.IsNullOrWhiteSpace(module)) return "Please enter the module name.";
        if (module.Trim().Length > MaxModuleLength) return $"The module name can be at most {MaxModuleLength} characters.";
        if (string.IsNullOrWhiteSpace(description)) return "Please describe the issue.";
        if (description.Trim().ReplaceLineEndings("\n").Length > MaxDescriptionLength)
            return $"The description can be at most {MaxDescriptionLength} characters.";
        return null;
    }

    public static string? NameError(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Please enter your name.";
        return name.Trim().Length > MaxNameLength ? $"The name can be at most {MaxNameLength} characters." : null;
    }

    /// <summary>
    /// The extension and content type the file's OWN first bytes prove (PNG, JPEG or WebP), else null.
    /// The client's file name and content type are not trusted.
    /// </summary>
    public static (string Extension, string ContentType)? ImageType(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return (".png", "image/png");
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return (".jpg", "image/jpeg");
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
            return (".webp", "image/webp");
        return null;
    }
}
