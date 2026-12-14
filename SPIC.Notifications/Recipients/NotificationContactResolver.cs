using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SPIC.Notifications.Abstractions;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Recipients;

/// <summary>
/// User id to email and phone. The employee record is the one the user's current login points at: the active
/// <c>Employeelogin</c> with the highest Id (an inactive newer login is ignored), as <c>EmployeeloginSelection</c> and
/// <c>WelfareWhatsAppNotifier</c> choose it.
/// <list type="bullet">
/// <item>Email, <see cref="NotificationEmailSource.IdentityThenEmployee"/>: the user's own address, else the employee record's.
/// <see cref="NotificationEmailSource.IdentityOnly"/>: the user's own address only.</item>
/// <item>Phone, <see cref="NotificationPhoneSource.OfficialThenIdentity"/>: the employee's official number, else the Identity phone.
/// <see cref="NotificationPhoneSource.OfficialOnly"/>: the official number only.</item>
/// </list>
/// </summary>
public sealed class NotificationContactResolver : INotificationContactResolver
{
    private readonly IOptionsMonitor<WhatsAppOptions> _whatsApp;

    public NotificationContactResolver(IOptionsMonitor<WhatsAppOptions> whatsApp) => _whatsApp = whatsApp;

    /// <summary>One number by the request's format; null when it is not valid.</summary>
    public static string? NormalizePhone(string? raw, NotificationPhoneFormat format, string? defaultCountryCode) =>
        format == NotificationPhoneFormat.International
            ? WhatsAppService.NormalizePhoneNumber(raw, defaultCountryCode)
            : PhoneNumbers.Normalize(raw);

    public async Task<IReadOnlyDictionary<string, NotificationContact>> ResolveAsync(
        IReadOnlyCollection<string> userIds, NotificationContactRule rule, NotificationPhoneFormat format, AppDbContext db, CancellationToken ct)
    {
        var result = new Dictionary<string, NotificationContact>(StringComparer.Ordinal);
        if (userIds.Count == 0) return result;
        var ids = userIds.ToList();
        var countryCode = _whatsApp.CurrentValue.DefaultCountryCode;

        var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Email, u.PhoneNumber }).ToListAsync(ct);
        var logins = await db.Employeelogins.AsNoTracking().Where(l => l.IsActive && ids.Contains(l.UserId))
            .Select(l => new { l.Id, l.UserId, l.EmployeeInformationID }).ToListAsync(ct);
        var currentInfoId = logins.GroupBy(l => l.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Id).First().EmployeeInformationID);
        var infoIds = currentInfoId.Values.Distinct().ToList();
        var infos = infoIds.Count == 0
            ? new Dictionary<int, (string? Email, string? Phone)>()
            : (await db.EmployeeInformation.AsNoTracking().Where(e => infoIds.Contains(e.Id))
                .Select(e => new { e.Id, e.Email, e.OfficialPhoneNumber }).ToListAsync(ct))
                .ToDictionary(e => e.Id, e => ((string?)e.Email, (string?)e.OfficialPhoneNumber));

        foreach (var u in users)
        {
            (string? Email, string? Phone) info = default;
            if (currentInfoId.TryGetValue(u.Id, out var infoId)) infos.TryGetValue(infoId, out info);

            string? email = !string.IsNullOrWhiteSpace(u.Email) ? u.Email.Trim() : null;
            if (email == null && rule.Email == NotificationEmailSource.IdentityThenEmployee && !string.IsNullOrWhiteSpace(info.Email))
                email = info.Email.Trim();

            var phone = NormalizePhone(info.Phone, format, countryCode);
            if (phone == null && rule.Phone == NotificationPhoneSource.OfficialThenIdentity)
                phone = NormalizePhone(u.PhoneNumber, format, countryCode);

            result[u.Id] = new NotificationContact(email, phone);
        }
        return result;
    }
}
