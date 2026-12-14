using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Unread count of the caller's Compliance notifications for the header bell (MainLayout) and the
/// Compliance Notifications page. Mirrors <see cref="PublicityNotificationState"/>: scoped (one per circuit /
/// app session), a change event for the badge, a slow poll, plus an immediate refresh when a Compliance page
/// opens and after any successful Compliance action (<see cref="ComplianceApi.Changed"/>).
/// Users without any Compliance page never cause a Compliance call: every refresh checks <see cref="HasAccess"/>
/// first (the same rule as the Compliance menu group). A failed call is swallowed and the last count kept.
/// </summary>
public sealed class ComplianceNotificationState : IDisposable
{
    // Publicity polls every 25 s; Compliance notices are far rarer, so a slower poll is enough.
    private const int PollSeconds = 60;
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(3);

    private readonly ComplianceApi _api;
    private readonly LoginState _login;
    private readonly NavigationManager _nav;
    private CancellationTokenSource? _cts;
    private DateTime _lastFetch = DateTime.MinValue;
    private bool _fetching;
    private string? _userId;

    public int UnreadCount { get; private set; }

    /// <summary>Fired whenever <see cref="UnreadCount"/> changes.</summary>
    public event Action? OnChange;

    public ComplianceNotificationState(ComplianceApi api, LoginState login, NavigationManager nav)
    {
        _api = api;
        _login = login;
        _nav = nav;
        _login.OnChange += HandleLoginChanged;
        _api.Changed += HandleApiChanged;
        _nav.LocationChanged += HandleLocationChanged;
    }

    /// <summary>
    /// True when the signed-in user holds any Compliance page (Admin / SuperAdmin always): the same rule that
    /// shows the Compliance menu group. Everyone else sees the bell exactly as before.
    /// </summary>
    public bool HasAccess =>
        _login.IsLoggedIn
        && _login.UserRole != SPIC.Core.Entities.AppRole.Farmer
        && ShellNavigation.ComplianceKeys.Any(k => _login.CanSeeMenu(k));

    /// <summary>Starts the slow poll once per session when the user has Compliance access (idempotent).</summary>
    public void EnsurePolling()
    {
        if (_cts is not null || !HasAccess) return;
        _cts = new CancellationTokenSource();
        _ = PollLoopAsync(_cts.Token);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await RefreshAsync(force: true);
            try { await Task.Delay(TimeSpan.FromSeconds(PollSeconds), ct); }
            catch (TaskCanceledException) { return; }
        }
    }

    /// <summary>
    /// Re-reads the count now. Does nothing for users without Compliance access; a failure keeps the last
    /// value. Calls closer than a few seconds apart are merged unless <paramref name="force"/>.
    /// </summary>
    public async Task RefreshAsync(bool force = false)
    {
        if (!HasAccess || _fetching) return;
        if (!force && DateTime.UtcNow - _lastFetch < MinGap) return;
        _fetching = true;
        _lastFetch = DateTime.UtcNow;
        var generation = _generation;
        try
        {
            var count = await _api.TryGetUnreadCountAsync();
            // A different user signed in while this was in flight: the answer belongs to the previous user.
            if (generation == _generation && count is int c) Set(c);
        }
        catch (Exception) { /* keep the last value */ }
        finally { if (generation == _generation) _fetching = false; }
    }

    // Bumped whenever the signed-in user changes, so an in-flight fetch for the previous user is ignored.
    private int _generation;

    private void Set(int count)
    {
        var safe = Math.Max(0, count);
        if (safe == UnreadCount) return;
        UnreadCount = safe;
        OnChange?.Invoke();
    }

    private void HandleLoginChanged()
    {
        // LoginState fires for every part of a sign-in (token, pages, designation). Only a different user
        // (or a sign-out) resets the count; losing access stops the poll; gaining it starts the poll.
        var userId = _login.IsLoggedIn ? _login.UserId : null;
        if (!string.Equals(userId, _userId, StringComparison.Ordinal))
        {
            _userId = userId;
            _generation++;
            _fetching = false;
            StopPolling();
            _lastFetch = DateTime.MinValue;
            if (UnreadCount != 0)
            {
                UnreadCount = 0;
                OnChange?.Invoke();
            }
        }
        if (HasAccess) EnsurePolling();
        else StopPolling();
    }

    private void StopPolling()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private void HandleApiChanged() => _ = RefreshAsync(force: true);

    private void HandleLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        var path = _nav.ToBaseRelativePath(e.Location);
        if (path.StartsWith(ShellNavigation.ComplianceSegment, StringComparison.OrdinalIgnoreCase)) _ = RefreshAsync();
    }

    public void Dispose()
    {
        _login.OnChange -= HandleLoginChanged;
        _api.Changed -= HandleApiChanged;
        _nav.LocationChanged -= HandleLocationChanged;
        StopPolling();
    }
}
