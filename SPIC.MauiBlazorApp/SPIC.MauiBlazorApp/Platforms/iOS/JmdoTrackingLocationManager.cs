using CoreLocation;
using Foundation;
using SPIC.MauiBlazorApp.Services;

namespace SPIC.MauiBlazorApp.Platforms.iOS;

/// <summary>
/// Native iOS equivalent of Android's JMDO tracking foreground service.
/// CLLocationManager is the supported iOS mechanism for location delivery while the app is
/// backgrounded or the screen is locked. The app must have Always location permission and the
/// location background mode enabled in Info.plist.
/// </summary>
public static class JmdoTrackingLocationManager
{
    private const string PersistedSessionKey = "JmdoTrackingActiveSessionId";
    private static readonly object Gate = new();
    private static CLLocationManager? _manager;
    private static TrackingDelegate? _delegate;
    private static CancellationTokenSource? _cts;
    private static int _sessionId;

    public static bool IsRunning
    {
        get { lock (Gate) return _manager is not null && _sessionId > 0; }
    }

    public static async Task<bool> StartAsync(int sessionId)
    {
        if (sessionId <= 0) return false;

        await JmdoTrackingBackgroundClient.PrimeTokenCacheAsync();

        return await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var manager = _manager ??= new CLLocationManager();
            _delegate ??= new TrackingDelegate();
            manager.Delegate = _delegate;
            manager.DesiredAccuracy = CLLocation.AccuracyBest;
            manager.DistanceFilter = CLLocationDistance.FilterNone;
            manager.ActivityType = CLActivityType.OtherNavigation;
            manager.PausesLocationUpdatesAutomatically = false;

            var status = manager.AuthorizationStatus;
            if (status == CLAuthorizationStatus.Denied || status == CLAuthorizationStatus.Restricted)
                return false;

            lock (Gate)
            {
                _sessionId = sessionId;
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
            }
            Preferences.Default.Set(PersistedSessionKey, sessionId);

            if (status == CLAuthorizationStatus.NotDetermined)
            {
                manager.RequestWhenInUseAuthorization();
            }
            else if (status == CLAuthorizationStatus.AuthorizedWhenInUse)
            {
                manager.RequestAlwaysAuthorization();
            }
            else
            {
                manager.AllowsBackgroundLocationUpdates = true;
                manager.StartUpdatingLocation();
                CancellationToken token;
                lock (Gate) token = _cts?.Token ?? CancellationToken.None;
                _ = JmdoTrackingBackgroundClient.FlushQueueAsync(sessionId, token);
            }

            // Permission prompts are asynchronous. The delegate starts delivery when iOS grants
            // Always access; returning true here means the tracking session itself was accepted.
            await Task.CompletedTask;
            return true;
        });
    }

    public static Task<bool> StopAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            try
            {
                _manager?.StopUpdatingLocation();
                _manager?.Delegate = null!;
            }
            catch { }

            lock (Gate)
            {
                _sessionId = 0;
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;
                _delegate = null;
                _manager = null;
            }

            Preferences.Default.Remove(PersistedSessionKey);
            return true;
        });
    }

    private sealed class TrackingDelegate : CLLocationManagerDelegate
    {
        public override void AuthorizationChanged(CLLocationManager manager, CLAuthorizationStatus status)
        {
            if (status == CLAuthorizationStatus.AuthorizedAlways)
            {
                manager.AllowsBackgroundLocationUpdates = true;
                manager.StartUpdatingLocation();
                int sessionId;
                CancellationToken token;
                lock (Gate)
                {
                    sessionId = _sessionId;
                    token = _cts?.Token ?? CancellationToken.None;
                }
                if (sessionId > 0)
                    _ = JmdoTrackingBackgroundClient.FlushQueueAsync(sessionId, token);
            }
            else if (status == CLAuthorizationStatus.AuthorizedWhenInUse)
            {
                // iOS presents the Always prompt as a follow-up to When-In-Use on supported OSes.
                manager.RequestAlwaysAuthorization();
            }
        }

        public override void LocationsUpdated(CLLocationManager manager, CLLocation[] locations)
        {
            int sessionId;
            CancellationToken token;
            lock (Gate)
            {
                sessionId = _sessionId;
                token = _cts?.Token ?? new CancellationToken(true);
            }

            if (sessionId <= 0 || token.IsCancellationRequested) return;

            foreach (var location in locations)
            {
                if (location.HorizontalAccuracy < 0 || location.HorizontalAccuracy > 200) continue;
                _ = JmdoTrackingBackgroundClient.ReportPointAsync(
                    sessionId,
                    location.Coordinate.Latitude,
                    location.Coordinate.Longitude,
                    location.HorizontalAccuracy,
                    token);
            }
        }

        public override void Failed(CLLocationManager manager, NSError error)
        {
            System.Diagnostics.Debug.WriteLine($"iOS JMDO location tracking failed: {error.LocalizedDescription}");
        }
    }
}
