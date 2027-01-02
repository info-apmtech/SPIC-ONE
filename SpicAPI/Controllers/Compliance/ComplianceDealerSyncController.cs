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
    /// the only later changes are attaching the licence file to a synced certificate that has none yet, and filling a synced
    /// certificate's blank region and headquarters from the dealer.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/Compliance/certificates/renewal-tracking")]
    public class ComplianceDealerSyncController : ControllerBase
    {
        private const string SyncComment = "Synced from dealer registration.";
        private const int BatchSize = 200;
        private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(20);

        private readonly AppDbContext _db;
        private readonly ComplianceAccess _access;
        private readonly ComplianceCertificateService _svc;
        private readonly IWebHostEnvironment _env;
        private readonly IConfiguration _config;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

        public ComplianceDealerSyncController(AppDbContext db, ComplianceAccess access, ComplianceCertificateService svc,
            IWebHostEnvironment env, IConfiguration config)
        {
            _db = db;
            _access = access;
            _svc = svc;
            _env = env;
            _config = config;
        }

        private sealed record Licence(string TypeName, int DealerId, string? Name, string? DealerCode, string? GreenStarCode,
            string? SpicCode, int StateId, int RegionId, int HeadquarterId, string Number, DateTime Expiry, string? MfmsId, string? FilePath);

        [HttpPost("sync-dealers")]
        public async Task<IActionResult> SyncDealers([FromQuery] int offset = 0)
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
            var dealers = _db.DealerRegistrations.AsNoTracking();
            if (!caller.IsAdmin && myStates.Count > 0) dealers = dealers.Where(d => myStates.Contains(d.StateId));

            // Every dealer licence with a number or an uploaded document, whatever the dealer status or expiry.
            var licences = (await dealers
                    .Where(d => (d.WholeSaleFertilizerLicenseNumber != null && d.WholeSaleFertilizerLicenseNumber != "")
                                || (d.WholesaleLicenseFilePath != null && d.WholesaleLicenseFilePath != ""))
                    .Select(d => new Licence(typeNames[0], d.Id, d.FirmName, d.DealerCode, d.GreenStarCode, d.SPICCode,
                        d.StateId, d.Region, d.HQ, d.WholeSaleFertilizerLicenseNumber ?? "", (DateTime)d.WholesaleLicenseExpiryDate,
                        d.WholesalemFMSCode, d.WholesaleLicenseFilePath))
                    .ToListAsync())
                .Concat(await dealers
                    .Where(d => (d.RetailFertilizerLicenseNumber != null && d.RetailFertilizerLicenseNumber != "")
                                || (d.RetailLicenseFilePath != null && d.RetailLicenseFilePath != ""))
                    .Select(d => new Licence(typeNames[1], d.Id, d.FirmName, d.DealerCode, d.GreenStarCode, d.SPICCode,
                        d.StateId, d.Region, d.HQ, d.RetailFertilizerLicenseNumber ?? "", (DateTime)d.RetailLicenseExpiryDate,
                        d.RetailmFMSCode, d.RetailLicenseFilePath))
                    .ToListAsync())
                .OrderBy(l => l.DealerId).ThenBy(l => l.TypeName)
                .ToList();

            // A gateway drops a request that runs too long, so each call works for a short time, saves,
            // and returns where the next one should start.
            offset = Math.Max(0, offset);
            var total = licences.Count;
            var batch = licences.Skip(offset).Take(BatchSize).ToList();
            var dealerIds = batch.Select(l => l.DealerId).Distinct().ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var processed = 0;

            var stateIds = await _db.States.AsNoTracking().Select(s => s.Id).ToListAsync();
            var regionIds = await _db.Regions.AsNoTracking().Select(r => r.Id).ToListAsync();
            var headquarterIds = await _db.Headquarters.AsNoTracking().Select(h => h.Id).ToListAsync();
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
                    .Where(c => typeIds.Contains(c.DocumentTypeId) && c.EntityDealerId != null
                                && dealerIds.Contains(c.EntityDealerId.Value))
                    .ToListAsync();
                var existingIds = existing.Select(c => c.Id).ToList();
                var syncedIds = (await _db.ComplianceCertificateHistories.AsNoTracking()
                    .Where(h => h.Comments == SyncComment && existingIds.Contains(h.CertificateId))
                    .Select(h => h.CertificateId).ToListAsync()).ToHashSet();

                foreach (var licence in batch)
                {
                    if (processed > 0 && clock.Elapsed > TimeBudget) break;
                    processed++;
                    var type = types.Single(t => t.Name == licence.TypeName);
                    var current = existing.Where(c => c.DocumentTypeId == type.Id && c.EntityDealerId == licence.DealerId).ToList();
                    ComplianceCertificate cert;
                    if (current.Count > 0)
                    {
                        skipped++;
                        // Certificates synced earlier get the dealer's region and headquarters; entered values stay.
                        foreach (var synced in current.Where(c => c.IsCurrent && syncedIds.Contains(c.Id)))
                        {
                            synced.RegionId ??= regionIds.Contains(licence.RegionId) ? licence.RegionId : null;
                            synced.HeadquarterId ??= headquarterIds.Contains(licence.HeadquarterId) ? licence.HeadquarterId : null;
                        }
                        // Bring an untouched synced certificate's status up to date.
                        if (current is [{ IsCurrent: true, VersionNo: 1 } only] && syncedIds.Contains(only.Id)
                            && only.Status is ComplianceStatus.DirectPending or ComplianceStatus.Approved
                            && only.DirectRenewalReceiptDate == null && only.DirectRenewalCompletedAt == null)
                            only.Status = SyncStatus(only.DateOfExpiry, only.ReminderDays);
                        var noFile = current.FirstOrDefault(c => c.IsCurrent && syncedIds.Contains(c.Id) && c.Files.Count == 0);
                        if (noFile is null) continue;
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
                            RegionId = regionIds.Contains(licence.RegionId) ? licence.RegionId : null,
                            HeadquarterId = headquarterIds.Contains(licence.HeadquarterId) ? licence.HeadquarterId : null,
                            EntityDealerId = licence.DealerId,
                            EntityName = licence.Name is { Length: > 300 } ? licence.Name[..300] : licence.Name,
                            EntityCode = code,
                            EntityCompany = spic && greenStar ? ComplianceEntityCompany.Both
                                : spic ? ComplianceEntityCompany.Spic
                                : greenStar ? ComplianceEntityCompany.GreenStar : null,
                            DateOfIssue = today,
                            // The registration form stores an empty expiry as DateTime.MinValue: keep it blank.
                            DateOfExpiry = licence.Expiry.Year < 2000 ? null : IndiaDate(licence.Expiry),
                            ReminderDays = type.DefaultReminderDays,
                            Remarks = remarks.Length > 1000 ? remarks[..1000] : remarks,
                            SubmittedAt = DateTime.Now,
                            CreatedByUserId = caller.UserId,
                            CreatedByName = caller.Name,
                            CreatedBy = caller.UserId,
                            CreatedAt = DateTime.Now
                        };
                        cert.Status = SyncStatus(cert.DateOfExpiry, cert.ReminderDays);
                        _db.ComplianceCertificates.Add(cert);
                        await _db.SaveChangesAsync();
                        _svc.AddHistory(cert, caller, ComplianceHistoryAction.Created, null, SyncComment);
                        existing.Add(cert);
                        created++;
                    }

                    var source = DealerFile(licence.FilePath) ?? await FetchDealerFileAsync(licence.FilePath);
                    if (source is null) { filesMissing++; continue; }

                    var safe = ComplianceCertificateService.StoredFileName(Path.GetFileName(source));
                    var folder = Path.Combine(_svc.FilesRoot(), cert.Id.ToString());
                    Directory.CreateDirectory(folder);
                    var target = Path.Combine(folder, safe);
                    System.IO.File.Copy(source, target);
                    if (source.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                        System.IO.File.Delete(source);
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

            var next = offset + processed;
            return Ok(new { created, skipped, filesAdded, filesMissing, total, nextOffset = next < total ? next : (int?)null });
        }

        /// <summary>
        /// Downloads a licence that is not on this machine from the API that holds it ("DealerFiles:SourceUrl", off when
        /// empty), signed in as the person syncing. Returns a temporary file, or null when it cannot be had.
        /// </summary>
        private async Task<string?> FetchDealerFileAsync(string? relativePath)
        {
            var baseUrl = _config["DealerFiles:SourceUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains("..")
                || !ComplianceCertificateService.AllowedExt.Contains(Path.GetExtension(relativePath).ToLowerInvariant()))
                return null;
            try
            {
                var path = string.Join("/", relativePath.Split('/').Select(Uri.EscapeDataString));
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/DealerFile/view/{path}");
                request.Headers.TryAddWithoutValidation("Authorization", Request.Headers.Authorization.ToString());
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 10L * 1024 * 1024) return null;
                var folder = Directory.CreateTempSubdirectory("dealer-licence-").FullName;
                var file = Path.Combine(folder, Path.GetFileName(relativePath));
                await using (var stream = System.IO.File.Create(file)) await response.Content.CopyToAsync(stream);
                return file;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                return null;
            }
        }

        /// <summary>Pending once the expiry is within the reminder days (or past); otherwise Approved.</summary>
        private static ComplianceStatus SyncStatus(DateTime? expiry, int? reminderDays) =>
            ComplianceWorkflow.DaysLeft(expiry, ComplianceCertificateService.Today()) is int days && days <= (reminderDays ?? 0)
                ? ComplianceStatus.DirectPending
                : ComplianceStatus.Approved;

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
