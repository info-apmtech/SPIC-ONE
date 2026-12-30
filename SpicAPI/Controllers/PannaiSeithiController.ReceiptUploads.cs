using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // My Receipts - Upload Receipt Copies: one scanned/photographed copy per receipt number inside a
    // field allocation's range, stored as a PannaiFile (Kind.ReceiptCopy, AllocationId + ReceiptNo set,
    // SubmissionId null) - reuses the same storage/view plumbing as submission proofs.
    public partial class PannaiSeithiController
    {
        private async Task<PannaiAllocation?> ViewableAllocationAsync(int id) =>
            await (await ScopedAllocationsAsync()).FirstOrDefaultAsync(a => a.Id == id);

        [HttpGet("allocations/{id:int}/receipt-uploads")]
        public async Task<IActionResult> ReceiptUploads(int id)
        {
            var alloc = await ViewableAllocationAsync(id);
            if (alloc is null) return Missing("Allocation");

            var files = await _db.PannaiFiles.AsNoTracking()
                .Where(f => f.AllocationId == id && f.Kind == PannaiFileKind.ReceiptCopy)
                .ToDictionaryAsync(f => f.ReceiptNo!.Value);

            var rows = Enumerable.Range(alloc.ReceiptFrom, alloc.ReceiptTo - alloc.ReceiptFrom + 1)
                .Select(n => files.TryGetValue(n, out var f)
                    ? new PsReceiptUploadStatusDto { ReceiptNo = n, Uploaded = true, FileId = f.Id, FileName = f.FileName, Path = f.Path, UploadedAt = f.UploadedAt, UploadedByName = f.UploadedByName }
                    : new PsReceiptUploadStatusDto { ReceiptNo = n, Uploaded = false })
                .ToList();
            return Ok(rows);
        }

        [HttpPost("allocations/{id:int}/receipt-uploads/{receiptNo:int}")]
        [RequestSizeLimit(15L * 1024 * 1024)]
        public async Task<IActionResult> UploadReceiptCopy(int id, int receiptNo, [FromForm] IFormFile file)
        {
            var alloc = await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id);
            if (alloc is null) return Missing("Allocation");
            // Only the owning field employee may upload their own receipt copies - not a supervisor
            // viewing on their behalf (no evidence elsewhere in this module of on-behalf-of uploads).
            if (alloc.ToUserId != Uid()) return Forbid();
            if (receiptNo < alloc.ReceiptFrom || receiptNo > alloc.ReceiptTo)
                return Bad($"Receipt {receiptNo} is outside this allocation's range {alloc.ReceiptFrom} - {alloc.ReceiptTo}.");
            if (file is null || file.Length == 0) return Bad("No file uploaded.");
            if (file.Length > MaxFileBytes) return Bad($"\"{file.FileName}\" must be under 10 MB.");
            if (!AllowedExt.Contains(Path.GetExtension(file.FileName).ToLowerInvariant())) return Bad("Only PDF, JPG, PNG and WEBP files are allowed.");
            if (!await HasAllowedSignatureAsync(file)) return Bad($"\"{file.FileName}\" is not a valid PDF, JPG, PNG or WEBP file.");

            var folder = Path.Combine(UploadsRoot(), "PannaiSeithi", "alloc-" + id);
            Directory.CreateDirectory(folder);
            var safe = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{SafeName(file.FileName)}";
            await using (var stream = System.IO.File.Create(Path.Combine(folder, safe)))
                await file.CopyToAsync(stream);
            var relPath = $"PannaiSeithi/alloc-{id}/{safe}";

            var existing = await _db.PannaiFiles.FirstOrDefaultAsync(f => f.AllocationId == id && f.ReceiptNo == receiptNo && f.Kind == PannaiFileKind.ReceiptCopy);
            if (existing is not null)
            {
                var oldFull = Path.GetFullPath(Path.Combine(UploadsRoot(), existing.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (System.IO.File.Exists(oldFull)) System.IO.File.Delete(oldFull);
                _db.PannaiFiles.Remove(existing);
            }

            var row = new PannaiFile
            {
                AllocationId = id, ReceiptNo = receiptNo, Kind = PannaiFileKind.ReceiptCopy,
                FileName = Path.GetFileName(file.FileName), Path = relPath, SizeBytes = file.Length,
                UploadedByName = await MyNameAsync()
            };
            _db.PannaiFiles.Add(row);
            await _db.SaveChangesAsync();

            return Ok(new PsReceiptUploadStatusDto
            {
                ReceiptNo = receiptNo, Uploaded = true, FileId = row.Id, FileName = row.FileName,
                Path = row.Path, UploadedAt = row.UploadedAt, UploadedByName = row.UploadedByName
            });
        }
    }
}
