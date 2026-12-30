namespace SPIC.Core.Entities;

/// <summary>An employee given a document type directly, in addition to the type's roles.</summary>
public class CmpDocumentTypeEmployee
{
    public int DocumentTypeId { get; set; }
    public string UserId { get; set; } = string.Empty;
}
