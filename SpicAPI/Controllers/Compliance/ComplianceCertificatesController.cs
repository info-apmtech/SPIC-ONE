using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Services.Compliance;

namespace SpicAPI.Controllers.Compliance
{
    /// <summary>
    /// Compliance certificates: list, details, create / edit / submit / delete drafts, renew, and files.
    /// 403 = not allowed, 404 = not visible or missing, 400 { message } = a rule was broken.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/Compliance/certificates")]
    public class ComplianceCertificatesController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ComplianceAccess _access;
        private readonly ComplianceCertificateService _svc;

        public ComplianceCertificatesController(AppDbContext db, ComplianceAccess access, ComplianceCertificateService svc)
        {
            _db = db;
            _access = access;
            _svc = svc;
        }

        private static readonly object NotFoundBody = new { message = "Certificate not found." };

        private Task<CmpRights> RightsAsync() => _svc.RightsAsync(User);

        /// <summary>
        /// The certificate if it exists and the caller may see it (no tracking, files + history loaded). Entry or
        /// Update counts as the creation-side right for visibility, the same as for editing.
        /// </summary>
        private async Task<ComplianceCertificate?> VisibleAsync(int id, ComplianceCaller caller, CmpRights rights)
        {
            var cert = await _svc.LoadFullAsync(id);
            return cert is not null && _access.CanSee(caller, cert, rights.EditRight) ? cert : null;
        }

        private async Task<IActionResult> DetailAsync(int id, ComplianceCaller caller, CmpRights rights)
        {
            var cert = await _svc.LoadFullAsync(id);
            return cert is null ? NotFound(NotFoundBody) : Ok(await _svc.ToDetailAsync(cert, caller, rights));
        }

        // ---------------------------------------------------------------- list + details

        [HttpGet]
        public async Task<IActionResult> List([FromQuery] int? typeId, [FromQuery] int? stateId, [FromQuery] ComplianceStatus? status,
            [FromQuery] ComplianceValidity? validity, [FromQuery] bool currentOnly = false, [FromQuery] bool mine = false,
            [FromQuery] int? page = 1, [FromQuery] int? pageSize = 10)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var q = _access.VisibleCertificates(caller, (await RightsAsync()).EditRight);

            if (typeId is > 0) q = q.Where(c => c.DocumentTypeId == typeId);
            if (stateId is > 0) q = q.Where(c => c.StateId == stateId);
            if (status is not null) q = q.Where(c => c.Status == status);
            if (currentOnly) q = q.Where(c => c.IsCurrent);
            if (mine) q = q.Where(c => c.CreatedByUserId == caller.UserId);
            if (validity is not null) q = FilterValidity(q, validity.Value, ComplianceCertificateService.Today());

            return Ok(await _svc.PageAsync(q, page, pageSize));
        }

        /// <summary>SQL form of ComplianceWorkflow.ValidityOf (dates are stored at midnight).</summary>
        private static IQueryable<ComplianceCertificate> FilterValidity(IQueryable<ComplianceCertificate> q, ComplianceValidity v, DateOnly today)
        {
            var todayStart = today.ToDateTime(TimeOnly.MinValue);
            var tomorrow = todayStart.AddDays(1);
            var rated = q.Where(c => c.Status == ComplianceStatus.Approved && c.IsCurrent && c.DateOfExpiry != null);
            return v switch
            {
                ComplianceValidity.Expired => rated.Where(c => c.DateOfExpiry < todayStart),
                ComplianceValidity.ExpiringSoon => rated.Where(c => c.DateOfExpiry >= todayStart
                                                                   && c.DateOfExpiry < tomorrow.AddDays(c.ReminderDays ?? 0)),
                ComplianceValidity.Valid => rated.Where(c => c.DateOfExpiry >= tomorrow.AddDays(c.ReminderDays ?? 0)),
                _ => q.Where(c => !(c.Status == ComplianceStatus.Approved && c.IsCurrent && c.DateOfExpiry != null))
            };
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await RightsAsync();
            var cert = await VisibleAsync(id, caller, rights);
            if (cert is null) return NotFound(NotFoundBody);
            return Ok(await _svc.ToDetailAsync(cert, caller, rights));
        }

        // ---------------------------------------------------------------- create / edit / submit / delete

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CmpCertificateSaveDto dto)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            if (dto is null) return BadRequest(new { message = "Request body is required." });

            var type = await _svc.LoadTypeAsync(dto.DocumentTypeId);
            if (type is null || !type.IsActive) return BadRequest(new { message = "Choose an active document type." });

            var caller = await _access.CallerAsync(User);
            var cert = new ComplianceCertificate
            {
                CertificateGroupId = Guid.NewGuid(),
                VersionNo = 1,
                IsCurrent = true,
                DocumentTypeId = type.Id,
                Status = ComplianceStatus.Draft,
                CreatedByUserId = caller.UserId,
                CreatedByName = caller.Name,
                CreatedBy = caller.UserId,
                CreatedAt = DateTime.Now
            };
            var error = await _svc.ApplyValuesAsync(cert, type, dto, caller);
            if (error is not null) return BadRequest(new { message = error });

            // A type that needs a file cannot be submitted before the file is uploaded: it stays a Draft.
            var submit = dto.Submit && !ComplianceCertificateService.UploadRequired(type);
            var settings = submit ? await _svc.LoadSettingsAsync() : null;
            if (submit)
            {
                error = ComplianceCertificateService.SubmitError(cert, type, settings, liveFiles: 0);
                if (error is not null) return BadRequest(new { message = error });
            }

            ComplianceStage? first = null;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                _db.ComplianceCertificates.Add(cert);
                await _db.SaveChangesAsync();
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Created);
                if (submit) first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            if (submit) await _svc.NotifySubmittedAsync(cert, first, caller.Name);

            return await DetailAsync(cert.Id, caller, rights);
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] CmpCertificateSaveDto dto)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.EditRight) return Forbid();
            if (dto is null) return BadRequest(new { message = "Request body is required." });
            if (dto.Submit && !rights.Entry) return Forbid(); // submitting needs Entry on top of the edit right

            var caller = await _access.CallerAsync(User);
            var current = await VisibleAsync(id, caller, rights);
            if (current is null) return NotFound(NotFoundBody);
            if (!ComplianceCertificateService.CanEdit(caller, current, rights))
                return ComplianceWorkflow.CanEdit(current.Status)
                    ? Forbid()
                    : BadRequest(new { message = "Only a Draft or Rejected certificate can be edited." });

            if (dto.DocumentTypeId != current.DocumentTypeId && (current.Status != ComplianceStatus.Draft || current.IsRenewal))
                return BadRequest(new { message = "The document type can only be changed on a new Draft." });
            var type = await _svc.LoadTypeAsync(dto.DocumentTypeId);
            if (type is null) return BadRequest(new { message = "Document type not found." });
            if (dto.DocumentTypeId != current.DocumentTypeId && !type.IsActive)
                return BadRequest(new { message = "Choose an active document type." });

            ComplianceStage? first = null;
            ComplianceCertificate cert;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null) return NotFound(NotFoundBody);
                cert = locked;
                if (!ComplianceCertificateService.CanEdit(caller, cert, rights))
                    return BadRequest(new { message = "This certificate changed and can no longer be edited." });

                cert.DocumentTypeId = type.Id;
                var error = await _svc.ApplyValuesAsync(cert, type, dto, caller);
                if (error is not null) return BadRequest(new { message = error });

                if (dto.Submit)
                {
                    var liveFiles = await _db.ComplianceCertificateFiles.CountAsync(f => f.CertificateId == id && !f.IsDeleted);
                    error = ComplianceCertificateService.SubmitError(cert, type, await _svc.LoadSettingsAsync(), liveFiles);
                    if (error is not null) return BadRequest(new { message = error });
                }

                cert.UpdatedBy = caller.UserId;
                cert.UpdatedAt = DateTime.Now;
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Edited);
                if (dto.Submit) first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            if (dto.Submit) await _svc.NotifySubmittedAsync(cert, first, caller.Name);

            return await DetailAsync(id, caller, rights);
        }

        [HttpPost("{id:int}/submit")]
        public async Task<IActionResult> Submit(int id)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            var caller = await _access.CallerAsync(User);
            var current = await VisibleAsync(id, caller, rights);
            if (current is null) return NotFound(NotFoundBody);
            if (!ComplianceCertificateService.CanSubmit(caller, current, rights))
                return ComplianceWorkflow.CanEdit(current.Status)
                    ? Forbid()
                    : BadRequest(new { message = "Only a Draft or Rejected certificate can be submitted." });

            var type = await _svc.LoadTypeAsync(current.DocumentTypeId);
            if (type is null) return BadRequest(new { message = "Document type not found." });
            var settings = await _svc.LoadSettingsAsync();

            ComplianceStage? first;
            ComplianceCertificate cert;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null) return NotFound(NotFoundBody);
                cert = locked;
                if (!ComplianceCertificateService.CanSubmit(caller, cert, rights))
                    return BadRequest(new { message = "This certificate has already been submitted." });

                var liveFiles = await _db.ComplianceCertificateFiles.CountAsync(f => f.CertificateId == id && !f.IsDeleted);
                var error = ComplianceCertificateService.SubmitError(cert, type, settings, liveFiles);
                if (error is not null) return BadRequest(new { message = error });

                first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            await _svc.NotifySubmittedAsync(cert, first, caller.Name);

            return await DetailAsync(id, caller, rights);
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            var caller = await _access.CallerAsync(User);
            var current = await VisibleAsync(id, caller, rights);
            if (current is null) return NotFound(NotFoundBody);
            if (current.Status != ComplianceStatus.Draft)
                return BadRequest(new { message = "Only a Draft can be deleted." });
            if (!ComplianceCertificateService.CanDelete(caller, current, rights)) return Forbid();

            List<string> paths;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var cert = await _svc.LockAsync(id);
                if (cert is null) return NotFound(NotFoundBody);
                if (!ComplianceCertificateService.CanDelete(caller, cert, rights))
                    return BadRequest(new { message = "Only a Draft can be deleted." });
                var files = await _db.ComplianceCertificateFiles.Where(f => f.CertificateId == id).ToListAsync();
                paths = files.Select(f => f.StoredPath).ToList();
                _db.ComplianceCertificates.Remove(cert); // files + history cascade
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            foreach (var p in paths) _svc.DeleteFromDisk(p);
            _svc.DeleteFolderIfEmpty(id);
            return Ok(new { message = "Draft deleted." });
        }

        // ---------------------------------------------------------------- renew

        [HttpPost("{id:int}/renew")]
        public async Task<IActionResult> Renew(int id)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            var caller = await _access.CallerAsync(User);
            var current = await VisibleAsync(id, caller, rights);
            if (current is null) return NotFound(NotFoundBody);
            var type = await _svc.LoadTypeAsync(current.DocumentTypeId);
            if (type is null || !type.IsActive)
                return BadRequest(new { message = "This document type is inactive, so the certificate cannot be renewed." });

            ComplianceCertificate renewal;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                // Locking the version being renewed makes a second, concurrent renewal wait and then see the first.
                var old = await _svc.LockAsync(id);
                if (old is null) return NotFound(NotFoundBody);
                if (!ComplianceWorkflow.CanRenew(old.Status, old.IsCurrent, await _svc.HasOpenRenewalAsync(old)))
                    return BadRequest(new
                    {
                        message = old.Status == ComplianceStatus.Approved && old.IsCurrent
                            ? "A renewal of this certificate is already in progress."
                            : "Only the current, approved version of a certificate can be renewed."
                    });

                var nextVersion = await _db.ComplianceCertificates
                    .Where(x => x.CertificateGroupId == old.CertificateGroupId).MaxAsync(x => x.VersionNo) + 1;
                renewal = new ComplianceCertificate
                {
                    CertificateGroupId = old.CertificateGroupId,
                    VersionNo = nextVersion,
                    PreviousVersionId = old.Id,
                    IsRenewal = true,
                    IsCurrent = false, // the old version stays current until this one is fully approved
                    DocumentTypeId = old.DocumentTypeId,
                    StateId = old.StateId,
                    RegionId = old.RegionId,
                    HeadquarterId = old.HeadquarterId,
                    EntityDealerId = old.EntityDealerId,
                    EntityName = old.EntityName,
                    EntityCode = old.EntityCode,
                    SpecialtyId = old.SpecialtyId,
                    ReminderDays = old.ReminderDays,
                    Status = ComplianceStatus.Draft,
                    CreatedByUserId = caller.UserId,
                    CreatedByName = caller.Name,
                    CreatedBy = caller.UserId,
                    CreatedAt = DateTime.Now
                };
                _db.ComplianceCertificates.Add(renewal);
                await _db.SaveChangesAsync();
                _svc.AddHistory(renewal, caller, ComplianceHistoryAction.RenewalStarted, null, $"Renewal of version {old.VersionNo}.");
                _svc.AddHistory(old, caller, ComplianceHistoryAction.RenewalStarted, null, $"Version {nextVersion} started.");
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            return Ok(new CmpIdDto { Id = renewal.Id });
        }

        // ---------------------------------------------------------------- files

        private static readonly object FileNotFoundBody = new { message = "File not found." };
        private static readonly object FilesChangedBody = new { message = "This certificate changed; you can no longer change its files." };

        [HttpPost("{id:int}/files")]
        [RequestSizeLimit(60L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 60L * 1024 * 1024)]
        public async Task<IActionResult> Upload(int id, [FromForm] List<IFormFile> files)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await RightsAsync();
            var snapshot = await VisibleAsync(id, caller, rights);
            if (snapshot is null) return NotFound(NotFoundBody);
            if (!ComplianceCertificateService.CanChangeFiles(caller, snapshot, rights)) return Forbid();

            if (files is null || files.Count == 0) return BadRequest(new { message = "No file uploaded." });
            foreach (var f in files)
            {
                var error = ComplianceCertificateService.FileError(f);
                if (error is not null) return BadRequest(new { message = error });
            }

            var rows = new List<ComplianceCertificateFile>();
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                // Re-check under the row lock, so a racing submit / approve cannot let a stale file change through.
                var cert = await _svc.LockAsync(id);
                if (cert is null) return NotFound(NotFoundBody);
                if (!ComplianceCertificateService.CanChangeFiles(caller, cert, rights)) return BadRequest(FilesChangedBody);

                var stage = ComplianceWorkflow.StageOf(cert.Status);
                var folder = Path.Combine(_svc.UploadsRoot(), "Compliance", id.ToString());
                Directory.CreateDirectory(folder);
                try
                {
                    foreach (var f in files)
                    {
                        var safe = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}"[..26] + "_" + ComplianceCertificateService.SafeName(f.FileName);
                        var row = new ComplianceCertificateFile
                        {
                            CertificateId = id,
                            FileName = DisplayName(f.FileName),
                            StoredPath = $"Compliance/{id}/{safe}",
                            ContentType = ComplianceCertificateService.ContentTypeFor(safe),
                            SizeBytes = f.Length,
                            UploadedByUserId = caller.UserId,
                            UploadedAt = DateTime.Now
                        };
                        rows.Add(row);
                        await using (var stream = System.IO.File.Create(Path.Combine(folder, safe)))
                            await f.CopyToAsync(stream);
                        _db.ComplianceCertificateFiles.Add(row);
                        _svc.AddHistory(cert, caller, ComplianceHistoryAction.FileAdded, stage, row.FileName);
                    }
                    await _db.SaveChangesAsync();
                    await tx.CommitAsync();
                }
                catch
                {
                    foreach (var r in rows) _svc.DeleteFromDisk(r.StoredPath);
                    throw;
                }
            }

            var full = await _svc.LoadFullAsync(id);
            return Ok((await _svc.ToRowsAsync(new[] { full! }))[0].Files.Where(f => rows.Any(r => r.Id == f.Id)).ToList());
        }

        /// <summary>The original name for display (any folder part removed, at most 260 characters).</summary>
        private static string DisplayName(string fileName)
        {
            var name = (fileName ?? string.Empty).Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..];
            return name.Length > 260 ? name[^260..] : name;
        }

        [HttpDelete("{id:int}/files/{fileId:int}")]
        public async Task<IActionResult> DeleteFile(int id, int fileId)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await RightsAsync();
            var snapshot = await VisibleAsync(id, caller, rights);
            if (snapshot is null) return NotFound(NotFoundBody);
            if (!snapshot.Files.Any(f => f.Id == fileId && !f.IsDeleted)) return NotFound(FileNotFoundBody);
            if (!ComplianceCertificateService.CanChangeFiles(caller, snapshot, rights)) return Forbid();

            string? hardDeletedPath = null;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var cert = await _svc.LockAsync(id);
                if (cert is null) return NotFound(NotFoundBody);
                if (!ComplianceCertificateService.CanChangeFiles(caller, cert, rights)) return BadRequest(FilesChangedBody);
                var file = await _db.ComplianceCertificateFiles.FirstOrDefaultAsync(f => f.Id == fileId && f.CertificateId == id);
                if (file is null || file.IsDeleted) return NotFound(FileNotFoundBody);

                if (cert.Status == ComplianceStatus.Draft)
                {
                    // Never submitted: nothing to audit, so the file goes for good.
                    _db.ComplianceCertificateFiles.Remove(file);
                    _svc.AddHistory(cert, caller, ComplianceHistoryAction.FileRemoved, null, file.FileName);
                    hardDeletedPath = file.StoredPath;
                }
                else
                {
                    file.IsDeleted = true;
                    file.DeletedBy = caller.UserId;
                    file.DeletedAt = DateTime.Now;
                    _svc.AddHistory(cert, caller, ComplianceHistoryAction.FileRemoved, ComplianceWorkflow.StageOf(cert.Status), file.FileName);
                }
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            if (hardDeletedPath is not null) _svc.DeleteFromDisk(hardDeletedPath);
            return Ok(new { message = "File removed." });
        }

        private static readonly string[] InlineExt = { ".pdf", ".jpg", ".jpeg", ".png", ".webp" };

        /// <summary>
        /// Streams a file (also a removed one, which stays in the trail) when its certificate is visible. PDFs and
        /// images may open inline; anything else is always an attachment. Never content-sniffed.
        /// </summary>
        [HttpGet("files/{fileId:int}")]
        public async Task<IActionResult> DownloadFile(int fileId, [FromQuery] bool download = false)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var file = await _db.ComplianceCertificateFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId);
            if (file is null) return NotFound(FileNotFoundBody);
            var caller = await _access.CallerAsync(User);
            var cert = await _db.ComplianceCertificates.AsNoTracking().FirstOrDefaultAsync(c => c.Id == file.CertificateId);
            if (cert is null || !_access.CanSee(caller, cert, (await RightsAsync()).EditRight)) return NotFound(FileNotFoundBody);

            var full = _svc.ResolveStoredPath(file.StoredPath);
            if (full is null || !file.StoredPath.StartsWith($"Compliance/{cert.Id}/", StringComparison.Ordinal))
                return NotFound(FileNotFoundBody);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            var type = ComplianceCertificateService.ContentTypeFor(full);
            var inline = InlineExt.Contains(Path.GetExtension(full).ToLowerInvariant());
            return download || !inline ? PhysicalFile(full, type, file.FileName) : PhysicalFile(full, type);
        }
    }
}
