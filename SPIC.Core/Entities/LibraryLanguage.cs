namespace SPIC.Core.Entities;

/// <summary>
/// Digital Library language master (V47): the languages a brochure PDF can be uploaded in.
/// Seeded with English (default), Hindi, Tamil, Telugu, Malayalam, Kannada, Marathi and Bengali;
/// managers add more from the brochure form ("+ Add language"). Code is stored lower case and is
/// unique; names are unique ignoring case (checked by the API).
/// </summary>
public class LibraryLanguage
{
    public int Id { get; set; }

    /// <summary>Short code such as "en" or "ta" (2-10 chars, a-z 0-9 -), lower case.</summary>
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>The library-wide default language (English). Exactly one row.</summary>
    public bool IsDefault { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// One language version of a brochure PDF (V47). At most one row per (content, language).
/// The brochure's default version is mirrored into LibraryContent.DocumentPath / DocumentName /
/// DocumentSize, so screens and app versions that only know the single PDF keep working.
/// </summary>
public class LibraryContentDocument
{
    public int Id { get; set; }

    public int ContentId { get; set; }
    public LibraryContent? Content { get; set; }

    public int LanguageId { get; set; }
    public LibraryLanguage? Language { get; set; }

    /// <summary>Relative path under Uploads, e.g. Library/12/doc_ta_20261217101500123.pdf.</summary>
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }

    /// <summary>The version visitors get when theirs is not uploaded. Exactly one per brochure.</summary>
    public bool IsDefault { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}
