using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Security
{
    /// <summary>Ограничение неверных попыток входа: после MaxAttempts — блокировка логина на LockDuration.</summary>
    public class LoginThrottle
    {
        private class State { public int Failures; public DateTime? LockedUntil; }
        private readonly Dictionary<string, State> _states = new Dictionary<string, State>(StringComparer.OrdinalIgnoreCase);
        private readonly IClock _clock;
        public int MaxAttempts { get; }
        public TimeSpan LockDuration { get; }

        public LoginThrottle(IClock clock, int maxAttempts = 5, TimeSpan? lockDuration = null)
        {
            _clock = clock; MaxAttempts = maxAttempts; LockDuration = lockDuration ?? TimeSpan.FromMinutes(5);
        }

        public bool IsLocked(string login, out TimeSpan remaining)
        {
            remaining = TimeSpan.Zero;
            if (!_states.TryGetValue(login ?? "", out var s) || s.LockedUntil == null) return false;
            var left = s.LockedUntil.Value - _clock.UtcNow;
            if (left <= TimeSpan.Zero) { _states.Remove(login ?? ""); return false; }
            remaining = left;
            return true;
        }

        public void RegisterFailure(string login)
        {
            var key = login ?? "";
            if (!_states.TryGetValue(key, out var s)) _states[key] = s = new State();
            s.Failures++;
            if (s.Failures >= MaxAttempts) s.LockedUntil = _clock.UtcNow + LockDuration;
        }

        public void Reset(string login) => _states.Remove(login ?? "");
    }
}
