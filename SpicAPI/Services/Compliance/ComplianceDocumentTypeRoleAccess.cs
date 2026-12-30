using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Services.Compliance;

internal static class ComplianceDocumentTypeRoleAccess
{
    private static readonly AppRole[] MappableRoles =
    {
        AppRole.CorporateAdmin, AppRole.Director, AppRole.AVP, AppRole.SMD,
        AppRole.SMM, AppRole.RM, AppRole.RMD, AppRole.MDO, AppRole.MO,
        AppRole.JMDO, AppRole.SpecialAdmin, AppRole.CommonRole,
        AppRole.MDAdmin, AppRole.MDHOD
    };

    internal static bool HasRole(ClaimsPrincipal user, AppRole role) =>
        user.Identities.Where(i => i.IsAuthenticated)
            .SelectMany(i => i.FindAll(i.RoleClaimType))
            .Any(c => c.Value == role.ToString() ||
                c.Value == ((int)role).ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static IQueryable<int> EndorsementTypeIds(AppDbContext db) =>
        db.ComplianceDocumentTypes.Where(t => t.Name.ToLower() == "new product endorsement").Select(t => t.Id);

    internal static IQueryable<ComplianceDocumentType> ForSelection(
        AppDbContext db, ClaimsPrincipal user, ComplianceCaller caller)
    {
        var query = db.ComplianceDocumentTypes.AsNoTracking().Where(t => t.IsActive);
        if (caller.IsComplianceBlocked || ComplianceAccess.IsBlockedPrincipal(user)) return query.Where(t => false);
        if (caller.IsAdmin) return query;
        var roleIds = RoleIds(user);
        var uid = caller.UserId;
        // A type is selectable through one of the caller's roles or because they are listed on it.
        return query.Where(t => db.CmpDocumentTypeRoles.Any(m =>
            m.DocumentTypeId == t.Id && roleIds.Contains(m.RoleId))
            || db.CmpDocumentTypeEmployees.Any(e => e.DocumentTypeId == t.Id && e.UserId == uid));
    }

    private static int[] RoleIds(ClaimsPrincipal user) =>
        MappableRoles.Where(r => HasRole(user, r)).Select(r => (int)r).ToArray();

    // The original document visibility logic is unchanged for all ordinary document types.
    private static IQueryable<ComplianceCertificate> ExistingRecords(AppDbContext db,
        ClaimsPrincipal user, ComplianceCaller caller, IQueryable<ComplianceCertificate> visible)
    {
        if (caller.IsAdmin) return visible;
        var roleIds = RoleIds(user);
        var states = caller.AssignedStateIds.Concat(new[] { caller.StateId })
            .Where(id => id > 0).Distinct().ToArray();
        var userId = caller.UserId;
        if (states.Length == 0)
            visible = visible.Where(c => c.CreatedByUserId == userId);
        else
            visible = visible.Where(c => (c.StateId.HasValue && states.Contains(c.StateId.Value)) ||
                (!c.StateId.HasValue && c.CreatedByUserId == userId));
        return visible.Where(c => db.CmpDocumentTypeRoles.Any(m =>
            m.DocumentTypeId == c.DocumentTypeId && roleIds.Contains(m.RoleId))
            || db.CmpDocumentTypeEmployees.Any(e => e.DocumentTypeId == c.DocumentTypeId && e.UserId == userId));
    }

    // Shared by certificates, renewal tracking, dashboard and reports.
    internal static IQueryable<ComplianceCertificate> ForRecords(AppDbContext db,
        ClaimsPrincipal user, ComplianceCaller caller, IQueryable<ComplianceCertificate> visible)
    {
        if (caller.IsComplianceBlocked || ComplianceAccess.IsBlockedPrincipal(user)) return visible.Where(c => false);
        if (caller.IsAdmin) return visible;
        var existing = ExistingRecords(db, user, caller, visible);
        var types = EndorsementTypeIds(db);
        var normal = existing.Where(c => !types.Contains(c.DocumentTypeId));
        var endorsements = db.ComplianceCertificates.Where(c => types.Contains(c.DocumentTypeId));

        var states = caller.AssignedStateIds.Concat(new[] { caller.StateId })
            .Where(id => id > 0).Distinct().ToArray();
        if (HasRole(user, AppRole.SMM))
        {
            // SMM is state scoped.
            if (states.Length == 0) return normal;
            var assigned = endorsements.Where(c => c.StateId.HasValue && states.Contains(c.StateId.Value));
            assigned = assigned.Where(c => c.Status == ComplianceStatus.DirectPending ||
                    c.Status == ComplianceStatus.DirectInProcess || c.Status == ComplianceStatus.Approved);
            return normal.Union(assigned);
        }
        // All other roles retain their existing document-role, creator and state restrictions.
        return existing;
    }

    internal static Task<bool> CanSelectAsync(AppDbContext db, ClaimsPrincipal user,
        ComplianceCaller caller, int typeId) =>
        ForSelection(db, user, caller).AnyAsync(t => t.Id == typeId);
}
