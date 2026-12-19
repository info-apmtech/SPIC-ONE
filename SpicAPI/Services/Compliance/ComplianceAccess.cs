using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Services.Compliance;

/// <summary>Who is calling: identity, designation, state scope and the approval stages they hold.</summary>
public sealed class ComplianceCaller
{
    public string UserId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsAdmin { get; init; }
    public bool IsComplianceBlocked { get; init; }
    public int? DesignationId { get; init; }
    /// <summary>Claim spic:state_id; 0 = no state.</summary>
    public int StateId { get; init; }
    /// <summary>Claim spic:assigned_state_ids (SpecialAdmin).</summary>
    public IReadOnlyCollection<int> AssignedStateIds { get; init; } = Array.Empty<int>();
    /// <summary>Stages the caller may act on (Admin: all three).</summary>
    public IReadOnlyCollection<ComplianceStage> Stages { get; init; } = Array.Empty<ComplianceStage>();
    public bool IsWatcher { get; init; }
    /// <summary>States the State-stage approver is limited to; empty = all states.</summary>
    public IReadOnlyCollection<int> StateApproverLimit { get; init; } = Array.Empty<int>();
}

/// <summary>
/// Compliance permission, stage and state-scope rules for the API. Page permission logic is the same as
/// UnavailabilityReasonController.HasMasterPermissionAsync; the stage/state rules are in ComplianceWorkflow.
/// </summary>
public sealed class ComplianceAccess
{
    private readonly AppDbContext _db;
    private readonly Dictionary<string, string?> _roleAccessCache = new();

    public ComplianceAccess(AppDbContext db) => _db = db;

    public static string UserIdOf(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? user.FindFirst("sub")?.Value
        ?? user.FindFirst("id")?.Value
        ?? user.Identity?.Name
        ?? "System";

    // Compliance-only privilege. Do not use a username or designation label as a role.
    public static bool IsAdminPrincipal(ClaimsPrincipal user) =>
        HasAuthenticatedRole(user, nameof(AppRole.SpecialAdmin)) ||
        HasAuthenticatedRole(user, ((int)AppRole.SpecialAdmin).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static bool HasAuthenticatedRole(ClaimsPrincipal user, string role) =>
        user.Identities.Where(i => i.IsAuthenticated)
            .SelectMany(i => i.FindAll(i.RoleClaimType))
            .Any(c => string.Equals(c.Value, role, StringComparison.Ordinal));

    internal static bool IsBlockedPrincipal(ClaimsPrincipal user) => !IsAdminPrincipal(user) &&
        (HasAuthenticatedRole(user, "Admin") || HasAuthenticatedRole(user, "SuperAdmin"));

    private static List<int> ParseIds(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? new List<int>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Select(s => int.TryParse(s, out var n) ? n : 0).Where(n => n > 0).Distinct().ToList();

    public async Task<ComplianceCaller> CallerAsync(ClaimsPrincipal user)
    {
        var userId = UserIdOf(user);
        var isAdmin = IsAdminPrincipal(user);

        var info = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Name, u.UserName, u.DesignationId })
            .FirstOrDefaultAsync();

        var settings = await _db.ComplianceSettings.AsNoTracking()
            .Include(s => s.LimitStates)
            .FirstOrDefaultAsync(s => s.Id == 1);

        var designationId = info?.DesignationId;
        // A deactivated designation grants no approver stage and no watcher status.
        var designationActive = designationId is int did
            && await _db.Designations.AsNoTracking().AnyAsync(d => d.Id == did && d.IsActive);
        var stageDesignationId = designationActive ? designationId : null;
        var stages = new List<ComplianceStage>();
        foreach (var stage in new[] { ComplianceStage.State, ComplianceStage.Central, ComplianceStage.Government })
        {
            if (!IsBlockedPrincipal(user) && ComplianceWorkflow.CanActOnStage(stage, stageDesignationId, isAdmin,
                    settings?.StateApproverDesignationId, settings?.CentralApproverDesignationId,
                    settings?.GovernmentApproverDesignationId))
                stages.Add(stage);
        }

        int.TryParse(user.FindFirst("spic:state_id")?.Value, out var stateId);

        return new ComplianceCaller
        {
            UserId = userId,
            Name = info?.Name ?? info?.UserName ?? user.Identity?.Name ?? userId,
            IsAdmin = isAdmin,
            IsComplianceBlocked = IsBlockedPrincipal(user),
            DesignationId = designationId,
            StateId = stateId,
            AssignedStateIds = ParseIds(user.FindFirst("spic:assigned_state_ids")?.Value),
            Stages = stages,
            IsWatcher = !IsBlockedPrincipal(user) && !isAdmin && stageDesignationId is not null && settings?.WatcherDesignationId == stageDesignationId,
            StateApproverLimit = settings?.LimitStates.Select(s => s.StateId).ToList() ?? new List<int>()
        };
    }

    public async Task<bool> HasPageAsync(ClaimsPrincipal user, PagePermission page, string action)
    {
        if (IsBlockedPrincipal(user)) return false;
        if (IsAdminPrincipal(user)) return true;

        var userId = UserIdOf(user);
        if (!_roleAccessCache.TryGetValue(userId, out var roleAccess))
        {
            var u = await _db.Users.AsNoTracking()
                .Where(x => x.Id == userId)
                .Select(x => new { x.DesignationId })
                .FirstOrDefaultAsync();
            if (u?.DesignationId is int designationId)
            {
                var designation = await _db.Designations.AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Id == designationId && d.IsActive);
                roleAccess = designation?.RoleAccess ?? (designation is null ? null : string.Empty);
            }
            else roleAccess = null;
            _roleAccessCache[userId] = roleAccess;
        }
        if (roleAccess is null) return false;

        if (action == "View") return RoleAccessPermissions.HasPage(roleAccess, page);

        var key = RoleAccessPermissions.KeyFor(page);
        return RoleAccessPermissions.ParseTokens(roleAccess).Any(t =>
            string.Equals(t, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t, $"{key}.{action}", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly PagePermission[] CompliancePages =
    {
        PagePermission.ComplianceDashboard, PagePermission.ComplianceDocumentTypes,
        PagePermission.ComplianceConfiguration, PagePermission.ComplianceCertificates,
        PagePermission.ComplianceApprovals, PagePermission.ComplianceReports
    };

    /// <summary>SpecialAdmin, View on any Compliance page, watcher, or holder of an approver stage.</summary>
    public async Task<bool> HasAnyComplianceAccessAsync(ClaimsPrincipal user)
    {
        if (IsBlockedPrincipal(user)) return false;
        if (IsAdminPrincipal(user)) return true;
        foreach (var p in CompliancePages)
            if (await HasPageAsync(user, p, "View")) return true;
        var caller = await CallerAsync(user);
        return caller.IsWatcher || caller.Stages.Count > 0;
    }

    /// <summary>
    /// One predicate used both for list queries and for single-row checks (CanSee compiles it), so they cannot
    /// drift. Admin and watcher see all. Creation side: own state(s), own certificates, no state; state 0 = all.
    /// Approver side: certificates at, or passed through, a stage the caller holds (State stage limited by state).
    /// </summary>
    private static Expression<Func<ComplianceCertificate, bool>> VisiblePredicate(ComplianceCaller c, bool canEntry)
    {
        if (c.IsComplianceBlocked) return x => false;
        if (c.IsAdmin || c.IsWatcher) return x => true;

        var uid = c.UserId;
        var myStates = c.AssignedStateIds.ToList();
        if (c.StateId > 0) myStates.Add(c.StateId);
        var entryAllStates = canEntry && myStates.Count == 0;
        var limit = c.StateApproverLimit.ToList();

        var entry = canEntry;
        var hasState = c.Stages.Contains(ComplianceStage.State);
        var hasCentral = c.Stages.Contains(ComplianceStage.Central);
        var hasGov = c.Stages.Contains(ComplianceStage.Government);

        return x =>
            (entry && (entryAllStates || x.CreatedByUserId == uid || x.StateId == null || myStates.Contains(x.StateId.Value)))
            || (hasState
                && (limit.Count == 0 || x.StateId == null || limit.Contains(x.StateId.Value))
                && (x.Status == ComplianceStatus.PendingState || x.StateApprovedAt != null || x.RejectedStage == ComplianceStage.State))
            || (hasCentral
                && (x.Status == ComplianceStatus.PendingCentral || x.CentralApprovedAt != null || x.RejectedStage == ComplianceStage.Central))
            || (hasGov
                && (x.Status == ComplianceStatus.PendingGovernment || x.GovernmentApprovedAt != null || x.RejectedStage == ComplianceStage.Government));
    }

    public IQueryable<ComplianceCertificate> VisibleCertificates(ComplianceCaller c, bool canEntry) =>
        _db.ComplianceCertificates.Where(VisiblePredicate(c, canEntry));

    public bool CanSee(ComplianceCaller c, ComplianceCertificate cert, bool canEntry) =>
        VisiblePredicate(c, canEntry).Compile()(cert);

    /// <summary>Active users holding the stage's designation (State stage: none when the state is outside the limit).</summary>
    public async Task<List<string>> ApproverUserIdsAsync(ComplianceStage stage, int? certificateStateId)
    {
        var settings = await _db.ComplianceSettings.AsNoTracking()
            .Include(s => s.LimitStates)
            .FirstOrDefaultAsync(s => s.Id == 1);
        if (settings is null) return new List<string>();

        var designationId = stage switch
        {
            ComplianceStage.State => settings.StateApproverDesignationId,
            ComplianceStage.Central => settings.CentralApproverDesignationId,
            _ => settings.GovernmentApproverDesignationId
        };
        if (designationId is null) return new List<string>();

        if (stage == ComplianceStage.State &&
            !ComplianceWorkflow.StateInScope(certificateStateId, settings.LimitStates.Select(s => s.StateId).ToList()))
            return new List<string>();

        return await ActiveUsersOfDesignationAsync(designationId.Value);
    }

    private async Task<List<string>> ActiveUsersOfDesignationAsync(int designationId)
    {
        if (!await _db.Designations.AsNoTracking().AnyAsync(d => d.Id == designationId && d.IsActive))
            return new List<string>();
        return await _db.Users.AsNoTracking()
            .Where(u => u.DesignationId == designationId && u.IsActive)
            .Select(u => u.Id).ToListAsync();
    }

    public async Task<List<string>> WatcherUserIdsAsync()
    {
        var designationId = await _db.ComplianceSettings.AsNoTracking()
            .Where(s => s.Id == 1).Select(s => s.WatcherDesignationId).FirstOrDefaultAsync();
        if (designationId is null) return new List<string>();
        return await ActiveUsersOfDesignationAsync(designationId.Value);
    }
}
