using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Recipients;

/// <summary>
/// Role, headquarters and permission, from the same tables the existing notifiers read. A user must satisfy every
/// part the audience names (role AND headquarters AND permission).
/// <list type="bullet">
/// <item>Role: active <c>UserInfo</c> with that <c>AppRole</c>.</item>
/// <item>Headquarters: the user's current <c>Employeelogin</c> (active, highest Id, as in <c>EmployeeloginSelection</c>) has the
/// headquarters as <c>HeadquartersId</c> or in <c>HeadquartersIds</c>.</item>
/// <item>Permission: active <c>UserInfo</c> whose active <c>Designation.RoleAccess</c> grants the page (as WelfareWhatsAppNotifier does).
/// Roles that bypass page checks (Admin, SuperAdmin) are not included unless their designation grants it.</item>
/// </list>
/// </summary>
public sealed class NotificationAudienceResolver : INotificationAudienceResolver
{
    public async Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct)
    {
        HashSet<string>? selected = null;

        if (!string.IsNullOrWhiteSpace(audience.Role))
        {
            if (!Enum.TryParse<AppRole>(audience.Role.Trim(), ignoreCase: true, out var role)) return Array.Empty<string>();
            var ids = await db.Users.AsNoTracking().Where(u => u.IsActive && u.Role == role).Select(u => u.Id).ToListAsync(ct);
            selected = ids.ToHashSet(StringComparer.Ordinal);
        }

        if (audience.HqId is int hq)
        {
            var logins = await db.Employeelogins.AsNoTracking().Where(l => l.IsActive)
                .Select(l => new { l.Id, l.UserId, l.HeadquartersId, l.HeadquartersIds }).ToListAsync(ct);
            var inHq = logins.GroupBy(l => l.UserId)
                .Select(g => g.OrderByDescending(l => l.Id).First())
                .Where(l => l.HeadquartersId == hq || (l.HeadquartersIds != null && l.HeadquartersIds.Contains(hq)))
                .Select(l => l.UserId).ToHashSet(StringComparer.Ordinal);
            if (inHq.Count > 0)
            {
                var active = await db.Users.AsNoTracking().Where(u => u.IsActive && inHq.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
                inHq = active.ToHashSet(StringComparer.Ordinal);
            }
            selected = selected == null ? inHq : selected.Intersect(inHq).ToHashSet(StringComparer.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(audience.Permission))
        {
            var permission = audience.Permission.Trim();
            var designations = await db.Designations.AsNoTracking().Where(d => d.IsActive).Select(d => new { d.Id, d.RoleAccess }).ToListAsync(ct);
            var designationIds = designations.Where(d => Grants(d.RoleAccess, permission)).Select(d => d.Id).ToList();
            var withPermission = designationIds.Count == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await db.Users.AsNoTracking()
                    .Where(u => u.IsActive && u.DesignationId != null && designationIds.Contains(u.DesignationId.Value))
                    .Select(u => u.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            selected = selected == null ? withPermission : selected.Intersect(withPermission).ToHashSet(StringComparer.Ordinal);
        }

        return selected == null ? Array.Empty<string>() : selected.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    /// <summary>"Page" grants on any token of that page; "Page.Action" needs that exact token or a bare legacy "Page" token.</summary>
    private static bool Grants(string? roleAccessCsv, string permission)
    {
        var dot = permission.IndexOf('.');
        if (dot < 0) return RoleAccessPermissions.HasPage(roleAccessCsv, permission);

        var page = RoleAccessPermissions.NormalizePageKey(permission[..dot]);
        foreach (var token in RoleAccessPermissions.ParseTokens(roleAccessCsv))
        {
            if (string.Equals(token, permission, StringComparison.OrdinalIgnoreCase)) return true;
            if (token.IndexOf('.') < 0 && string.Equals(RoleAccessPermissions.NormalizePageKey(token), page, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
