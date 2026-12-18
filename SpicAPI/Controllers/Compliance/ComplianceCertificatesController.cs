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
        private static readonly object InactiveTypeBody =
            new { message = "This document type is inactive, so the certificate cannot be submitted. Ask an administrator to switch the type back on." };

        private Task<CmpRights> RightsAsync() => _svc.RightsAsync(User);

        private IQueryable<ComplianceCertificate> VisibleRecords(ComplianceCaller caller, CmpRights rights) =>
            ComplianceDocumentTypeRoleAccess.ForRecords(_db, User, caller,
                _access.VisibleCertificates(caller, rights.EditRight));

        private Task<bool> CanAccessRecordAsync(int id, ComplianceCaller caller, CmpRights rights) =>
            VisibleRecords(caller, rights).AnyAsync(c => c.Id == id);

        /// <summary>
        /// The certificate if it exists and the caller may see it (no tracking, files + history loaded). Entry or
        /// Update counts as the creation-side right for visibility, the same as for editing.
        /// </summary>
        private async Task<ComplianceCertificate?> VisibleAsync(int id, ComplianceCaller caller, CmpRights rights)
        {
            var cert = await _svc.LoadFullAsync(id);
            return cert is not null && await CanAccessRecordAsync(id, caller, rights) ? cert : null;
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
            [FromQuery] int? page = 1, [FromQuery] int? pageSize = 10, [FromQuery] bool pending = false)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await RightsAsync();
            var q = VisibleRecords(caller, rights);

            if (typeId is > 0) q = q.Where(c => c.DocumentTypeId == typeId);
            if (stateId is > 0) q = q.Where(c => c.StateId == stateId);
            if (status is not null) q = q.Where(c => c.Status == status);
            if (currentOnly) q = q.Where(c => c.IsCurrent);
            if (mine) q = q.Where(c => c.CreatedByUserId == caller.UserId);
            // pending=true: waiting at any stage (the dashboards' "Pending approval" card opens this list).
            if (pending) q = q.Where(c => c.Status == ComplianceStatus.PendingState || c.Status == ComplianceStatus.PendingCentral
                                          || c.Status == ComplianceStatus.PendingGovernment);
            if (validity is not null) q = ComplianceCertificateService.FilterValidity(q, validity.Value, ComplianceCertificateService.Today());

            return Ok(await _svc.PageAsync(q, page, pageSize, caller, rights));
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
                error = ComplianceCertificateService.SubmitError(cert, type, settings, liveFiles: 0, directSubmission: !cert.IsRenewal);
                if (error is not null) return BadRequest(new { message = error });
            }

            ComplianceStage? first = null;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                if (!await ComplianceDocumentTypeRoleAccess.CanSelectAsync(_db, User, caller, type.Id))
                    return Forbid();
                _db.ComplianceCertificates.Add(cert);
                await _db.SaveChangesAsync();
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Created);
                if (submit) first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            if (submit) await _svc.NotifySubmittedAsync(cert, first, caller);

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
            if (current.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanEdit(caller, current, rights))
                return ComplianceWorkflow.CanEdit(current.Status)
                    ? Forbid()
                    : BadRequest(new { message = "Only a Draft or Rejected certificate can be edited." });

            if (dto.DocumentTypeId != current.DocumentTypeId && (current.Status != ComplianceStatus.Draft || current.IsRenewal))
                return BadRequest(new { message = "The document type can only be changed on a new Draft." });
            var type = await _svc.LoadTypeAsync(dto.DocumentTypeId);
            if (type is null) return BadRequest(new { message = "Document type not found." });
            if (dto.DocumentTypeId != current.DocumentTypeId && !type.IsActive)
                return BadRequest(new { message = "Choose an active document type." });
            // Edit & Resubmit: saving changes to a certificate of a type switched off later is allowed, submitting is not.
            if (dto.Submit && !type.IsActive) return BadRequest(InactiveTypeBody);

            ComplianceStage? first = null;
            ComplianceCertificate cert;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
                cert = locked;
                if (cert.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanEdit(caller, cert, rights))
                    return BadRequest(new { message = "This certificate changed and can no longer be edited." });

                // Check the locked row, not the potentially stale snapshot.
                if (type.Id != cert.DocumentTypeId)
                {
                    if (cert.Status != ComplianceStatus.Draft || cert.IsRenewal)
                        return Conflict(new { message = "The document type can only be changed on a new Draft." });
                    if (!await ComplianceDocumentTypeRoleAccess.CanSelectAsync(_db, User, caller, type.Id))
                        return Forbid();
                }
                cert.DocumentTypeId = type.Id;
                var error = await _svc.ApplyValuesAsync(cert, type, dto, caller);
                if (error is not null) return BadRequest(new { message = error });

                if (dto.Submit)
                {
                    var liveFiles = await _db.ComplianceCertificateFiles.CountAsync(f => f.CertificateId == id && !f.IsDeleted);
                    error = ComplianceCertificateService.SubmitError(cert, type, await _svc.LoadSettingsAsync(), liveFiles, directSubmission: !cert.IsRenewal);
                    if (error is not null) return BadRequest(new { message = error });
                }

                cert.UpdatedBy = caller.UserId;
                cert.UpdatedAt = DateTime.Now;
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Edited);
                if (dto.Submit) first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            if (dto.Submit) await _svc.NotifySubmittedAsync(cert, first, caller);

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
            if (current.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanSubmit(caller, current, rights))
                return ComplianceWorkflow.CanEdit(current.Status)
                    ? Forbid()
                    : BadRequest(new { message = "Only a Draft or Rejected certificate can be submitted." });

            var type = await _svc.LoadTypeAsync(current.DocumentTypeId);
            if (type is null) return BadRequest(new { message = "Document type not found." });
            if (!type.IsActive) return BadRequest(InactiveTypeBody);
            var settings = await _svc.LoadSettingsAsync();

            ComplianceStage? first;
            ComplianceCertificate cert;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
                cert = locked;
                if (cert.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanSubmit(caller, cert, rights))
                    return BadRequest(new { message = "This certificate has already been submitted." });

                var liveFiles = await _db.ComplianceCertificateFiles.CountAsync(f => f.CertificateId == id && !f.IsDeleted);
                var error = ComplianceCertificateService.SubmitError(cert, type, settings, liveFiles, directSubmission: !cert.IsRenewal);
                if (error is not null) return BadRequest(new { message = error });

                first = await _svc.ApplySubmitAsync(cert, type, caller);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            await _svc.NotifySubmittedAsync(cert, first, caller);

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
                if (cert is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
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
            return Conflict(new { message = "Use Compliance Renewal Tracking to record the receipt and upload the renewed document." });
        }

        // Direct renewal tracking: independent of the existing approval-based renewal route.
        private static bool DirectRenewalEligibleStatus(ComplianceStatus status) =>
            status is ComplianceStatus.PendingState or ComplianceStatus.PendingCentral
                or ComplianceStatus.PendingGovernment or ComplianceStatus.Approved
                 or ComplianceStatus.DirectPending or ComplianceStatus.DirectInProcess;

        private static bool DirectRenewalDue(ComplianceCertificate c) =>
            DirectRenewalEligibleStatus(c.Status) && c.IsCurrent &&
            ComplianceWorkflow.DaysLeft(c.DateOfExpiry, ComplianceCertificateService.Today()) is int days &&
            days <= (c.ReminderDays ?? 0);

        private bool CanDirectRenew(ComplianceCaller caller, CmpRights rights, ComplianceCertificate c) =>
            rights.Entry && _access.CanSee(caller, c, rights.EditRight) &&
            (caller.IsAdmin || c.StateId is null || ComplianceCertificateService.MyStates(caller).Count == 0 ||
             ComplianceCertificateService.MyStates(caller).Contains(c.StateId.Value));

        [HttpGet("renewal-tracking")]
        public async Task<IActionResult> DirectRenewalList()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await RightsAsync();
            var visible = VisibleRecords(caller, rights);
            var today = ComplianceCertificateService.Today();
            var due = visible.Where(c => c.IsCurrent && c.DateOfExpiry != null &&
                (c.Status == ComplianceStatus.PendingState || c.Status == ComplianceStatus.PendingCentral ||
                 c.Status == ComplianceStatus.PendingGovernment || c.Status == ComplianceStatus.Approved ||
                 c.Status == ComplianceStatus.DirectPending || c.Status == ComplianceStatus.DirectInProcess));
            var candidates = await due.Concat(visible.Where(c => !c.IsCurrent && c.DirectRenewalCompletedAt != null))
                .AsNoTracking().OrderBy(c => c.DateOfExpiry).ThenBy(c => c.Id).ToListAsync();
            var records = candidates.Where(c => c.DirectRenewalCompletedAt != null || c.DirectRenewalReceiptDate != null || DirectRenewalDue(c)).ToList();
            var names = await _svc.NamesAsync(records);
            // The existing batch helper only considers approved versions. Include pending originals too.
            var active = records.Where(c => c.IsCurrent && c.DirectRenewalCompletedAt == null).ToList();
            var groups = active.Select(c => c.CertificateGroupId).Distinct().ToList();
            var later = await _db.ComplianceCertificates.AsNoTracking()
                .Where(c => groups.Contains(c.CertificateGroupId) && c.Status != ComplianceStatus.Approved)
                .Select(c => new { c.CertificateGroupId, c.VersionNo }).ToListAsync();
            var open = active.Where(c => later.Any(n => n.CertificateGroupId == c.CertificateGroupId && n.VersionNo > c.VersionNo))
                .Select(c => c.Id).ToHashSet();
            var oldIds = records.Where(c => c.DirectRenewalCompletedAt != null).Select(c => c.Id).ToList();
            var renewed = await visible.AsNoTracking().Include(c => c.Files)
                .Where(c => c.PreviousVersionId.HasValue && oldIds.Contains(c.PreviousVersionId.Value) && c.Status == ComplianceStatus.Approved)
                .ToListAsync();
            return Ok(records.Select(c =>
            {
                var next = renewed.FirstOrDefault(n => n.Id == c.DirectRenewalNewCertificateId);
                var completed = c.DirectRenewalCompletedAt != null;
                return new
                {
                    CertificateId = c.Id,
                    DocumentTypeId = c.DocumentTypeId,
                    StateId = c.StateId,
                    EntityName = c.EntityName,
                    CreatedByName = c.CreatedByName ?? names.Users.GetValueOrDefault(c.CreatedByUserId),
                    DateOfIssue = c.DateOfIssue,
                    CompletedAt = c.DirectRenewalCompletedAt,
                    DocumentTypeName = ComplianceCertificateService.NameOf(names.Types, c.DocumentTypeId) ?? "",
                    StateName = ComplianceCertificateService.NameOf(names.States, c.StateId) ?? "",
                    ExpiryDate = c.DateOfExpiry,
                    ReminderDays = c.ReminderDays ?? 0,
                    ReminderDate = c.DateOfExpiry?.AddDays(-(c.ReminderDays ?? 0)),
                    DaysLeft = ComplianceWorkflow.DaysLeft(c.DateOfExpiry, today),
                    Status = completed ? "Approved" : c.DirectRenewalReceiptDate != null ? "In Process" : "Pending",
                    CanUpdate = !completed && c.IsCurrent && CanDirectRenew(caller, rights, c) && !open.Contains(c.Id),
                    ReceiptAmount = c.DirectRenewalReceiptAmount,
                    ReceiptDate = c.DirectRenewalReceiptDate,
                    Remarks = c.DirectRenewalRemarks,
                    NewStartDate = next?.DateOfIssue,
                    NewExpiryDate = next?.DateOfExpiry,
                    NewFileName = next?.Files.FirstOrDefault(f => !f.IsDeleted)?.FileName,
                    NewCertificateId = next?.Id
                };
            }).ToList());
        }

        [HttpPost("renewal-tracking/{id:int}/receipt")]
        public async Task<IActionResult> SaveDirectRenewalReceipt(int id, [FromBody] CmpDirectRenewalReceiptDto dto)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            var caller = await _access.CallerAsync(User);
            var snapshot = await VisibleAsync(id, caller, rights);
            if (snapshot is null) return NotFound(NotFoundBody);
            if (!CanDirectRenew(caller, rights, snapshot)) return Forbid();
            if (dto.ReceiptAmount is null || dto.ReceiptAmount < 0 || dto.ReceiptAmount > 9999999999999999.99m ||
                decimal.Round(dto.ReceiptAmount.Value, 2) != dto.ReceiptAmount.Value || dto.ReceiptDate is null ||
                DateOnly.FromDateTime(dto.ReceiptDate.Value) > ComplianceCertificateService.Today() || dto.Remarks?.Length > 1000)
                return BadRequest(new { message = "Enter a valid receipt amount, date (not future) and remarks (up to 1000 characters)." });
            await using var tx = await _db.Database.BeginTransactionAsync();
            var old = await _svc.LockAsync(id);
            if (old is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
            if (!CanDirectRenew(caller, rights, old)) return Forbid();
            if (!DirectRenewalDue(old) || old.DirectRenewalReceiptDate != null || old.DirectRenewalCompletedAt != null ||
                await _svc.HasOpenRenewalAsync(old))
                return Conflict(new { message = "Renewal is not due or is already started. Refresh the list." });
            var type = await _svc.LoadTypeAsync(old.DocumentTypeId);
            if (type is null || !type.IsActive) return BadRequest(InactiveTypeBody);
            if (old.Status == ComplianceStatus.DirectPending) old.Status = ComplianceStatus.DirectInProcess;
            old.DirectRenewalReceiptAmount = dto.ReceiptAmount;
            old.DirectRenewalReceiptDate = DateTime.SpecifyKind(dto.ReceiptDate.Value.Date, DateTimeKind.Unspecified);
            old.DirectRenewalRemarks = dto.Remarks?.Trim();
            old.UpdatedBy = caller.UserId;
            old.UpdatedAt = DateTime.Now;
            _svc.AddHistory(old, caller, ComplianceHistoryAction.RenewalStarted, null, "Direct renewal receipt recorded; In Progress.");
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new { status = "In Process" });
        }

        [HttpPost("renewal-tracking/{id:int}/complete")]
        [RequestSizeLimit(12L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024)]
        public async Task<IActionResult> CompleteDirectRenewal(int id, [FromForm] DateTime? startDate,
            [FromForm] DateTime? expiryDate, [FromForm] IFormFile? file)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rights = await RightsAsync();
            if (!rights.Entry) return Forbid();
            var caller = await _access.CallerAsync(User);
            var snapshot = await VisibleAsync(id, caller, rights);
            if (snapshot is null) return NotFound(NotFoundBody);
            if (!CanDirectRenew(caller, rights, snapshot)) return Forbid();
            if (startDate is null || expiryDate is null || expiryDate.Value.Date <= startDate.Value.Date ||
                expiryDate.Value.Date <= snapshot.DateOfExpiry?.Date || file is null)
                return BadRequest(new { message = "Upload a new file and enter valid dates. New expiry must extend the previous expiry." });
            var fileError = ComplianceCertificateService.FileError(file) ?? await ComplianceCertificateService.ContentErrorAsync(file);
            if (fileError is not null) return BadRequest(new { message = fileError });
            ComplianceCertificate renewal;
            string? storedPath = null;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var old = await _svc.LockAsync(id);
                if (old is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
                if (!CanDirectRenew(caller, rights, old)) return Forbid();
                if (!DirectRenewalEligibleStatus(old.Status) || !old.IsCurrent || old.DirectRenewalReceiptDate is null ||
                    old.DirectRenewalCompletedAt != null || expiryDate.Value.Date <= old.DateOfExpiry?.Date || await _svc.HasOpenRenewalAsync(old))
                    return Conflict(new { message = "Receipt is missing or certificate has changed. Refresh the list." });
                var type = await _svc.LoadTypeAsync(old.DocumentTypeId);
                if (type is null || !type.IsActive) return BadRequest(InactiveTypeBody);
                var nextVersion = await _db.ComplianceCertificates.Where(x => x.CertificateGroupId == old.CertificateGroupId)
                    .MaxAsync(x => x.VersionNo) + 1;
                renewal = new ComplianceCertificate
                {
                    CertificateGroupId = old.CertificateGroupId,
                    VersionNo = nextVersion,
                    PreviousVersionId = old.Id,
                    IsRenewal = true,
                    IsCurrent = false,
                    DocumentTypeId = old.DocumentTypeId,
                    StateId = old.StateId,
                    RegionId = old.RegionId,
                    HeadquarterId = old.HeadquarterId,
                    EntityDealerId = old.EntityDealerId,
                    EntityName = old.EntityName,
                    EntityCode = old.EntityCode,
                    SpecialtyId = old.SpecialtyId,
                    ReminderDays = old.ReminderDays,
                    Remarks = old.Remarks,
                    DateOfIssue = DateTime.SpecifyKind(startDate.Value.Date, DateTimeKind.Unspecified),
                    DateOfExpiry = DateTime.SpecifyKind(expiryDate.Value.Date, DateTimeKind.Unspecified),
                    Status = ComplianceStatus.Approved,
                    ReqState = false,
                    ReqCentral = false,
                    ReqGovernment = false,
                    CreatedByUserId = caller.UserId,
                    CreatedByName = caller.Name,
                    CreatedBy = caller.UserId,
                    CreatedAt = DateTime.Now
                };
                try
                {
                    _db.ComplianceCertificates.Add(renewal);
                    await _db.SaveChangesAsync();
                    var safe = ComplianceCertificateService.StoredFileName(file.FileName);
                    var folder = Path.Combine(_svc.FilesRoot(), renewal.Id.ToString());
                    Directory.CreateDirectory(folder);
                    storedPath = $"Compliance/{renewal.Id}/{safe}";
                    await using (var stream = System.IO.File.Create(Path.Combine(folder, safe))) await file.CopyToAsync(stream);
                    _db.ComplianceCertificateFiles.Add(new ComplianceCertificateFile
                    {
                        CertificateId = renewal.Id,
                        FileName = DisplayName(file.FileName),
                        StoredPath = storedPath,
                        ContentType = ComplianceCertificateService.ContentTypeFor(safe),
                        SizeBytes = file.Length,
                        UploadedByUserId = caller.UserId,
                        UploadedAt = DateTime.Now
                    });
                    _svc.AddHistory(renewal, caller, ComplianceHistoryAction.Created, null, $"Direct renewal of version {old.VersionNo}.");
                    _svc.AddHistory(renewal, caller, ComplianceHistoryAction.FileAdded, null, DisplayName(file.FileName));
                    _svc.AddHistory(renewal, caller, ComplianceHistoryAction.Completed, null, "Direct renewal completed without approval.");
                    _svc.AddHistory(old, caller, ComplianceHistoryAction.Edited, null, $"Direct renewal completed as version {nextVersion}.");
                    old.DirectRenewalCompletedAt = DateTime.Now;
                    old.DirectRenewalNewCertificateId = renewal.Id;
                    old.UpdatedBy = caller.UserId; old.UpdatedAt = DateTime.Now;
                    // Clear old current flag before promoting the new version (also supports a unique current index).
                    old.IsCurrent = false;
                    if (old.Status is ComplianceStatus.DirectPending or ComplianceStatus.DirectInProcess)
                        old.Status = ComplianceStatus.Approved; // Historical direct cycle closed; new version is current.
                    // A pending original must not remain actionable in the legacy approval queue.
                    // Use the existing terminal Rejected status, with an explicit supersession reason.
                    if (ComplianceWorkflow.StageOf(old.Status) is ComplianceStage pendingStage)
                    {
                        old.Status = ComplianceStatus.Rejected;
                        old.RejectedStage = null; // Supersession is not a stage rejection.
                        old.RejectionReason = $"Superseded by direct renewal version {nextVersion}; pending approval closed without a rejection decision.";
                        _svc.AddHistory(old, caller, ComplianceHistoryAction.Edited, pendingStage, old.RejectionReason);
                    }
                    await _db.SaveChangesAsync();
                    renewal.IsCurrent = true;
                    await _db.SaveChangesAsync();
                    await tx.CommitAsync();
                }
                catch
                {
                    if (storedPath is not null) _svc.DeleteFromDisk(storedPath);
                    throw;
                }
            }
            await _svc.NotifyAsync(renewal, ComplianceNotificationType.Completed, null, caller);
            return Ok(new { status = "Approved", id = renewal.Id });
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
            if (snapshot.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanChangeFiles(caller, snapshot, rights)) return Forbid();

            if (files is null || files.Count == 0) return BadRequest(new { message = "No file uploaded." });
            foreach (var f in files)
            {
                var error = ComplianceCertificateService.FileError(f) ?? await ComplianceCertificateService.ContentErrorAsync(f);
                if (error is not null) return BadRequest(new { message = error });
            }

            var rows = new List<ComplianceCertificateFile>();
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                // Re-check under the row lock, so a racing submit / approve cannot let a stale file change through.
                var cert = await _svc.LockAsync(id);
                if (cert is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
                if (cert.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanChangeFiles(caller, cert, rights)) return BadRequest(FilesChangedBody);

                var stage = ComplianceWorkflow.StageOf(cert.Status);
                var folder = Path.Combine(_svc.FilesRoot(), id.ToString());
                Directory.CreateDirectory(folder);
                try
                {
                    foreach (var f in files)
                    {
                        var safe = ComplianceCertificateService.StoredFileName(f.FileName);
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
            if (snapshot.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanChangeFiles(caller, snapshot, rights)) return Forbid();

            string? hardDeletedPath = null;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var cert = await _svc.LockAsync(id);
                if (cert is null || !await CanAccessRecordAsync(id, caller, rights)) return NotFound(NotFoundBody);
                if (cert.DirectRenewalCompletedAt != null || !ComplianceCertificateService.CanChangeFiles(caller, cert, rights)) return BadRequest(FilesChangedBody);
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
            if (cert is null || !await CanAccessRecordAsync(cert.Id, caller, await RightsAsync())) return NotFound(FileNotFoundBody);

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
