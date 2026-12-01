using SPIC.Core.FarmerPortal;

namespace SpicAPI.Services
{
    /// <summary>
    /// Final review F5: the Identity lockout counts wrong passwords with an optimistic save, so a burst of parallel
    /// guesses all get checked before the count moves. This in-memory gate (per API replica, singleton) lets at most
    /// FarmerSignupRules.MaxFailedPasswords farmer password checks start per user in FarmerSignupRules.LockoutDuration;
    /// a successful sign-in clears it. Staff logins never come here.
    /// </summary>
    public sealed class FarmerLoginThrottle
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, (int Count, DateTime WindowStart)> _byUser = new(StringComparer.Ordinal);

        /// <summary>True when one more password check may start for this farmer.</summary>
        public bool TryBegin(string userId, DateTime nowUtc)
        {
            lock (_gate)
            {
                if (_byUser.Count > 10_000) Prune(nowUtc);
                if (_byUser.TryGetValue(userId, out var entry) && nowUtc - entry.WindowStart < FarmerSignupRules.LockoutDuration)
                {
                    if (entry.Count >= FarmerSignupRules.MaxFailedPasswords) return false;
                    _byUser[userId] = (entry.Count + 1, entry.WindowStart);
                    return true;
                }
                _byUser[userId] = (1, nowUtc);
                return true;
            }
        }

        /// <summary>The farmer signed in: start counting afresh.</summary>
        public void Succeeded(string userId)
        {
            lock (_gate) _byUser.Remove(userId);
        }

        private void Prune(DateTime nowUtc)
        {
            foreach (var key in _byUser.Where(kv => nowUtc - kv.Value.WindowStart >= FarmerSignupRules.LockoutDuration).Select(kv => kv.Key).ToList())
                _byUser.Remove(key);
        }
    }
}
