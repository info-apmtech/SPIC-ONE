using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Recipients;

/// <summary>One user's address and number under a <see cref="NotificationContactRule"/>; a part with no usable value is null.</summary>
public sealed record NotificationContact(string? Email, string? Phone);

/// <summary>Turns user ids into email addresses and phone numbers, by the rule the calling module needs.</summary>
public interface INotificationContactResolver
{
    /// <summary>
    /// One entry per user id that exists. <c>Email</c> is trimmed (not lower-cased). <c>Phone</c> is digits only, country
    /// code first, normalised by <paramref name="format"/>; null when no allowed source holds a valid number.
    /// </summary>
    Task<IReadOnlyDictionary<string, NotificationContact>> ResolveAsync(
        IReadOnlyCollection<string> userIds, NotificationContactRule rule, NotificationPhoneFormat format, AppDbContext db, CancellationToken ct);
}
