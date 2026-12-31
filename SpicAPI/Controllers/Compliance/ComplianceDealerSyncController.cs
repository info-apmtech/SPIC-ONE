using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;
using SpicAPI.Services.Compliance;

namespace SpicAPI.Controllers.Compliance
{
    /// <summary>
    /// Creates Compliance certificates from the fertilizer licences held on dealer registrations (the "Sync" button
    /// on Renewal Tracking). A dealer already having a certificate of the type is left alone, so Sync can be repeated;
    /// the only later change is attaching the licence file to a synced certificate that has none yet.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/Compliance/certificates/renewal-tracking")]
    public class ComplianceDealerSyncController : ControllerBase
    {
        private const string SyncComment = "Synced from dealer registration.";

        private readonly AppDbContext _db;
        private readonly ComplianceAccess _access;
        private readonly ComplianceCertificateService _svc;
        private readonly IWebHostEnvironment _env;

        public ComplianceDealerSyncController(AppDbContext db, ComplianceAccess access, ComplianceCertificateService svc,
            IWebHostEnvironment env)
        {
            _db = db;
            _access = access;
            _svc = svc;
            _env = env;
        }

        private sealed record Licence(string TypeName, int DealerId, string? Name, string? DealerCode, string? GreenStarCode,
            string? SpicCode, int StateId, string Number, DateTime Expiry, string? MfmsId, string? FilePath);

        [HttpPost("sync-dealers")]
        public async Task<IActionResult> SyncDealers()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            if (!(await _svc.RightsAsync(User)).Entry) return Forbid();
            var caller = await _access.CallerAsync(User);

            var typeNames = new[] { "Wholesale Fertilizer Details", "Retail Fertilizer Details" };
            var types = await _db.ComplianceDocumentTypes.AsNoTracking()
                .Where(t => t.IsActive && typeNames.Contains(t.Name)).ToListAsync();
            if (types.Count != typeNames.Length)
                return BadRequest(new { message = $"Active document types '{string.Join("' and '", typeNames)}' are required." });
            foreach (var type in types)
                if (!await ComplianceDocumentTypeRoleAccess.CanSelectAsync(_db, User, caller, type.Id))
                    return Forbid();

            var myStates = ComplianceCertificateService.MyStates(caller);
            var dealers = _db.DealerRegistrations.AsNoTracking().Where(d => d.Status == DealerStatus.Active);
            if (!caller.IsAdmin && myStates.Count > 0) dealers = dealers.Where(d => myStates.Contains(d.StateId));

            // The registration form stores an empty expiry as DateTime.MinValue; those are not licences to track.
            var floor = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var licences = (await dealers
                    .Where(d => d.WholeSaleFertilizerLicenseNumber != null && d.WholeSaleFertilizerLicenseNumber != ""
                                && d.WholesaleLicenseExpiryDate > floor)
                    .Select(d => new Licence(typeNames[0], d.Id, d.FirmName, d.DealerCode, d.GreenStarCode, d.SPICCode,
                        d.StateId, d.WholeSaleFertilizerLicenseNumber!, (DateTime)d.WholesaleLicenseExpiryDate,
                        d.WholesalemFMSCode, d.WholesaleLicenseFilePath))
                    .ToListAsync())
                .Concat(await dealers
                    .Where(d => d.RetailFertilizerLicenseNumber != null && d.RetailFertilizerLicenseNumber != ""
                                && d.RetailLicenseExpiryDate > floor)
                    .Select(d => new Licence(typeNames[1], d.Id, d.FirmName, d.DealerCode, d.GreenStarCode, d.SPICCode,
                        d.StateId, d.RetailFertilizerLicenseNumber!, (DateTime)d.RetailLicenseExpiryDate,
                        d.RetailmFMSCode, d.RetailLicenseFilePath))
                    .ToListAsync())
                .ToList();

            var stateIds = await _db.States.AsNoTracking().Select(s => s.Id).ToListAsync();
            var today = ComplianceCertificateService.Today().ToDateTime(TimeOnly.MinValue);
            int created = 0, skipped = 0, filesAdded = 0, filesMissing = 0;
            var copied = new List<string>();

            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                // Two people pressing Sync at once must not create the same certificate twice.
                await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(682041297114::bigint)");

                var typeIds = types.Select(t => t.Id).ToList();
                var existing = await _db.ComplianceCertificates.Include(c => c.Files)
                    .Where(c => typeIds.Contains(c.DocumentTypeId) && c.EntityDealerId != null)
                    .ToListAsync();
                var syncedIds = (await _db.ComplianceCertificateHistories.AsNoTracking()
                    .Where(h => h.Comments == SyncComment).Select(h => h.CertificateId).ToListAsync()).ToHashSet();

                foreach (var licence in licences)
                {
                    var type = types.Single(t => t.Name == licence.TypeName);
                    var source = DealerFile(licence.FilePath);
                    var current = existing.Where(c => c.DocumentTypeId == type.Id && c.EntityDealerId == licence.DealerId).ToList();
                    ComplianceCertificate cert;
                    if (current.Count > 0)
                    {
                        skipped++;
                        var noFile = current.FirstOrDefault(c => c.IsCurrent && syncedIds.Contains(c.Id) && c.Files.Count == 0);
                        if (noFile is null) continue;
                        if (source is null) { filesMissing++; continue; }
                        cert = noFile;
                    }
                    else
                    {
                        var spic = !string.IsNullOrWhiteSpace(licence.SpicCode);
                        var greenStar = !string.IsNullOrWhiteSpace(licence.GreenStarCode);
                        var code = !string.IsNullOrWhiteSpace(licence.DealerCode) ? licence.DealerCode : licence.GreenStarCode;
                        var remarks = $"License No: {licence.Number}" +
                                      (string.IsNullOrWhiteSpace(licence.MfmsId) ? "" : $"; mFMS ID: {licence.MfmsId}");
                        cert = new ComplianceCertificate
                        {
                            CertificateGroupId = Guid.NewGuid(),
                            VersionNo = 1,
                            IsCurrent = true,
                            DocumentTypeId = type.Id,
                            StateId = stateIds.Contains(licence.StateId) ? licence.StateId : null,
                            EntityDealerId = licence.DealerId,
                            EntityName = licence.Name is { Length: > 300 } ? licence.Name[..300] : licence.Name,
                            EntityCode = code,
                            EntityCompany = spic && greenStar ? ComplianceEntityCompany.Both
                                : spic ? ComplianceEntityCompany.Spic
                                : greenStar ? ComplianceEntityCompany.GreenStar : null,
                            DateOfIssue = today,
                            DateOfExpiry = IndiaDate(licence.Expiry),
                            ReminderDays = type.DefaultReminderDays,
                            Remarks = remarks.Length > 1000 ? remarks[..1000] : remarks,
                            // Same state a newly submitted certificate gets: tracked for renewal, no approval stage.
                            Status = ComplianceStatus.DirectPending,
                            SubmittedAt = DateTime.Now,
                            CreatedByUserId = caller.UserId,
                            CreatedByName = caller.Name,
                            CreatedBy = caller.UserId,
                            CreatedAt = DateTime.Now
                        };
                        _db.ComplianceCertificates.Add(cert);
                        await _db.SaveChangesAsync();
                        _svc.AddHistory(cert, caller, ComplianceHistoryAction.Created, null, SyncComment);
                        existing.Add(cert);
                        created++;
                        if (source is null) { filesMissing++; continue; }
                    }

                    var safe = ComplianceCertificateService.StoredFileName(Path.GetFileName(source));
                    var folder = Path.Combine(_svc.FilesRoot(), cert.Id.ToString());
                    Directory.CreateDirectory(folder);
                    var target = Path.Combine(folder, safe);
                    System.IO.File.Copy(source, target);
                    var storedPath = $"Compliance/{cert.Id}/{safe}";
                    copied.Add(storedPath);
                    _db.ComplianceCertificateFiles.Add(new ComplianceCertificateFile
                    {
                        CertificateId = cert.Id,
                        FileName = Path.GetFileName(source),
                        StoredPath = storedPath,
                        ContentType = ComplianceCertificateService.ContentTypeFor(safe),
                        SizeBytes = new FileInfo(target).Length,
                        UploadedByUserId = caller.UserId,
                        UploadedAt = DateTime.Now
                    });
                    _svc.AddHistory(cert, caller, ComplianceHistoryAction.FileAdded, null, Path.GetFileName(source));
                    filesAdded++;
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            catch
            {
                foreach (var path in copied) _svc.DeleteFromDisk(path);
                throw;
            }

            return Ok(new { created, skipped, filesAdded, filesMissing });
        }

        private static DateTime IndiaDate(DateTime value)
        {
            var local = value.Kind == DateTimeKind.Utc ? value.AddHours(5.5) : value;
            return DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified);
        }

        /// <summary>The dealer's uploaded licence on disk, or null when there is none inside the Uploads folder.</summary>
        private string? DealerFile(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;
            var root = Path.GetFullPath(Path.Combine(_env.ContentRootPath, "Uploads")) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, relativePath));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(full)
                   && ComplianceCertificateService.AllowedExt.Contains(Path.GetExtension(full).ToLowerInvariant())
                ? full
                : null;
        }
    }
}
