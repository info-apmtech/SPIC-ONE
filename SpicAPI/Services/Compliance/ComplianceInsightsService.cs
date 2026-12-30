using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Services.Compliance;

/// <summary>
/// Query code behind the Compliance dashboard, reports and notifications list. Every certificate query starts from
/// ComplianceAccess.VisibleCertificates; dashboard and report queries additionally apply document-role and State restrictions. Validity uses
/// ComplianceCertificateService.FilterValidity (the SQL form of ComplianceWorkflow.ValidityOf).
/// </summary>
public sealed class ComplianceInsightsService
{
    public const string ViewManagement = "management";
    public const string ViewApprover = "approver";
    public const string ViewCreator = "creator";
    public const int ReportRowCap = 5000;
    private const int QueueCap = 50;
    private const int ListCap = 10;

    private static readonly ComplianceStage[] Stages = { ComplianceStage.State, ComplianceStage.Central, ComplianceStage.Government };

    private readonly AppDbContext _db;
    private readonly ComplianceAccess _access;
    private readonly ComplianceCertificateService _svc;

    public ComplianceInsightsService(AppDbContext db, ComplianceAccess access, ComplianceCertificateService svc)
    {
        _db = db;
        _access = access;
        _svc = svc;
    }

    // ---------------------------------------------------------------- notifications

    /// <summary>
    /// A stored time (DateTime.Now of this server, timestamp without time zone) as an unambiguous UTC instant, sent
    /// with a "Z" so the app's "5 min ago" does not have to guess the server's clock (Azure runs in UTC).
    /// </summary>
    public static DateTime ServerTimeToUtc(DateTime stored) =>
        DateTime.SpecifyKind(stored, DateTimeKind.Local).ToUniversalTime();

    private static CmpNotificationDto Map(ComplianceNotification n) => new()
    {
        Id = n.Id,
        Title = n.Title,
        Message = n.Message,
        CertificateId = n.CertificateId,
        Type = n.Type,
        CreatedAt = ServerTimeToUtc(n.CreatedAt),
        ReadAt = n.ReadAt,
        IsRead = n.ReadAt != null
    };

    public async Task<CmpPaged<CmpNotificationDto>> NotificationsAsync(string userId, bool unreadOnly, int? page, int? pageSize)
    {
        var size = ComplianceCertificateService.NormalisePageSize(pageSize);
        var p = page is null or < 1 ? 1 : page.Value;
        var q = _db.ComplianceNotifications.AsNoTracking().Where(n => n.TargetUserId == userId);
        if (unreadOnly) q = q.Where(n => n.ReadAt == null);
        var total = await q.CountAsync();
        var rows = await q.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Skip((p - 1) * size).Take(size).ToListAsync();
        return new CmpPaged<CmpNotificationDto> { Items = rows.Select(Map).ToList(), Total = total, Page = p, PageSize = size };
    }

    public Task<int> UnreadCountAsync(string userId) =>
        _db.ComplianceNotifications.CountAsync(n => n.TargetUserId == userId && n.ReadAt == null);

    /// <summary>Marks the caller's own notification read; null when it is not theirs (or does not exist).</summary>
    public async Task<CmpNotificationDto?> MarkReadAsync(string userId, int id)
    {
        var n = await _db.ComplianceNotifications.FirstOrDefaultAsync(x => x.Id == id && x.TargetUserId == userId);
        if (n is null) return null;
        if (n.ReadAt is null)
        {
            n.ReadAt = DateTime.Now;
            await _db.SaveChangesAsync();
        }
        return Map(n);
    }

    public Task<int> MarkAllReadAsync(string userId)
    {
        var now = DateTime.Now;
        return _db.ComplianceNotifications.Where(n => n.TargetUserId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now));
    }

    // ---------------------------------------------------------------- dashboard entitlement

    /// <summary>Views the caller may open, in default order: management, approver, creator.</summary>
    public static List<string> AvailableViews(ComplianceCaller c, CmpRights r)
    {
        var views = new List<string>();
        if (c.IsComplianceBlocked) return views;
        if (c.IsAdmin || c.IsWatcher) views.Add(ViewManagement);
        if (c.IsAdmin || c.Stages.Count > 0) views.Add(ViewApprover);
        if (r.EditRight) views.Add(ViewCreator);
        return views;
    }

    // ---------------------------------------------------------------- dashboard

    private static DateTime MonthStart(DateOnly today) => new DateTime(today.Year, today.Month, 1);

    private static IQueryable<ComplianceCertificate> Pending(IQueryable<ComplianceCertificate> q) =>
        q.Where(x => x.Status == ComplianceStatus.PendingState || x.Status == ComplianceStatus.PendingCentral
                     || x.Status == ComplianceStatus.PendingGovernment);

    /// <summary>Pending at a stage the caller holds (State only inside the caller's state limit, Admin unlimited).</summary>
    private static IQueryable<ComplianceCertificate> PendingForMe(IQueryable<ComplianceCertificate> q, ComplianceCaller c, ComplianceStage? only = null)
    {
        var stages = c.Stages.Where(s => only is null || s == only).ToList();
        var statuses = stages.Select(s => ComplianceWorkflow.StatusFor(s)).ToList();
        q = q.Where(x => statuses.Contains(x.Status));
        if (stages.Contains(ComplianceStage.State) && !c.IsAdmin && c.StateApproverLimit.Count > 0)
        {
            var limit = c.StateApproverLimit.ToList();
            q = q.Where(x => x.Status != ComplianceStatus.PendingState || x.StateId == null || limit.Contains(x.StateId.Value));
        }
        return q;
    }

    private async Task<Dictionary<int, string>> TypeNamesAsync(IEnumerable<int> ids)
    {
        var list = ids.Distinct().ToList();
        return list.Count == 0 ? new() : await _db.ComplianceDocumentTypes.AsNoTracking().Where(t => list.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name);
    }

    private async Task<Dictionary<int, string>> StateNamesAsync(IEnumerable<int> ids)
    {
        var list = ids.Distinct().ToList();
        return list.Count == 0 ? new() : await _db.States.AsNoTracking().Where(s => list.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.StateName);
    }

    private static string? Name(Dictionary<int, string> d, int? id) => id is int i && d.TryGetValue(i, out var v) ? v : null;

    /// <summary>Dashboard for one view; the caller must already be entitled to it.</summary>
    public async Task<CmpDashboardDto> DashboardAsync(string view, ComplianceCaller caller, CmpRights rights, int? stateId, int? typeId, ClaimsPrincipal user, ComplianceValidity? validity = null)
    {
        var today = ComplianceCertificateService.Today();
        var todayStart = today.ToDateTime(TimeOnly.MinValue);
        IQueryable<ComplianceCertificate> scope = VisibleScopedCertificates(caller, rights, user)
            .Where(x => x.Status != ComplianceStatus.Draft || x.CreatedByUserId == caller.UserId);
        if (stateId is > 0) scope = scope.Where(x => x.StateId == stateId);
        if (typeId is > 0) scope = scope.Where(x => x.DocumentTypeId == typeId);

        // The validity filter narrows the validity-based parts (cards, health, month series, attention, state-wise);
        // pending / rejected / funnel / queue / activity keep the unfiltered scope.
        IQueryable<ComplianceCertificate> Rated(IQueryable<ComplianceCertificate> q) =>
            validity is null ? q : ComplianceCertificateService.FilterValidity(q, validity.Value, today);

        var dto = new CmpDashboardDto { View = view, AvailableViews = AvailableViews(caller, rights) };
        var uid = caller.UserId;

        if (view == ViewApprover)
        {
            await FillApproverAsync(dto, scope, caller, today);
            return dto;
        }

        var isCreator = view == ViewCreator;
        if (isCreator) scope = scope.Where(x => x.CreatedByUserId == uid);
        var rated = Rated(scope);

        var total = await rated.CountAsync(x => x.Status == ComplianceStatus.Approved && x.IsCurrent);
        var valid = await ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.Valid, today).CountAsync();
        var soon = await ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.ExpiringSoon, today).CountAsync();
        var expired = await ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.Expired, today).CountAsync();
        var pending = await Pending(scope).CountAsync();

        dto.Health = new CmpHealthDto { Valid = valid, ExpiringSoon = soon, Expired = expired, Pending = pending };
        dto.Cards.Add(new CmpCardDto { Key = "total", Label = isCreator ? "My certificates" : "Total certificates", Value = total });
        dto.Cards.Add(new CmpCardDto { Key = "valid", Label = "Valid", Value = valid });
        dto.Cards.Add(new CmpCardDto { Key = "expiringSoon", Label = "Expiring soon", Value = soon });
        dto.Cards.Add(new CmpCardDto { Key = "expired", Label = "Expired", Value = expired });
        dto.Cards.Add(new CmpCardDto { Key = "pending", Label = "Pending approval", Value = pending });
        if (isCreator)
            dto.Cards.Add(new CmpCardDto
            {
                Key = "rejected",
                Label = "Rejected - needs my action",
                Value = await scope.CountAsync(x => x.Status == ComplianceStatus.Rejected)
            });

        dto.ExpiryByMonth = await ExpiryByMonthAsync(rated, today);
        dto.Attention = await AttentionAsync(rated, caller, today, isCreator && rights.Entry);
        dto.RecentActivity = await RecentActivityAsync(scope, null);

        if (!isCreator)
        {
            var byStage = await Pending(scope).GroupBy(x => x.Status).Select(g => new { Status = g.Key, N = g.Count() }).ToListAsync();
            dto.PendingByStage = Stages.Select(s => new CmpStageCountDto
            {
                Stage = s,
                Count = byStage.Where(b => ComplianceWorkflow.StageOf(b.Status) == s).Sum(b => b.N)
            }).ToList();
            dto.PendingByType = await PendingByTypeAsync(Pending(scope));
            dto.StateWise = await StateWiseAsync(scope, rated, today);
        }
        return dto;
    }

    private async Task FillApproverAsync(CmpDashboardDto dto, IQueryable<ComplianceCertificate> scope, ComplianceCaller c, DateOnly today)
    {
        foreach (var s in Stages.Where(x => c.Stages.Contains(x)))
            dto.Cards.Add(new CmpCardDto
            {
                Key = "pending" + s,
                Label = $"Pending with me - {s}",
                Value = await PendingForMe(scope, c, s).CountAsync()
            });

        var monthStart = MonthStart(today);
        var uid = c.UserId;
        async Task<int> DecisionsAsync(ComplianceHistoryAction action) =>
            await _db.ComplianceCertificateHistories.CountAsync(h => h.ByUserId == uid && h.Action == action && h.At >= monthStart
                                                                   && scope.Any(x => x.Id == h.CertificateId));
        dto.Cards.Add(new CmpCardDto { Key = "approvedThisMonth", Label = "Approved by me this month", Value = await DecisionsAsync(ComplianceHistoryAction.Approved) });
        dto.Cards.Add(new CmpCardDto { Key = "rejectedThisMonth", Label = "Rejected by me this month", Value = await DecisionsAsync(ComplianceHistoryAction.Rejected) });

        var mine = PendingForMe(scope, c);
        var oldest = await mine.OrderBy(x => x.SubmittedAt ?? x.CreatedAt).Select(x => new { x.Id, Since = x.SubmittedAt ?? x.CreatedAt }).FirstOrDefaultAsync();
        dto.Cards.Add(new CmpCardDto
        {
            Key = "oldestPendingDays",
            Label = "Oldest pending (days)",
            Value = oldest is null ? 0 : Math.Max(0, today.DayNumber - DateOnly.FromDateTime(oldest.Since).DayNumber)
        });

        var rows = await mine.OrderBy(x => x.SubmittedAt ?? x.CreatedAt).ThenBy(x => x.Id).Take(QueueCap).ToListAsync();
        var types = await TypeNamesAsync(rows.Select(r => r.DocumentTypeId));
        var states = await StateNamesAsync(rows.Where(r => r.StateId != null).Select(r => r.StateId!.Value));
        var users = await UserNamesAsync(rows.Select(r => r.CreatedByUserId));
        dto.Queue = rows.Select(r =>
        {
            var since = r.SubmittedAt ?? r.CreatedAt;
            return new CmpQueueItemDto
            {
                CertificateId = r.Id,
                VersionNo = r.VersionNo,
                IsRenewal = r.IsRenewal,
                DocumentTypeName = Name(types, r.DocumentTypeId) ?? string.Empty,
                StateName = Name(states, r.StateId),
                EntityName = r.EntityName,
                Stage = ComplianceWorkflow.StageOf(r.Status)!.Value,
                SubmittedAt = r.SubmittedAt,
                AgeDays = Math.Max(0, today.DayNumber - DateOnly.FromDateTime(since).DayNumber),
                DateOfExpiry = r.DateOfExpiry,
                CreatedByName = users.GetValueOrDefault(r.CreatedByUserId)
            };
        }).ToList();

        dto.PendingByType = await PendingByTypeAsync(mine);
        dto.RecentActivity = await RecentActivityAsync(scope, uid, decisionsOnly: true);
    }

    private async Task<Dictionary<string, string>> UserNamesAsync(IEnumerable<string> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return new();
        return (await _db.Users.AsNoTracking().Where(u => list.Contains(u.Id)).Select(u => new { u.Id, u.Name, u.UserName }).ToListAsync())
            .ToDictionary(u => u.Id, u => u.Name ?? u.UserName ?? u.Id);
    }

    private async Task<List<CmpTypeCountDto>> PendingByTypeAsync(IQueryable<ComplianceCertificate> pending)
    {
        var groups = await pending.GroupBy(x => x.DocumentTypeId).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync();
        var names = await TypeNamesAsync(groups.Select(g => g.Id));
        return groups.Select(g => new CmpTypeCountDto { DocumentTypeId = g.Id, Name = Name(names, g.Id) ?? string.Empty, Count = g.N })
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name).ToList();
    }

    /// <summary>Next 6 calendar months starting with the current India month: current Approved certificates expiring in each.</summary>
    private static async Task<List<CmpMonthCountDto>> ExpiryByMonthAsync(IQueryable<ComplianceCertificate> scope, DateOnly today)
    {
        var first = MonthStart(today);
        var end = first.AddMonths(6);
        var todayStart = today.ToDateTime(TimeOnly.MinValue);
        // The first bucket starts today, so certificates that expired earlier this month are not counted.
        var dates = await scope.Where(x => x.Status == ComplianceStatus.Approved && x.IsCurrent && x.DateOfExpiry != null
                                           && x.DateOfExpiry >= todayStart && x.DateOfExpiry < end)
            .Select(x => x.DateOfExpiry!.Value).ToListAsync();
        return Enumerable.Range(0, 6).Select(i =>
        {
            var m = first.AddMonths(i);
            return new CmpMonthCountDto
            {
                Year = m.Year,
                Month = m.Month,
                Label = m.ToString("MMM yyyy"),
                Count = dates.Count(d => d.Year == m.Year && d.Month == m.Month)
            };
        }).ToList();
    }

    private async Task<List<CmpStateWiseDto>> StateWiseAsync(IQueryable<ComplianceCertificate> scope, IQueryable<ComplianceCertificate> rated, DateOnly today)
    {
        async Task<Dictionary<int, int>> Group(IQueryable<ComplianceCertificate> q) =>
            (await q.GroupBy(x => x.StateId ?? 0).Select(g => new { g.Key, N = g.Count() }).ToListAsync()).ToDictionary(g => g.Key, g => g.N);

        var valid = await Group(ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.Valid, today));
        var soon = await Group(ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.ExpiringSoon, today));
        var expired = await Group(ComplianceCertificateService.FilterValidity(rated, ComplianceValidity.Expired, today));
        var pending = await Group(Pending(scope));
        var ids = valid.Keys.Concat(soon.Keys).Concat(expired.Keys).Concat(pending.Keys).Distinct().ToList();
        var names = await StateNamesAsync(ids.Where(i => i > 0));
        return ids.Select(i => new CmpStateWiseDto
        {
            StateId = i == 0 ? null : i,
            StateName = i == 0 ? "No state" : Name(names, i) ?? $"State {i}",
            Valid = valid.GetValueOrDefault(i),
            ExpiringSoon = soon.GetValueOrDefault(i),
            Expired = expired.GetValueOrDefault(i),
            Pending = pending.GetValueOrDefault(i)
        }).OrderBy(x => x.StateId == null).ThenBy(x => x.StateName).ToList();
    }

    /// <summary>Expired, then expiring soon (both most urgent first), then my rejected certificates; top 10.</summary>
    private async Task<List<CmpAttentionDto>> AttentionAsync(IQueryable<ComplianceCertificate> scope, ComplianceCaller c, DateOnly today,
        bool canRenew)
    {
        var uid = c.UserId;
        var expired = await ComplianceCertificateService.FilterValidity(scope, ComplianceValidity.Expired, today)
            .OrderBy(x => x.DateOfExpiry).ThenBy(x => x.Id).Take(ListCap).ToListAsync();
        var soon = await ComplianceCertificateService.FilterValidity(scope, ComplianceValidity.ExpiringSoon, today)
            .OrderBy(x => x.DateOfExpiry).ThenBy(x => x.Id).Take(ListCap).ToListAsync();
        var rejected = await scope.Where(x => x.Status == ComplianceStatus.Rejected && x.CreatedByUserId == uid)
            .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt).ThenBy(x => x.Id).Take(ListCap).ToListAsync();

        var ordered = expired.Select(x => (x, "Expired")).Concat(soon.Select(x => (x, "ExpiringSoon")))
            .Concat(rejected.Select(x => (x, "Rejected"))).Take(ListCap).ToList();
        var types = await TypeNamesAsync(ordered.Select(o => o.x.DocumentTypeId));
        var states = await StateNamesAsync(ordered.Where(o => o.x.StateId != null).Select(o => o.x.StateId!.Value));
        var groups = ordered.Select(o => o.x.CertificateGroupId).Distinct().ToList();
        var openVersions = groups.Count == 0 ? new() : await _db.ComplianceCertificates.AsNoTracking()
            .Where(x => groups.Contains(x.CertificateGroupId) && x.Status != ComplianceStatus.Approved)
            .Select(x => new { x.CertificateGroupId, x.VersionNo }).ToListAsync();
        return ordered.Select(o => new CmpAttentionDto
        {
            CertificateId = o.x.Id,
            Kind = o.Item2,
            DocumentTypeName = Name(types, o.x.DocumentTypeId) ?? string.Empty,
            StateName = Name(states, o.x.StateId),
            EntityName = o.x.EntityName,
            DateOfExpiry = o.x.DateOfExpiry,
            DaysLeft = ComplianceWorkflow.DaysLeft(o.x.DateOfExpiry, today),
            Status = o.x.Status,
            RejectionReason = o.Item2 == "Rejected" ? o.x.RejectionReason : null,
            CanRenew = canRenew && o.Item2 != "Rejected"
                       && ComplianceWorkflow.CanRenew(o.x.Status, o.x.IsCurrent, openVersions.Any(v => v.CertificateGroupId == o.x.CertificateGroupId && v.VersionNo > o.x.VersionNo))
        }).ToList();
    }

    private static readonly ComplianceHistoryAction[] DecisionActions =
        { ComplianceHistoryAction.Approved, ComplianceHistoryAction.Rejected };

    private static readonly ComplianceHistoryAction[] ActivityActions =
    {
        ComplianceHistoryAction.Submitted, ComplianceHistoryAction.Resubmitted, ComplianceHistoryAction.Approved,
        ComplianceHistoryAction.Rejected, ComplianceHistoryAction.Completed, ComplianceHistoryAction.RenewalStarted
    };

    private async Task<List<CmpActivityDto>> RecentActivityAsync(IQueryable<ComplianceCertificate> scope, string? byUserId, bool decisionsOnly = false)
    {
        var actions = decisionsOnly ? DecisionActions : ActivityActions;
        var q = _db.ComplianceCertificateHistories.AsNoTracking()
            .Where(h => actions.Contains(h.Action) && scope.Any(x => x.Id == h.CertificateId));
        if (byUserId is not null) q = q.Where(h => h.ByUserId == byUserId);
        var rows = await q.OrderByDescending(h => h.At).ThenByDescending(h => h.Id).Take(ListCap).ToListAsync();
        if (rows.Count == 0) return new();

        var ids = rows.Select(r => r.CertificateId).Distinct().ToList();
        var certs = await _db.ComplianceCertificates.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.DocumentTypeId, x.StateId }).ToDictionaryAsync(x => x.Id);
        var types = await TypeNamesAsync(certs.Values.Select(v => v.DocumentTypeId));
        var states = await StateNamesAsync(certs.Values.Where(v => v.StateId != null).Select(v => v.StateId!.Value));
        return rows.Select(h =>
        {
            certs.TryGetValue(h.CertificateId, out var c);
            return new CmpActivityDto
            {
                CertificateId = h.CertificateId,
                DocumentTypeName = c is null ? string.Empty : Name(types, c.DocumentTypeId) ?? string.Empty,
                StateName = c is null ? null : Name(states, c.StateId),
                Action = h.Action,
                Stage = h.Stage,
                Comments = h.Comments,
                ByName = h.ByName,
                At = ServerTimeToUtc(h.At)
            };
        }).ToList();
    }

    // ---------------------------------------------------------------- reports

    // Same authorization boundary as Certificates and direct Renewal Tracking.
    private IQueryable<ComplianceCertificate> VisibleScopedCertificates(ComplianceCaller caller, CmpRights rights, ClaimsPrincipal user) =>
        ComplianceDocumentTypeRoleAccess.ForRecords(_db, user, caller,
            _access.VisibleCertificates(caller, rights.EditRight)).AsNoTracking();

    /// <summary>Visible, submitted certificates (no drafts) narrowed by the common report filters.</summary>
    public IQueryable<ComplianceCertificate> ReportScope(ComplianceCaller caller, CmpRights rights, CmpReportFilter f, DateOnly today, ClaimsPrincipal user)
    {
        var q = VisibleScopedCertificates(caller, rights, user)
            .Where(x => x.Status != ComplianceStatus.Draft);
        if (f.StateId is > 0) q = q.Where(x => x.StateId == f.StateId);
        if (f.TypeId is > 0) q = q.Where(x => x.DocumentTypeId == f.TypeId);
        if (f.Status is not null) q = q.Where(x => x.Status == f.Status);
        if (!string.IsNullOrWhiteSpace(f.CreatedBy)) { var by = f.CreatedBy.Trim(); q = q.Where(x => x.CreatedByUserId == by); }
        if (f.Validity is not null) q = ComplianceCertificateService.FilterValidity(q, f.Validity.Value, today);

        var onIssue = string.Equals(f.DateBasis, "issue", StringComparison.OrdinalIgnoreCase);
        if (f.DateFrom is not null)
        {
            var from = f.DateFrom.Value.Date;
            q = onIssue ? q.Where(x => x.DateOfIssue >= from) : q.Where(x => x.DateOfExpiry >= from);
        }
        if (f.DateTo is not null)
        {
            var before = f.DateTo.Value.Date.AddDays(1);
            q = onIssue ? q.Where(x => x.DateOfIssue < before) : q.Where(x => x.DateOfExpiry < before);
        }
        return q;
    }

    public static string? ValidateFilter(CmpReportFilter f)
    {
        if (f.DateBasis is not null && !new[] { "issue", "expiry" }.Contains(f.DateBasis.Trim().ToLowerInvariant()))
            return "Date basis must be issue or expiry.";
        if (f.DateFrom is not null && f.DateTo is not null && f.DateTo.Value.Date < f.DateFrom.Value.Date)
            return "The end date cannot be before the start date.";
        return null;
    }

    private static async Task<(List<T> Rows, bool Truncated)> CappedAsync<T>(IQueryable<T> q)
    {
        var rows = await q.Take(ReportRowCap + 1).ToListAsync();
        var truncated = rows.Count > ReportRowCap;
        if (truncated) rows.RemoveAt(rows.Count - 1);
        return (rows, truncated);
    }

    private async Task<List<CmpReportRowDto>> MapRowsAsync(List<ComplianceCertificate> certs, DateOnly today)
    {
        var n = await _svc.NamesAsync(certs);
        return certs.Select(c => new CmpReportRowDto
        {
            Id = c.Id,
            CertificateGroupId = c.CertificateGroupId,
            VersionNo = c.VersionNo,
            IsRenewal = c.IsRenewal,
            IsCurrent = c.IsCurrent,
            DocumentTypeName = ComplianceCertificateService.NameOf(n.Types, c.DocumentTypeId) ?? string.Empty,
            StateName = ComplianceCertificateService.NameOf(n.States, c.StateId),
            RegionName = ComplianceCertificateService.NameOf(n.Regions, c.RegionId),
            HeadquarterName = ComplianceCertificateService.NameOf(n.Hqs, c.HeadquarterId),
            EntityName = c.EntityName,
            EntityCode = c.EntityCode,
            EntityCompany = c.EntityCompany,
            SpecialtyName = ComplianceCertificateService.NamesOf(n.Specialties, c.SpecialtyIds),
            FertilizerName = ComplianceCertificateService.NamesOf(n.Fertilizers, c.FertilizerProductIds),
            DateOfIssue = c.DateOfIssue,
            DateOfExpiry = c.DateOfExpiry,
            ReminderDays = c.ReminderDays,
            Status = c.Status,
            PendingStage = ComplianceWorkflow.StageOf(c.Status),
            Validity = ComplianceWorkflow.ValidityOf(c.Status, c.IsCurrent, c.DateOfExpiry, c.ReminderDays, today),
            DaysLeft = ComplianceWorkflow.DaysLeft(c.DateOfExpiry, today),
            SubmittedAt = c.SubmittedAt,
            CreatedByUserId = c.CreatedByUserId,
            CreatedByName = c.CreatedByName ?? n.Users.GetValueOrDefault(c.CreatedByUserId),
            Remarks = c.Remarks
        }).ToList();
    }

    private static Dictionary<string, double> RowTotals(List<CmpReportRowDto> rows) => new()
    {
        ["total"] = rows.Count,
        ["valid"] = rows.Count(r => r.Validity == ComplianceValidity.Valid),
        ["expiringSoon"] = rows.Count(r => r.Validity == ComplianceValidity.ExpiringSoon),
        ["expired"] = rows.Count(r => r.Validity == ComplianceValidity.Expired),
        ["pending"] = rows.Count(r => r.PendingStage != null),
        ["rejected"] = rows.Count(r => r.Status == ComplianceStatus.Rejected)
    };

    /// <summary>All submitted certificates; "latest" hides older approved versions that a renewal replaced, "all" keeps them.</summary>
    public async Task<CmpReportDto<CmpReportRowDto>> RegisterAsync(ComplianceCaller caller, CmpRights rights, CmpReportFilter f, bool allVersions, ClaimsPrincipal user)
    {
        var today = ComplianceCertificateService.Today();
        var q = ReportScope(caller, rights, f, today, user);
        if (!allVersions) q = q.Where(x => x.IsCurrent || x.Status != ComplianceStatus.Approved);
        var (certs, truncated) = await CappedAsync(q.OrderBy(x => x.DocumentTypeId).ThenBy(x => x.CertificateGroupId).ThenByDescending(x => x.VersionNo));
        var rows = await MapRowsAsync(certs, today);
        return new CmpReportDto<CmpReportRowDto> { Rows = rows, Total = rows.Count, Truncated = truncated, Totals = RowTotals(rows) };
    }

    /// <summary>Current approved certificates that expired, or expire within 30 / 60 / 90 days; soonest first.</summary>
    public async Task<CmpReportDto<CmpReportRowDto>> ExpiryAsync(ComplianceCaller caller, CmpRights rights, CmpReportFilter f, string window, ClaimsPrincipal user)
    {
        var today = ComplianceCertificateService.Today();
        var todayStart = today.ToDateTime(TimeOnly.MinValue);
        var q = ReportScope(caller, rights, f, today, user).Where(x => x.Status == ComplianceStatus.Approved && x.IsCurrent && x.DateOfExpiry != null);
        if (window == "expired") q = q.Where(x => x.DateOfExpiry < todayStart);
        else
        {
            var end = todayStart.AddDays(int.Parse(window) + 1);
            q = q.Where(x => x.DateOfExpiry >= todayStart && x.DateOfExpiry < end);
        }
        var (certs, truncated) = await CappedAsync(q.OrderBy(x => x.DateOfExpiry).ThenBy(x => x.Id));
        var rows = await MapRowsAsync(certs, today);
        return new CmpReportDto<CmpReportRowDto> { Rows = rows, Total = rows.Count, Truncated = truncated, Totals = RowTotals(rows) };
    }

    /// <summary>Per completed (Approved) version: days spent at each required stage, and in total from submission (latest round).</summary>
    public async Task<CmpReportDto<CmpTurnaroundRowDto>> TurnaroundAsync(ComplianceCaller caller, CmpRights rights, CmpReportFilter f, ClaimsPrincipal user)
    {
        var today = ComplianceCertificateService.Today();
        var q = ReportScope(caller, rights, f, today, user).Where(x => x.Status == ComplianceStatus.Approved && x.SubmittedAt != null);
        var (certs, truncated) = await CappedAsync(q.OrderByDescending(x => x.SubmittedAt).ThenByDescending(x => x.Id));
        var n = await _svc.NamesAsync(certs);

        static double? Days(DateTime from, DateTime? to) => to is null ? null : Math.Round(Math.Max(0, (to.Value - from).TotalDays), 1);
        // Days spent at a stage = from the previous required stage's approval (the first one: from submission).
        var rows = certs.Select(c =>
        {
            var sub = c.SubmittedAt!.Value;
            var last = new[] { c.StateApprovedAt, c.CentralApprovedAt, c.GovernmentApprovedAt }.Where(d => d != null).Max();
            return new CmpTurnaroundRowDto
            {
                Id = c.Id,
                CertificateGroupId = c.CertificateGroupId,
                VersionNo = c.VersionNo,
                IsRenewal = c.IsRenewal,
                DocumentTypeName = ComplianceCertificateService.NameOf(n.Types, c.DocumentTypeId) ?? string.Empty,
                StateName = ComplianceCertificateService.NameOf(n.States, c.StateId),
                EntityName = c.EntityName,
                SubmittedAt = sub,
                CompletedAt = last ?? sub,
                StateDays = Days(sub, c.StateApprovedAt),
                CentralDays = Days(c.StateApprovedAt ?? sub, c.CentralApprovedAt),
                GovernmentDays = Days(c.CentralApprovedAt ?? c.StateApprovedAt ?? sub, c.GovernmentApprovedAt),
                TotalDays = Days(sub, last ?? sub) ?? 0
            };
        }).ToList();

        double Avg(IEnumerable<double?> v) { var l = v.Where(x => x != null).Select(x => x!.Value).ToList(); return l.Count == 0 ? 0 : Math.Round(l.Average(), 1); }
        return new CmpReportDto<CmpTurnaroundRowDto>
        {
            Rows = rows,
            Total = rows.Count,
            Truncated = truncated,
            Totals = new()
            {
                ["total"] = rows.Count,
                ["avgTotalDays"] = Avg(rows.Select(r => (double?)r.TotalDays)),
                ["avgStateDays"] = Avg(rows.Select(r => r.StateDays)),
                ["avgCentralDays"] = Avg(rows.Select(r => r.CentralDays)),
                ["avgGovernmentDays"] = Avg(rows.Select(r => r.GovernmentDays))
            }
        };
    }

    /// <summary>Every submitted renewal version with the expiry it replaces.</summary>
    public async Task<CmpReportDto<CmpRenewalRowDto>> RenewalsAsync(ComplianceCaller caller, CmpRights rights, CmpReportFilter f, ClaimsPrincipal user)
    {
        var today = ComplianceCertificateService.Today();
        var q = ReportScope(caller, rights, f, today, user).Where(x => x.IsRenewal);
        var (certs, truncated) = await CappedAsync(q.OrderByDescending(x => x.SubmittedAt ?? x.CreatedAt).ThenByDescending(x => x.Id));
        var n = await _svc.NamesAsync(certs);
        var prevIds = certs.Where(c => c.PreviousVersionId != null).Select(c => c.PreviousVersionId!.Value).Distinct().ToList();
        var prevExpiry = prevIds.Count == 0 ? new Dictionary<int, DateTime?>()
            : await VisibleScopedCertificates(caller, rights, user).Where(x => prevIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.DateOfExpiry);

        var rows = certs.Select(c => new CmpRenewalRowDto
        {
            Id = c.Id,
            CertificateGroupId = c.CertificateGroupId,
            VersionNo = c.VersionNo,
            PreviousVersionId = c.PreviousVersionId,
            DocumentTypeName = ComplianceCertificateService.NameOf(n.Types, c.DocumentTypeId) ?? string.Empty,
            StateName = ComplianceCertificateService.NameOf(n.States, c.StateId),
            EntityName = c.EntityName,
            PreviousExpiry = c.PreviousVersionId is int p && prevExpiry.TryGetValue(p, out var pe) ? pe : null,
            DateOfIssue = c.DateOfIssue,
            DateOfExpiry = c.DateOfExpiry,
            Status = c.Status,
            IsCurrent = c.IsCurrent,
            SubmittedAt = c.SubmittedAt,
            CompletedAt = c.Status == ComplianceStatus.Approved
                ? new[] { c.StateApprovedAt, c.CentralApprovedAt, c.GovernmentApprovedAt }.Where(d => d != null).Max() ?? c.SubmittedAt
                : null,
            CreatedByUserId = c.CreatedByUserId,
            CreatedByName = c.CreatedByName ?? n.Users.GetValueOrDefault(c.CreatedByUserId)
        }).ToList();
        return new CmpReportDto<CmpRenewalRowDto>
        {
            Rows = rows,
            Total = rows.Count,
            Truncated = truncated,
            Totals = new()
            {
                ["total"] = rows.Count,
                ["approved"] = rows.Count(r => r.Status == ComplianceStatus.Approved),
                ["pending"] = rows.Count(r => r.Status is ComplianceStatus.PendingState or ComplianceStatus.PendingCentral or ComplianceStatus.PendingGovernment),
                ["rejected"] = rows.Count(r => r.Status == ComplianceStatus.Rejected)
            }
        };
    }
}
