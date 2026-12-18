using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SpicAPI.Services.Compliance;

// Shared document type mapping for new selections and certificate record visibility.
internal static class ComplianceDocumentTypeRoleAccess
{
    private static readonly AppRole[] MappableRoles =
    {
        AppRole.CorporateAdmin, AppRole.Director, AppRole.AVP, AppRole.SMD,
        AppRole.SMM, AppRole.RM, AppRole.RMD, AppRole.MDO, AppRole.MO,
        AppRole.JMDO, AppRole.SpecialAdmin, AppRole.CommonRole,
        AppRole.MDAdmin, AppRole.MDHOD
    };

    internal static IQueryable<ComplianceDocumentType> ForSelection(
        AppDbContext db, ClaimsPrincipal user, ComplianceCaller caller)
    {
        var query = db.ComplianceDocumentTypes.AsNoTracking().Where(t => t.IsActive);
        if (caller.IsAdmin) return query;

        var roleIds = RoleIds(user);
        if (roleIds.Length == 0) return query.Where(t => false);
        return query.Where(t => db.CmpDocumentTypeRoles.Any(m =>
            m.DocumentTypeId == t.Id && roleIds.Contains(m.RoleId)));
    }

    private static int[] RoleIds(ClaimsPrincipal user)
    {
        // Use only authenticated identities' configured role claims, never request data.
        // Supports the existing AppRole name or its integer value in the role claim.
        var claims = user.Identities.Where(i => i.IsAuthenticated)
            .SelectMany(i => i.FindAll(i.RoleClaimType)).Select(c => c.Value).ToHashSet();
        return MappableRoles.Where(r => claims.Contains(r.ToString()) ||
            claims.Contains(((int)r).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Select(r => (int)r).ToArray();
    }

    // Preserve the existing access predicate, then narrow it by employee state and document role.
    // Inactive types are included here so historical certificates are not hidden merely by deactivation.
    internal static IQueryable<ComplianceCertificate> ForRecords(AppDbContext db,
        ClaimsPrincipal user, ComplianceCaller caller, IQueryable<ComplianceCertificate> visible)
    {
        if (caller.IsAdmin) return visible;
        var roleIds = RoleIds(user);
        if (roleIds.Length == 0) return visible.Where(c => false);
        var states = caller.AssignedStateIds.Concat(new[] { caller.StateId })
            .Where(id => id > 0).Distinct().ToArray();
        var userId = caller.UserId;
        if (states.Length == 0)
            visible = visible.Where(c => c.CreatedByUserId == userId);
        else
            visible = visible.Where(c => (c.StateId.HasValue && states.Contains(c.StateId.Value)) ||
                (!c.StateId.HasValue && c.CreatedByUserId == userId));
        return visible.Where(c => db.CmpDocumentTypeRoles.Any(m =>
            m.DocumentTypeId == c.DocumentTypeId && roleIds.Contains(m.RoleId)));
    }

    internal static Task<bool> CanSelectAsync(AppDbContext db, ClaimsPrincipal user,
        ComplianceCaller caller, int typeId) =>
        ForSelection(db, user, caller).AnyAsync(t => t.Id == typeId);
}
