using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Services.Compliance;

/// <summary>The caller's rights on the Certificates page. Entry or Update counts as the creation-side (edit) right.</summary>
public sealed record CmpRights(bool Entry, bool Update)
{
    public bool EditRight => Entry || Update;
}

/// <summary>
/// Shared certificate loading, validation, mapping, file storage and workflow transitions for the Compliance
/// certificates and approvals controllers. Rules themselves live in ComplianceWorkflow.
/// </summary>
public sealed class ComplianceCertificateService
{
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public static readonly string[] AllowedExt = { ".pdf", ".jpg", ".jpeg", ".png", ".webp", ".doc", ".docx" };

    private static readonly ComplianceStage[] StageOrder =
        { ComplianceStage.State, ComplianceStage.Central, ComplianceStage.Government };

    private readonly AppDbContext _db;
    private readonly ComplianceAccess _access;
    private readonly IComplianceNotifier _notifier;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly ILogger<ComplianceCertificateService> _log;

    public ComplianceCertificateService(AppDbContext db, ComplianceAccess access, IComplianceNotifier notifier,
        IWebHostEnvironment env, IConfiguration config, ILogger<ComplianceCertificateService> log)
    {
        _db = db;
        _access = access;
        _notifier = notifier;
        _env = env;
        _config = config;
        _log = log;
    }

    public static DateOnly Today() => ComplianceWorkflow.IndiaToday(DateTime.UtcNow);

    public static int NormalisePageSize(int? pageSize) => pageSize is null or < 1 ? 10 : Math.Min(pageSize.Value, 100);

    // ---------------------------------------------------------------- caller rules

    /// <summary>The caller's Entry and Update rights on the Certificates page.</summary>
    public async Task<CmpRights> RightsAsync(ClaimsPrincipal user) => new(
        await _access.HasPageAsync(user, PagePermission.ComplianceCertificates, "Entry"),
        await _access.HasPageAsync(user, PagePermission.ComplianceCertificates, "Update"));

    /// <summary>
    /// May this caller edit this certificate: creator (or Admin/SuperAdmin), status Draft / Rejected, and Entry or
    /// Update on Certificates. Used by PUT, by submit (with Entry on top) and by the detail's CanEdit flag.
    /// </summary>
    public static bool CanEdit(ComplianceCaller c, ComplianceCertificate cert, CmpRights r) =>
        cert.DirectRenewalCompletedAt == null && r.EditRight && ComplianceWorkflow.CanEdit(cert.Status) && (c.IsAdmin || cert.CreatedByUserId == c.UserId);

    /// <summary>CanEdit plus Entry (submitting a certificate is a creation-side action).</summary>
    public static bool CanSubmit(ComplianceCaller c, ComplianceCertificate cert, CmpRights r) =>
        r.Entry && CanEdit(c, cert, r);

    /// <summary>Only the creator may delete, and only a Draft.</summary>
    public static bool CanDelete(ComplianceCaller c, ComplianceCertificate cert, CmpRights r) =>
        r.Entry && cert.Status == ComplianceStatus.Draft && cert.CreatedByUserId == c.UserId;

    /// <summary>Creator-side editor while Draft / Rejected, or the approver of the pending stage.</summary>
    public static bool CanChangeFiles(ComplianceCaller c, ComplianceCertificate cert, CmpRights r) =>
        CanEdit(c, cert, r) || CanActOnPending(c, cert);

    /// <summary>
    /// Holder of the certificate's pending stage (Admin holds all); a State approver only inside the state limit
    /// (Admin is never state-limited).
    /// </summary>
    public static bool CanActOnPending(ComplianceCaller c, ComplianceCertificate cert)
    {
        var stage = ComplianceWorkflow.StageOf(cert.Status);
        if (stage is null || !c.Stages.Contains(stage.Value)) return false;
        return stage != ComplianceStage.State || c.IsAdmin
            || ComplianceWorkflow.StateInScope(cert.StateId, c.StateApproverLimit);
    }

    /// <summary>My login state(s); empty = all states.</summary>
    public static List<int> MyStates(ComplianceCaller c)
    {
        var states = c.AssignedStateIds.ToList();
        if (c.StateId > 0) states.Add(c.StateId);
        return states;
    }

    /// <summary>
    /// The row-level flags (CanEdit / CanDelete / CanRenew), shared by the list rows and the details so both follow
    /// one rule. <paramref name="hasOpenRenewal"/>: a later, not yet approved version of the same group exists.
    /// </summary>
    public static void ApplyRowFlags(CmpCertificateRowDto row, ComplianceCertificate cert, ComplianceCaller c, CmpRights r, bool hasOpenRenewal)
    {
        row.CanEdit = CanEdit(c, cert, r);
        row.CanDelete = CanDelete(c, cert, r);
        row.CanRenew = r.Entry && cert.IsCurrent && cert.DirectRenewalCompletedAt == null && !hasOpenRenewal
            && (cert.Status is ComplianceStatus.Approved or ComplianceStatus.DirectPending or ComplianceStatus.DirectInProcess
                || ComplianceWorkflow.StageOf(cert.Status) != null)
            && ComplianceWorkflow.DaysLeft(cert.DateOfExpiry, Today()) is int days
            && (cert.DirectRenewalReceiptDate != null || days <= (cert.ReminderDays ?? 0))
            && (c.IsAdmin || cert.StateId is null || MyStates(c).Count == 0 || MyStates(c).Contains(cert.StateId.Value));
    }

    /// <summary>Ids of the given certificates that have an open renewal, in one query (for list rows).</summary>
    public async Task<HashSet<int>> OpenRenewalIdsAsync(IReadOnlyCollection<ComplianceCertificate> certs)
    {
        var candidates = certs.Where(x => x.IsCurrent && (x.Status == ComplianceStatus.Approved || x.Status == ComplianceStatus.DirectPending || x.Status == ComplianceStatus.DirectInProcess || ComplianceWorkflow.StageOf(x.Status) != null)).ToList();
        if (candidates.Count == 0) return new();
        var groups = candidates.Select(x => x.CertificateGroupId).Distinct().ToList();
        var open = await _db.ComplianceCertificates.AsNoTracking()
            .Where(x => groups.Contains(x.CertificateGroupId) && x.Status != ComplianceStatus.Approved)
            .Select(x => new { x.CertificateGroupId, x.VersionNo }).ToListAsync();
        return candidates.Where(cert => open.Any(o => o.CertificateGroupId == cert.CertificateGroupId && o.VersionNo > cert.VersionNo))
            .Select(cert => cert.Id).ToHashSet();
    }

    public async Task<bool> HasOpenRenewalAsync(ComplianceCertificate cert) =>
        await _db.ComplianceCertificates.AsNoTracking().AnyAsync(x =>
            x.CertificateGroupId == cert.CertificateGroupId && x.Id != cert.Id
            && x.VersionNo > cert.VersionNo && x.Status != ComplianceStatus.Approved);

    // ---------------------------------------------------------------- locking

    /// <summary>Loads and row-locks a certificate inside the current transaction (tracked).</summary>
    public Task<ComplianceCertificate?> LockAsync(int id) =>
        _db.ComplianceCertificates
            .FromSqlInterpolated($"SELECT * FROM \"ComplianceCertificates\" WHERE \"Id\" = {id} FOR UPDATE")
            .FirstOrDefaultAsync();

    /// <summary>Makes <paramref name="cert"/> the current version; every other version of its group stops being current.</summary>
    public async Task MakeCurrentAsync(ComplianceCertificate cert)
    {
        var others = await _db.ComplianceCertificates
            .FromSqlInterpolated($"SELECT * FROM \"ComplianceCertificates\" WHERE \"CertificateGroupId\" = {cert.CertificateGroupId} AND \"Id\" <> {cert.Id} FOR UPDATE")
            .ToListAsync();
        foreach (var o in others.Where(o => o.IsCurrent)) o.IsCurrent = false;
        cert.IsCurrent = true;
    }

    // ---------------------------------------------------------------- history + notify

    public void AddHistory(ComplianceCertificate cert, ComplianceCaller c, ComplianceHistoryAction action,
        ComplianceStage? stage = null, string? comments = null)
    {
        var row = new ComplianceCertificateHistory
        {
            Action = action,
            Stage = stage,
            Comments = comments,
            ByUserId = c.UserId,
            ByName = c.Name,
            At = DateTime.Now
        };
        if (cert.Id > 0) row.CertificateId = cert.Id;
        else row.Certificate = cert;
        _db.ComplianceCertificateHistories.Add(row);
    }

    /// <summary>Calls the notifier after the change is saved; any failure is logged, never thrown.</summary>
    public async Task NotifyAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage, ComplianceCaller actor)
    {
        try { await _notifier.OnEventAsync(cert, type, stage, actor.Name, actor.UserId); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Compliance notifier failed for certificate {Id} ({Type})", cert.Id, type);
        }
    }

    // ---------------------------------------------------------------- values + validation

    private static readonly string[] FertilizerCategoryNames = { "fertilizer", "fertiliser", "fertilizers", "fertilisers" };

    /// <summary>Active products in the Fertilizer category.</summary>
    public static IQueryable<Product> FertilizerProducts(AppDbContext db) =>
        db.Products.AsNoTracking()
            .Where(p => p.IsActive && FertilizerCategoryNames.Contains(p.Category!.Name.Trim().ToLower()));

    private static bool Visible(ComplianceDocumentType type, ComplianceFieldKey key) =>
        type.Fields.Any(f => f.FieldKey == key && f.IsVisible);

    /// <summary>
    /// Copies the form values onto the certificate (fields the type hides are cleared) and checks them: lengths,
    /// expiry not before issue, Region within State, HQ within Region, active specialty, active dealer (snapshot
    /// taken when the dealer changes), and the creator's own state(s). Returns an error message or null.
    /// </summary>
    public async Task<string?> ApplyValuesAsync(ComplianceCertificate cert, ComplianceDocumentType type,
        CmpCertificateSaveDto dto, ComplianceCaller c)
    {
        int? Pick(ComplianceFieldKey k, int? v) => Visible(type, k) && v is > 0 ? v : null;

        var stateId = Pick(ComplianceFieldKey.State, dto.StateId);
        var regionId = Pick(ComplianceFieldKey.Region, dto.RegionId);
        var hqId = Pick(ComplianceFieldKey.HQ, dto.HeadquarterId);
        var dealerId = Pick(ComplianceFieldKey.DealerId, dto.EntityDealerId);
        var company = Visible(type, ComplianceFieldKey.Entity) ? dto.EntityCompany : null;
        if (company is { } chosen && !Enum.IsDefined(chosen)) return "Unknown entity.";
        int[] PickMany(ComplianceFieldKey k, List<int>? v) => Visible(type, k)
            ? (v ?? new()).Where(i => i > 0).Distinct().ToArray() : Array.Empty<int>();
        var specialtyIds = PickMany(ComplianceFieldKey.Specialty, dto.SpecialtyIds);
        var fertilizerIds = PickMany(ComplianceFieldKey.Fertilizer, dto.FertilizerProductIds);
        // Only newly added values are checked, so an old certificate keeps one that was since retired.
        var newFertilizers = fertilizerIds.Except(cert.FertilizerProductIds).ToArray();
        if (newFertilizers.Length > 0
            && await FertilizerProducts(_db).CountAsync(p => newFertilizers.Contains(p.Id)) != newFertilizers.Length)
            return "A selected fertilizer does not exist or is inactive.";
        var issue = Visible(type, ComplianceFieldKey.DateOfIssue) ? dto.DateOfIssue?.Date : null;
        var expiry = Visible(type, ComplianceFieldKey.DateOfExpiry) ? dto.DateOfExpiry?.Date : null;
        var reminder = Visible(type, ComplianceFieldKey.ReminderDays) ? dto.ReminderDays : null;
        var remarks = Visible(type, ComplianceFieldKey.Remarks) && !string.IsNullOrWhiteSpace(dto.Remarks) ? dto.Remarks.Trim() : null;

        if (reminder is < 0 or > 3650) return "Reminder days must be between 0 and 3650.";
        if (remarks is { Length: > 1000 }) return "Remarks must be 1000 characters or fewer.";
        if (issue is not null && expiry is not null && expiry < issue) return "Date of expiry cannot be before the date of issue.";

        // Every supplied level must exist and be active, and belong to the nearest supplied ancestor.
        if (stateId is not null && !await _db.States.AsNoTracking().AnyAsync(s => s.Id == stateId && s.IsActive))
            return "The selected state does not exist or is inactive.";
        int? regionState = null;
        if (regionId is not null)
        {
            regionState = await _db.Regions.AsNoTracking().Where(r => r.Id == regionId && r.IsActive)
                .Select(r => (int?)r.StateId).FirstOrDefaultAsync();
            if (regionState is null) return "The selected region does not exist or is inactive.";
            if (stateId is not null && regionState != stateId) return "The selected region does not belong to the selected state.";
        }
        int? hqState = null;
        if (hqId is not null)
        {
            var hq = await _db.Headquarters.AsNoTracking().Where(h => h.Id == hqId && h.IsActive)
                .Select(h => new { h.RegionId }).FirstOrDefaultAsync();
            if (hq is null) return "The selected HQ does not exist or is inactive.";
            if (regionId is not null && hq.RegionId != regionId) return "The selected HQ does not belong to the selected region.";
            hqState = await _db.Regions.AsNoTracking().Where(r => r.Id == hq.RegionId)
                .Select(r => (int?)r.StateId).FirstOrDefaultAsync();
            if (regionId is null && stateId is not null && hqState != stateId)
                return "The selected HQ does not belong to the selected state.";
        }

        // State left out (or hidden by the type) but a Region / HQ sent: the state comes from them, so state scope
        // (visibility, State approvers, the creator's own-state rule) still applies. No location at all stays null.
        stateId ??= regionState ?? hqState;
        if (stateId is not null)
        {
            var mine = MyStates(c);
            if (!c.IsAdmin && mine.Count > 0 && !mine.Contains(stateId.Value))
                return "You can only record certificates for your own state.";
        }
        var newSpecialties = specialtyIds.Except(cert.SpecialtyIds).ToArray();
        if (newSpecialties.Length > 0
            && await _db.ComplianceSpecialties.AsNoTracking().CountAsync(s => newSpecialties.Contains(s.Id) && s.IsActive) != newSpecialties.Length)
            return "A selected specialty does not exist or is inactive.";

        if (dealerId is null)
        {
            cert.EntityDealerId = null;
            cert.EntityName = null;
            cert.EntityCode = null;
        }
        else if (dealerId != cert.EntityDealerId)
        {
            var dealer = await _db.DealerRegistrations.AsNoTracking()
                .Where(d => d.Id == dealerId && d.Status == DealerStatus.Active
                            && ((d.DealerCode != null && d.DealerCode != "") || (d.GreenStarCode != null && d.GreenStarCode != "")))
                .Select(d => new { d.FirmName, d.DealerCode, d.GreenStarCode })
                .FirstOrDefaultAsync();
            if (dealer is null) return "The selected dealer is not active.";
            cert.EntityDealerId = dealerId;
            cert.EntityName = dealer.FirmName is { Length: > 300 } ? dealer.FirmName[..300] : dealer.FirmName;
            cert.EntityCode = !string.IsNullOrWhiteSpace(dealer.DealerCode) ? dealer.DealerCode : dealer.GreenStarCode;
        }

        cert.StateId = stateId;
        cert.RegionId = regionId;
        cert.HeadquarterId = hqId;
        cert.EntityCompany = company;
        cert.SpecialtyIds = specialtyIds;
        cert.FertilizerProductIds = fertilizerIds;
        cert.DateOfIssue = issue;
        cert.DateOfExpiry = expiry;
        cert.ReminderDays = reminder ?? type.DefaultReminderDays;
        cert.Remarks = remarks;
        return null;
    }

    public Task<ComplianceDocumentType?> LoadTypeAsync(int typeId) =>
        _db.ComplianceDocumentTypes.AsNoTracking().Include(t => t.Fields).FirstOrDefaultAsync(t => t.Id == typeId);

    public Task<ComplianceSetting?> LoadSettingsAsync() =>
        _db.ComplianceSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1);

    /// <summary>
    /// Submit checks against the type's configuration as it is now: required fields (UploadDoc = at least one live
    /// file), expiry not before issue, and a designation set for every required stage.
    /// </summary>
    public static string? SubmitError(ComplianceCertificate cert, ComplianceDocumentType type, ComplianceSetting? settings,
        int liveFiles, bool ignoreUpload = false, bool directSubmission = false)
    {
        bool HasValue(ComplianceFieldKey k) => k switch
        {
            ComplianceFieldKey.State => cert.StateId is not null,
            ComplianceFieldKey.Region => cert.RegionId is not null,
            ComplianceFieldKey.HQ => cert.HeadquarterId is not null,
            ComplianceFieldKey.Entity => cert.EntityCompany is not null,
            ComplianceFieldKey.DealerId => cert.EntityDealerId is not null,
            ComplianceFieldKey.Specialty => cert.SpecialtyIds.Length > 0,
            ComplianceFieldKey.Fertilizer => cert.FertilizerProductIds.Length > 0,
            ComplianceFieldKey.DateOfIssue => cert.DateOfIssue is not null,
            ComplianceFieldKey.DateOfExpiry => cert.DateOfExpiry is not null,
            ComplianceFieldKey.ReminderDays => cert.ReminderDays is not null,
            ComplianceFieldKey.UploadDoc => ignoreUpload || liveFiles > 0,
            ComplianceFieldKey.Remarks => !string.IsNullOrWhiteSpace(cert.Remarks),
            _ => true
        };

        var missing = ComplianceWorkflow.MissingRequiredFields(
            type.Fields.Select(f => (f.FieldKey, f.IsVisible, f.IsRequired)), HasValue);
        if (missing.Count > 0) return "Required fields are missing: " + string.Join(", ", missing) + ".";
        if (cert.DateOfIssue is not null && cert.DateOfExpiry is not null && cert.DateOfExpiry < cert.DateOfIssue)
            return "Date of expiry cannot be before the date of issue.";

        if (directSubmission) return null; // Required field and file checks still apply.
        var unset = new List<string>();
        if (type.RequiresStateApproval && settings?.StateApproverDesignationId is null) unset.Add("State");
        if (type.RequiresCentralApproval && settings?.CentralApproverDesignationId is null) unset.Add("Central");
        if (type.RequiresGovernmentApproval && settings?.GovernmentApproverDesignationId is null) unset.Add("Government");
        if (unset.Count > 0)
            return $"No approver designation is set for the {string.Join(", ", unset)} stage. Ask an administrator to set it in Compliance Configuration.";
        return null;
    }

    public static bool UploadRequired(ComplianceDocumentType type) =>
        type.Fields.Any(f => f.FieldKey == ComplianceFieldKey.UploadDoc && f.IsVisible && f.IsRequired);

    /// <summary>
    /// Moves a Draft / Rejected certificate into the chain (inside the caller's transaction): copies the type's
    /// approval flags, clears the previous round (rejection and per-stage columns), writes Submitted or Resubmitted,
    /// and either waits at the first required stage or, with none required, approves it and makes it current.
    /// Returns the first stage, or null when it was approved on submit.
    /// </summary>
    public async Task<ComplianceStage?> ApplySubmitAsync(ComplianceCertificate cert, ComplianceDocumentType type, ComplianceCaller c)
    {
        var resubmit = cert.Status == ComplianceStatus.Rejected;
        // New initial certificates use direct tracking; existing legacy renewal drafts retain their workflow.
        var direct = !cert.IsRenewal;
        cert.ReqState = !direct && type.RequiresStateApproval;
        cert.ReqCentral = !direct && type.RequiresCentralApproval;
        cert.ReqGovernment = !direct && type.RequiresGovernmentApproval;
        cert.RejectedStage = null;
        cert.RejectionReason = null;
        cert.StateComments = cert.CentralComments = cert.GovernmentComments = null;
        cert.CheckList = cert.FeeReceiptNo = null;
        cert.StateApprovedByUserId = cert.StateApprovedByName = null;
        cert.CentralApprovedByUserId = cert.CentralApprovedByName = null;
        cert.GovernmentApprovedByUserId = cert.GovernmentApprovedByName = null;
        cert.StateApprovedAt = cert.CentralApprovedAt = cert.GovernmentApprovedAt = null;
        cert.SubmittedAt = DateTime.Now;
        cert.UpdatedBy = c.UserId;
        cert.UpdatedAt = DateTime.Now;

        if (direct)
        {
            cert.Status = ComplianceStatus.DirectPending;
            AddHistory(cert, c, resubmit ? ComplianceHistoryAction.Resubmitted : ComplianceHistoryAction.Submitted, null, "Pending direct renewal tracking; no approval stage required.");
            return null;
        }

        var first = ComplianceWorkflow.FirstStage(cert.ReqState, cert.ReqCentral, cert.ReqGovernment);
        cert.Status = ComplianceWorkflow.StatusFor(first);
        AddHistory(cert, c, resubmit ? ComplianceHistoryAction.Resubmitted : ComplianceHistoryAction.Submitted, first);
        if (first is null)
        {
            AddHistory(cert, c, ComplianceHistoryAction.Completed, null, "No approval required for this document type.");
            if (cert.IsRenewal) await MakeCurrentAsync(cert);
        }
        return first;
    }

    /// <summary>Notifications after a submit: approval needed at the first stage, or completed.</summary>
    public Task NotifySubmittedAsync(ComplianceCertificate cert, ComplianceStage? first, ComplianceCaller actor) =>
        cert.Status == ComplianceStatus.DirectPending ? Task.CompletedTask : first is null
            ? NotifyAsync(cert, ComplianceNotificationType.Completed, null, actor)
            : NotifyAsync(cert, ComplianceNotificationType.ApprovalNeeded, first, actor);

    // ---------------------------------------------------------------- files

    /// <summary>
    /// Folder of the Compliance files: "Compliance" under the API's PRIVATE upload root (default
    /// ContentRootPath/PrivateUploads, the api-private share in Azure), resolved exactly as the farmer leaf photos are
    /// (<see cref="SpicAPI.Controllers.FarmerLeafCheckController.SafePrivateRoot"/>). Nothing under the shared Uploads
    /// tree, so the generic file routes (api/DealerFile/view, api/Community/file, ...) can never serve or delete them;
    /// they are reached only through this module's own permission-checked routes.
    /// </summary>
    public string FilesRoot() => Path.GetFullPath(Path.Combine(
        SpicAPI.Controllers.FarmerLeafCheckController.SafePrivateRoot(_env.ContentRootPath, _env.WebRootPath,
            _config["FarmerPortal:LeafPhotoRoot"], out _),
        "Compliance"));

    /// <summary>Disk-safe stored file name: a timestamp, the full GUID and the cleaned original name.</summary>
    public static string StoredFileName(string originalName) =>
        $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}_{SafeName(originalName)}";

    /// <summary>
    /// Disk-safe file name: never contains "..", ":", "\\" or "/" (on any OS), keeps the real (lower-case)
    /// extension, and is at most 80 characters.
    /// </summary>
    public static string SafeName(string fileName)
    {
        var name = (fileName ?? string.Empty).Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (!AllowedExt.Contains(ext)) ext = string.Empty;
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in stem)
            sb.Append(invalid.Contains(ch) || ch is ' ' or ':' or '/' or '\\' || char.IsControl(ch) ? '_' : ch);
        stem = Regex.Replace(sb.ToString(), @"\.{2,}", ".").Trim('.');
        if (stem.Length == 0) stem = "file";
        var max = 80 - ext.Length;
        if (stem.Length > max) stem = stem[^max..].TrimStart('.');
        return (stem.Length == 0 ? "file" : stem) + ext;
    }

    public static string ContentTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream"
    };

    /// <summary>Error message when a file is empty, over 10 MB or of a type that is not allowed.</summary>
    public static string? FileError(IFormFile f)
    {
        if (f.Length == 0) return $"\"{f.FileName}\" is empty.";
        if (f.Length > MaxFileBytes) return $"\"{f.FileName}\" must be under 10 MB.";
        if (!AllowedExt.Contains(Path.GetExtension(f.FileName).ToLowerInvariant()))
            return "Only PDF, JPG, PNG, WEBP, DOC and DOCX files are allowed.";
        return null;
    }

    /// <summary>
    /// Error message when the file's first bytes do not match its extension (a renamed or fake file), else null.
    /// Call after <see cref="FileError"/> (the extension is one of <see cref="AllowedExt"/>).
    /// </summary>
    public static async Task<string?> ContentErrorAsync(IFormFile f)
    {
        var ext = Path.GetExtension(f.FileName).ToLowerInvariant();
        var head = new byte[12];
        var read = 0;
        await using (var s = f.OpenReadStream())
        {
            while (read < head.Length)
            {
                var n = await s.ReadAsync(head.AsMemory(read, head.Length - read));
                if (n == 0) break;
                read += n;
            }
        }
        return LooksLike(ext, head.AsSpan(0, read)) ? null : $"{DisplayFileName(f.FileName)} does not look like a valid {ext} file.";
    }

    /// <summary>Signature check by extension: pdf, jpg/jpeg, png, webp, docx (zip), doc (OLE2).</summary>
    public static bool LooksLike(string ext, ReadOnlySpan<byte> b) => ext switch
    {
        ".pdf" => b.StartsWith("%PDF-"u8),
        ".jpg" or ".jpeg" => b.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
        ".png" => b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
        ".webp" => b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8),
        ".docx" => b.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 }),
        ".doc" => b.StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0 }),
        _ => false
    };

    private static string DisplayFileName(string name)
    {
        var n = Path.GetFileName(name.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(n) ? "The file" : n;
    }

    /// <summary>
    /// Full disk path of a stored file, or null when it is not "Compliance/{id}/{name}" inside <see cref="FilesRoot"/>
    /// (checked on the path segments and on the resolved path) or does not exist.
    /// </summary>
    public string? ResolveStoredPath(string storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return null;
        var segments = storedPath.Split('/');
        if (segments.Length != 3 || segments[0] != "Compliance" || !int.TryParse(segments[1], out _)
            || segments.Any(x => x.Length == 0 || x == "." || x == ".." || x.Contains('\\') || x.Contains(':')))
            return null;
        var root = FilesRoot() + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, segments[1], segments[2]));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(full) != Path.GetFullPath(Path.Combine(root, segments[1])))
            return null;
        return File.Exists(full) ? full : null;
    }

    public void DeleteFromDisk(string storedPath)
    {
        try
        {
            var full = ResolveStoredPath(storedPath);
            if (full is not null) File.Delete(full);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not delete Compliance file {Path}", storedPath);
        }
    }

    /// <summary>Removes the certificate's folder under <see cref="FilesRoot"/> when it is empty (after a draft is deleted).</summary>
    public void DeleteFolderIfEmpty(int certificateId)
    {
        try
        {
            var folder = Path.Combine(FilesRoot(), certificateId.ToString());
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not remove the Compliance folder of certificate {Id}", certificateId);
        }
    }

    // ---------------------------------------------------------------- validity (SQL form)

    /// <summary>
    /// SQL form of ComplianceWorkflow.ValidityOf (dates are stored at midnight), shared by the certificates list,
    /// the dashboard and the reports so validity is defined in one place.
    /// </summary>
    public static IQueryable<ComplianceCertificate> FilterValidity(IQueryable<ComplianceCertificate> q, ComplianceValidity v, DateOnly today)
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

    // ---------------------------------------------------------------- mapping

    public sealed class Names
    {
        public Dictionary<int, string> Types = new(), States = new(), Regions = new(), Hqs = new(), Specialties = new(), Fertilizers = new();
        public Dictionary<string, string> Users = new();
    }

    public async Task<Names> NamesAsync(IReadOnlyCollection<ComplianceCertificate> certs)
    {
        var n = new Names();
        var typeIds = certs.Select(c => c.DocumentTypeId).Distinct().ToList();
        var stateIds = certs.Where(c => c.StateId != null).Select(c => c.StateId!.Value).Distinct().ToList();
        var regionIds = certs.Where(c => c.RegionId != null).Select(c => c.RegionId!.Value).Distinct().ToList();
        var hqIds = certs.Where(c => c.HeadquarterId != null).Select(c => c.HeadquarterId!.Value).Distinct().ToList();
        var specIds = certs.SelectMany(c => c.SpecialtyIds).Distinct().ToList();
        var userIds = certs.Select(c => c.CreatedByUserId)
            .Concat(certs.SelectMany(c => c.Files).Select(f => f.UploadedByUserId))
            .Concat(certs.SelectMany(c => c.Files).Where(f => f.DeletedBy != null).Select(f => f.DeletedBy!))
            .Distinct().ToList();

        if (typeIds.Count > 0)
            n.Types = await _db.ComplianceDocumentTypes.AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name);
        if (stateIds.Count > 0)
            n.States = await _db.States.AsNoTracking().Where(s => stateIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.StateName);
        if (regionIds.Count > 0)
            n.Regions = await _db.Regions.AsNoTracking().Where(r => regionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.RegionName);
        if (hqIds.Count > 0)
            n.Hqs = await _db.Headquarters.AsNoTracking().Where(h => hqIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HeadquarterName);
        if (specIds.Count > 0)
            n.Specialties = await _db.ComplianceSpecialties.AsNoTracking().Where(s => specIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name);
        var fertilizerIds = certs.SelectMany(c => c.FertilizerProductIds).Distinct().ToList();
        if (fertilizerIds.Count > 0)
            n.Fertilizers = await _db.Products.AsNoTracking().Where(p => fertilizerIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
        if (userIds.Count > 0)
            n.Users =(await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.Name, u.UserName }).ToListAsync())
                .ToDictionary(u => u.Id, u => u.Name ?? u.UserName ?? u.Id);
        return n;
    }

    public static string? NamesOf(Dictionary<int, string> d, int[] ids)
    {
        var names = ids.Where(d.ContainsKey).Select(i => d[i]).OrderBy(n => n).ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    public static string? NameOf(Dictionary<int, string> d, int? id) => id is int i && d.TryGetValue(i, out var v) ? v : null;
    private static string? Get(Dictionary<int, string> d, int? id) => NameOf(d, id);

    private static void FillRow(CmpCertificateRowDto r, ComplianceCertificate c, Names n, DateOnly today)
    {
        r.Id = c.Id;
        r.CertificateGroupId = c.CertificateGroupId;
        r.VersionNo = c.VersionNo;
        r.PreviousVersionId = c.PreviousVersionId;
        r.IsRenewal = c.IsRenewal;
        r.IsCurrent = c.IsCurrent;
        r.DocumentTypeId = c.DocumentTypeId;
        r.DocumentTypeName = Get(n.Types, c.DocumentTypeId) ?? string.Empty;
        r.StateId = c.StateId;
        r.StateName = Get(n.States, c.StateId);
        r.RegionId = c.RegionId;
        r.RegionName = Get(n.Regions, c.RegionId);
        r.HeadquarterId = c.HeadquarterId;
        r.HeadquarterName = Get(n.Hqs, c.HeadquarterId);
        r.EntityDealerId = c.EntityDealerId;
        r.EntityName = c.EntityName;
        r.EntityCode = c.EntityCode;
        r.EntityCompany = c.EntityCompany;
        r.SpecialtyIds = c.SpecialtyIds.ToList();
        r.SpecialtyName = NamesOf(n.Specialties, c.SpecialtyIds);
        r.FertilizerProductIds = c.FertilizerProductIds.ToList();
        r.FertilizerName = NamesOf(n.Fertilizers, c.FertilizerProductIds);
        r.DateOfIssue = c.DateOfIssue;
        r.DateOfExpiry = c.DateOfExpiry;
        r.ReminderDays = c.ReminderDays;
        r.Remarks = c.Remarks;
        r.Status = c.Status;
        r.FlowStatus = c.DirectRenewalCompletedAt != null ? "Approved"
            : c.DirectRenewalReceiptDate != null && c.IsCurrent ? "In Process"
            : c.Status == ComplianceStatus.DirectPending || ComplianceWorkflow.StageOf(c.Status) != null ? "Pending"
            : c.Status == ComplianceStatus.DirectInProcess ? "In Process"
            : c.Status == ComplianceStatus.Approved ? "Approved"
            : c.Status == ComplianceStatus.Draft ? "Draft" : "Rejected";
        r.PendingStage = ComplianceWorkflow.StageOf(c.Status);
        r.Validity = ComplianceWorkflow.ValidityOf(c.Status, c.IsCurrent, c.DateOfExpiry, c.ReminderDays, today);
        r.DaysLeft = ComplianceWorkflow.DaysLeft(c.DateOfExpiry, today);
        r.RejectedStage = c.RejectedStage;
        r.RejectionReason = c.RejectionReason;
        r.SubmittedAt = c.SubmittedAt;
        r.CreatedByUserId = c.CreatedByUserId;
        r.CreatedByName = c.CreatedByName ?? n.Users.GetValueOrDefault(c.CreatedByUserId);
        r.CreatedAt = c.CreatedAt;
        r.UpdatedAt = c.UpdatedAt;
        r.Files = c.Files.OrderBy(f => f.UploadedAt).ThenBy(f => f.Id).Select(f => new CmpFileDto
        {
            Id = f.Id,
            FileName = f.FileName,
            SizeBytes = f.SizeBytes,
            ContentType = f.ContentType,
            UploadedByUserId = f.UploadedByUserId,
            UploadedByName = n.Users.GetValueOrDefault(f.UploadedByUserId),
            UploadedAt = f.UploadedAt,
            IsDeleted = f.IsDeleted,
            DeletedByName = f.DeletedBy is null ? null : n.Users.GetValueOrDefault(f.DeletedBy) ?? f.DeletedBy,
            DeletedAt = f.DeletedAt
        }).ToList();
    }

    /// <summary>
    /// Maps certificates (with Files loaded) to list rows, keeping their order. With a caller and rights the rows
    /// also carry CanEdit / CanDelete / CanRenew (one extra query for open renewals, not one per row).
    /// </summary>
    public async Task<List<CmpCertificateRowDto>> ToRowsAsync(IReadOnlyCollection<ComplianceCertificate> certs,
        ComplianceCaller? caller = null, CmpRights? rights = null)
    {
        var n = await NamesAsync(certs);
        var today = Today();
        var open = caller is not null && rights is not null ? await OpenRenewalIdsAsync(certs) : new HashSet<int>();
        return certs.Select(c =>
        {
            var r = new CmpCertificateRowDto();
            FillRow(r, c, n, today);
            if (caller is not null && rights is not null) ApplyRowFlags(r, c, caller, rights, open.Contains(c.Id));
            return r;
        }).ToList();
    }

    /// <summary>Runs a filtered query to one page of rows (newest change first).</summary>
    public async Task<CmpPaged<CmpCertificateRowDto>> PageAsync(IQueryable<ComplianceCertificate> q, int? page, int? pageSize,
        ComplianceCaller? caller = null, CmpRights? rights = null)
    {
        var size = NormalisePageSize(pageSize);
        var p = page is null or < 1 ? 1 : page.Value;
        var total = await q.CountAsync();
        var certs = await q.AsNoTracking().Include(c => c.Files)
            .OrderByDescending(c => c.UpdatedAt ?? c.CreatedAt).ThenByDescending(c => c.Id)
            .Skip((p - 1) * size).Take(size).AsSplitQuery().ToListAsync();
        return new CmpPaged<CmpCertificateRowDto> { Items = await ToRowsAsync(certs, caller, rights), Total = total, Page = p, PageSize = size };
    }

    /// <summary>Full details plus what the caller may do. <paramref name="cert"/> must have Files and History loaded.</summary>
    public async Task<CmpCertificateDetailDto> ToDetailAsync(ComplianceCertificate cert, ComplianceCaller c, CmpRights r)
    {
        var n = await NamesAsync(new[] { cert });
        var d = new CmpCertificateDetailDto();
        FillRow(d, cert, n, Today());

        if (cert.Status == ComplianceStatus.Draft)
        {
            var type = await _db.ComplianceDocumentTypes.AsNoTracking().FirstOrDefaultAsync(t => t.Id == cert.DocumentTypeId);
            d.ReqState = type?.RequiresStateApproval ?? false;
            d.ReqCentral = type?.RequiresCentralApproval ?? false;
            d.ReqGovernment = type?.RequiresGovernmentApproval ?? false;
        }
        else
        {
            d.ReqState = cert.ReqState;
            d.ReqCentral = cert.ReqCentral;
            d.ReqGovernment = cert.ReqGovernment;
        }

        d.StateComments = cert.StateComments;
        d.CentralComments = cert.CentralComments;
        d.GovernmentComments = cert.GovernmentComments;
        d.CheckList = cert.CheckList;
        d.FeeReceiptNo = cert.FeeReceiptNo;

        var history = cert.History.OrderBy(h => h.At).ThenBy(h => h.Id).ToList();
        var pending = ComplianceWorkflow.StageOf(cert.Status);
        foreach (var s in StageOrder)
        {
            var required = s switch
            {
                ComplianceStage.State => d.ReqState,
                ComplianceStage.Central => d.ReqCentral,
                _ => d.ReqGovernment
            };
            if (!required) continue;
            var (byName, at, comments) = s switch
            {
                ComplianceStage.State => (cert.StateApprovedByName, cert.StateApprovedAt, cert.StateComments),
                ComplianceStage.Central => (cert.CentralApprovedByName, cert.CentralApprovedAt, cert.CentralComments),
                _ => (cert.GovernmentApprovedByName, cert.GovernmentApprovedAt, cert.GovernmentComments)
            };
            var step = new CmpStageStepDto { Stage = s };
            if (at is not null)
            {
                step.State = "Approved";
                step.ByName = byName;
                step.At = at;
                step.Comments = comments;
            }
            else if (cert.Status == ComplianceStatus.Rejected && cert.RejectedStage == s)
            {
                var h = history.LastOrDefault(x => x.Action == ComplianceHistoryAction.Rejected && x.Stage == s);
                step.State = "Rejected";
                step.ByName = h?.ByName;
                step.At = h?.At;
                step.Comments = cert.RejectionReason;
            }
            else if (pending == s) step.State = "Pending";
            d.Stages.Add(step);
        }

        d.History = history.Select(h => new CmpHistoryDto
        {
            Id = h.Id,
            Action = h.Action,
            Stage = h.Stage,
            Comments = h.Comments,
            ByName = h.ByName,
            At = h.At
        }).ToList();

        d.Versions = await _access.VisibleCertificates(c, r.EditRight).AsNoTracking()
            .Where(x => x.CertificateGroupId == cert.CertificateGroupId)
            .OrderByDescending(x => x.VersionNo)
            .Select(x => new CmpVersionDto
            {
                Id = x.Id,
                VersionNo = x.VersionNo,
                IsRenewal = x.IsRenewal,
                IsCurrent = x.IsCurrent,
                Status = x.Status,
                DateOfIssue = x.DateOfIssue,
                DateOfExpiry = x.DateOfExpiry,
                CreatedAt = x.CreatedAt
            }).ToListAsync();

        ApplyRowFlags(d, cert, c, r, await HasOpenRenewalAsync(cert));
        d.CanSubmit = CanSubmit(c, cert, r);
        d.CanApprove = CanActOnPending(c, cert);
        d.CanUpload = d.CanEdit || d.CanApprove;
        d.ApproveLabel = d.CanApprove && pending is not null
            ? ComplianceWorkflow.ApproveLabel(pending.Value, cert.ReqState, cert.ReqCentral, cert.ReqGovernment)
            : null;
        return d;
    }

    /// <summary>Loads one certificate with files and history (no tracking).</summary>
    public Task<ComplianceCertificate?> LoadFullAsync(int id) =>
        _db.ComplianceCertificates.AsNoTracking().Include(x => x.Files).Include(x => x.History)
            .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id);
}
