using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Channels.Push;

public sealed record PushDevice(int Id, string UserId, NotificationDevicePlatform Platform, string Token, bool IsActive);

/// <summary>Loads a device row at send time, so the real token lives only in memory for the send.</summary>
public interface IPushDeviceStore
{
    Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct);
}

internal sealed class EfPushDeviceStore(IServiceScopeFactory scopes) : IPushDeviceStore
{
    public async Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.NotificationDevices.AsNoTracking()
            .Where(d => d.Id == deviceId)
            .Select(d => new PushDevice(d.Id, d.UserId, d.Platform, d.Token, d.IsActive))
            .SingleOrDefaultAsync(ct);
    }
}
