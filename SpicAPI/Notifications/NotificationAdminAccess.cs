using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;

namespace SpicAPI.Notifications;

/// <summary>
/// Who may use the notification admin screen, resolved once per request: a JWT user (never an outside API key, never a Farmer)
/// who is Admin / SuperAdmin, or holds an ACTIVE designation whose RoleAccess carries the NotificationAdmin page.
/// </summary>
public sealed class NotificationAdminAccess
{
    private readonly AppDbContext _db;
    private bool _loaded;
    private bool _canUse;

    public NotificationAdminAccess(AppDbContext db) => _db = db;

    public string UserId { get; private set; } = "";
    public string UserName { get; private set; } = "";
    public bool CanUse => _canUse;

    public async Task LoadAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (_loaded) return;
        _loaded = true;

        UserId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        UserName = user.Identity?.Name ?? "";
        var authType = user.Identity?.AuthenticationType;
        var role = Enum.TryParse<AppRole>(user.FindFirst(ClaimTypes.Role)?.Value, true, out var r) ? r : (AppRole?)null;

        string? roleAccess = null;
        var active = false;
        if (!string.IsNullOrWhiteSpace(UserId) && role is not AppRole.Farmer && !string.Equals(authType, NotifyKeys.Scheme, StringComparison.Ordinal))
        {
            var designationId = await _db.Users.AsNoTracking()
                .Where(u => u.Id == UserId)
                .Select(u => u.DesignationId)
                .FirstOrDefaultAsync(ct);
            if (designationId is int id && id > 0)
            {
                var designation = await _db.Designations.AsNoTracking()
                    .Where(d => d.Id == id && d.IsActive)
                    .Select(d => new { d.RoleAccess })
                    .FirstOrDefaultAsync(ct);
                active = designation is not null;
                roleAccess = designation?.RoleAccess;
            }
        }

        _canUse = Decide(authType, role, roleAccess, active);
    }

    /// <summary>The whole rule, without a database (test seam).</summary>
    public static bool Decide(string? authenticationType, AppRole? role, string? designationRoleAccess, bool designationActive)
    {
        if (string.Equals(authenticationType, NotifyKeys.Scheme, StringComparison.Ordinal)) return false;
        if (role == AppRole.Farmer) return false;
        if (role is AppRole.Admin or AppRole.SuperAdmin) return true;
        return designationActive && RoleAccessPermissions.HasPage(designationRoleAccess, PagePermission.NotificationAdmin);
    }
}
