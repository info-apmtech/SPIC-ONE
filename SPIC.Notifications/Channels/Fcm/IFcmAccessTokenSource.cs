namespace SPIC.Notifications.Channels.Fcm;

/// <summary>Supplies the OAuth access token FCM calls need; a fake in tests.</summary>
public interface IFcmAccessTokenSource
{
    /// <param name="forceRefresh">Ignore the cached token (after a 401).</param>
    Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct);
}
