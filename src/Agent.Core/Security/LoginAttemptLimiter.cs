namespace Agent.Core.Security;

/// <summary>
/// Stops password guessing. After <see cref="MaxFailures"/> wrong passwords in a row, logins are refused for
/// <see cref="LockFor"/>. A successful login clears the count. The state is in memory, so a restart clears it.
/// </summary>
public sealed class LoginAttemptLimiter(TimeProvider clock)
{
    public const int MaxFailures = 5;

    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, (int Failures, DateTimeOffset? LockedUntil)> state = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public bool IsLocked(string key)
    {
        lock (gate)
        {
            if (!state.TryGetValue(key, out var entry) || entry.LockedUntil is null)
            {
                return false;
            }

            if (clock.GetUtcNow() >= entry.LockedUntil)
            {
                state.Remove(key);
                return false;
            }

            return true;
        }
    }

    public void RecordFailure(string key)
    {
        lock (gate)
        {
            var failures = (state.TryGetValue(key, out var entry) ? entry.Failures : 0) + 1;
            state[key] = failures >= MaxFailures
                ? (0, clock.GetUtcNow() + LockFor)
                : (failures, null);
        }
    }

    public void RecordSuccess(string key)
    {
        lock (gate)
        {
            state.Remove(key);
        }
    }
}
