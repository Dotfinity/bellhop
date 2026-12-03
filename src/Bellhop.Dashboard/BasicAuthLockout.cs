namespace Bellhop.Dashboard;

/// <summary>
/// Failed basic-authentication sign-ins by one kind of key, user names or client addresses, and the lockouts they
/// begin. A failure counts the failures within the window before it, itself included; the one that reaches the limit
/// locks the key for one window from then. Kept in memory, per node; thread-safe.
/// </summary>
internal sealed class BasicAuthLockout(int maxFailures, TimeSpan window, int capacity)
{
    /// <summary>The most keys one table tracks, so that a stream of new names or addresses cannot exhaust memory.</summary>
    public const int DefaultCapacity = 100_000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;
    private DateTimeOffset? _fullReportedAt;

    /// <summary>Whether <paramref name="key"/> is locked out at <paramref name="now"/>.</summary>
    public bool IsLocked(string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(key, out var entry) && now < entry.LockedUntil;
        }
    }

    /// <summary>
    /// Counts a failure of <paramref name="key"/> at <paramref name="now"/>, unless it is locked out already.
    /// </summary>
    /// <param name="key">The user name or client address.</param>
    /// <param name="now">When the sign-in failed.</param>
    /// <param name="reportFull">
    /// The table is full, so the key is not tracked, and this is the first time in a window that it was: log it.
    /// </param>
    /// <returns>When the lockout this failure began ends; null where it began none.</returns>
    public DateTimeOffset? RecordFailure(string key, DateTimeOffset now, out bool reportFull)
    {
        reportFull = false;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Count >= capacity && now >= _nextPrune)
                {
                    Prune(now);
                }

                if (_entries.Count >= capacity)
                {
                    if (_fullReportedAt is not { } reported || now - reported >= window)
                    {
                        _fullReportedAt = now;
                        reportFull = true;
                    }

                    return null;
                }

                entry = new Entry();
                _entries.Add(key, entry);
            }

            // A request that found the key unlocked may fail after another locked it: that is no new failure.
            if (now < entry.LockedUntil)
            {
                return null;
            }

            while (entry.Failures.Count > 0 && entry.Failures.Peek() <= now - window)
            {
                entry.Failures.Dequeue();
            }

            entry.Failures.Enqueue(now);
            entry.LastFailure = now;
            if (entry.Failures.Count < maxFailures)
            {
                return null;
            }

            entry.Failures.Clear();
            entry.LockedUntil = now + window;
            return entry.LockedUntil;
        }
    }

    // Drops the keys that are neither locked nor have a failure within the window, and notes when the next of the rest
    // could go, so that a full table of live keys is not walked again for every new one.
    private void Prune(DateTimeOffset now)
    {
        var next = DateTimeOffset.MaxValue;
        foreach (var (key, entry) in _entries)
        {
            var lastCounts = entry.LastFailure + window;
            var expires = lastCounts > entry.LockedUntil ? lastCounts : entry.LockedUntil;
            if (expires <= now)
            {
                _entries.Remove(key);
            }
            else if (expires < next)
            {
                next = expires;
            }
        }

        _nextPrune = next;
    }

    private sealed class Entry
    {
        public Queue<DateTimeOffset> Failures { get; } = new();

        public DateTimeOffset LastFailure { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
