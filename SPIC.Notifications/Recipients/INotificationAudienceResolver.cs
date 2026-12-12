using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Recipients;

public interface INotificationAudienceResolver
{
    /// <summary>The ids of the active users an audience selects. An audience that names nothing selects nobody.</summary>
    Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct);
}
