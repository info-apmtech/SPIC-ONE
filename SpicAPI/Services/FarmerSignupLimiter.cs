using SPIC.Core.FarmerPortal;

namespace SpicAPI.Services
{
    /// <summary>
    /// In-memory hourly caps for the farmer password sign-up (per client IP and for all sign-ups). Kept in memory
    /// on purpose (no migration): each API replica counts on its own and a restart resets the counts, which is
    /// acceptable for a soft abuse limit. Only allowed attempts are recorded. Registered as a singleton.
    /// </summary>
    public sealed class FarmerSignupLimiter
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, List<DateTime>> _byIp = new(StringComparer.Ordinal);
        private readonly List<DateTime> _all = new();

        public (SignupOutcome Outcome, int RetryAfterSeconds) TryAcquire(string? ip, DateTime nowUtc, SignupLimits limits)
        {
            lock (_gate)
            {
                Prune(nowUtc);
                IReadOnlyList<DateTime> ipAttempts = ip is not null && _byIp.TryGetValue(ip, out var list) ? list : Array.Empty<DateTime>();
                var decision = FarmerSignupRules.DecideSignup(nowUtc, ipAttempts, _all, limits);
                if (decision.Outcome != SignupOutcome.Allowed) return decision;

                _all.Add(nowUtc);
                if (ip is not null)
                {
                    if (!_byIp.TryGetValue(ip, out var mine)) _byIp[ip] = mine = new List<DateTime>();
                    mine.Add(nowUtc);
                }
                return decision;
            }
        }

        private void Prune(DateTime nowUtc)
        {
            var windowStart = nowUtc - FarmerSignupRules.LimitWindow;
            _all.RemoveAll(t => t <= windowStart);
            foreach (var key in _byIp.Keys.ToList())
            {
                var list = _byIp[key];
                list.RemoveAll(t => t <= windowStart);
                if (list.Count == 0) _byIp.Remove(key);
            }
        }
    }
}
