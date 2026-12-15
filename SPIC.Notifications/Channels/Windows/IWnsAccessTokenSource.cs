namespace SPIC.Notifications.Channels.Windows;

/// <summary>Supplies the Entra access token WNS calls need; a fake in tests.</summary>
public interface IWnsAccessTokenSource
{
    /// <param name="forceRefresh">Ignore the cached token (after a 401).</param>
    Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct);
}
