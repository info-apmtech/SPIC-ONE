namespace SPIC.Core.DTOs;

// My Receipts - Upload Receipt Copies: per-receipt-number upload status inside one allocation's range.

public sealed class PsReceiptUploadStatusDto
{
    public int ReceiptNo { get; set; }
    public bool Uploaded { get; set; }
    public int? FileId { get; set; }
    public string? FileName { get; set; }
    public string? Path { get; set; }
    public DateTime? UploadedAt { get; set; }
    public string? UploadedByName { get; set; }
}
