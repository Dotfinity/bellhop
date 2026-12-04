namespace Bellhop.Dashboard.Security;

/// <summary>
/// Failed basic-authentication sign-ins by one kind of key, user names or client addresses, and the lockouts they
/// begin. A failure counts the failures within the window before it, itself included; the one that reaches the limit
/// locks the key for one window from then. Kept in memory, per node; thread-safe.
/// </summary>
/// <remarks>
/// A password check is slow on purpose, so a check is reserved with <see cref="TryBegin"/> before it starts and settled
/// with <see cref="End"/> after: the checks in flight count against the limit with the failures, so parallel requests
/// cannot all pass an unlocked key before any of them fails.
/// </remarks>
internal sealed class BasicAuthLockout(int maxFailures, TimeSpan window, int capacity)
{
    /// <summary>The most keys one table tracks, so that a stream of new names or addresses cannot exhaust memory.</summary>
    public const int DefaultCapacity = 100_000;

    /// <summary>The soonest a full table is walked again, so that a stream of new keys does not walk it for each one.</summary>
    public static readonly TimeSpan MinPruneInterval = TimeSpan.FromSeconds(1);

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
    /// Reserves one password check of <paramref name="key"/> at <paramref name="now"/>: false, reserving nothing, where
    /// the key is locked out, or its failures within the window and the checks already in flight reach the limit.
    /// Every true must be followed by one <see cref="End"/> with the same <paramref name="tracked"/>.
    /// </summary>
    /// <param name="key">The user name or client address.</param>
    /// <param name="now">When the check starts.</param>
    /// <param name="tracked">
    /// Whether the check was reserved in the table; false where the table is full, so the key is not counted here.
    /// </param>
    /// <param name="reportFull">
    /// The table is full, so the key is not tracked, and this is the first time in a window that it was: log it.
    /// </param>
    public bool TryBegin(string key, DateTimeOffset now, out bool tracked, out bool reportFull)
    {
        lock (_lock)
        {
            tracked = false;
            if (Find(key, now, out reportFull) is not { } entry)
            {
                return true;
            }

            if (now < entry.LockedUntil)
            {
                return false;
            }

            DropOld(entry, now);
            if (entry.Failures.Count + entry.Pending >= maxFailures)
            {
                return false;
            }

            entry.Pending++;
            tracked = true;
            return true;
        }
    }

    /// <summary>Settles a check that <see cref="TryBegin"/> reserved, counting a failure where it failed.</summary>
    /// <param name="key">The key given to <see cref="TryBegin"/>.</param>
    /// <param name="now">When the check ended.</param>
    /// <param name="tracked">What <see cref="TryBegin"/> gave.</param>
    /// <param name="failed">Whether the password was wrong.</param>
    /// <param name="reportFull">As for <see cref="TryBegin"/>, where an untracked failure still finds the table full.</param>
    /// <returns>When the lockout this failure began ends; null where it began none.</returns>
    public DateTimeOffset? End(string key, DateTimeOffset now, bool tracked, bool failed, out bool reportFull)
    {
        reportFull = false;
        lock (_lock)
        {
            if (tracked && _entries.TryGetValue(key, out var reserved))
            {
                reserved.Pending--;
                if (failed)
                {
                    return Fail(reserved, now);
                }

                // A key whose checks all passed, with nothing to count or lock, takes no place in the table.
                DropOld(reserved, now);
                if (reserved.Pending == 0 && reserved.Failures.Count == 0 && now >= reserved.LockedUntil)
                {
                    _entries.Remove(key);
                }

                return null;
            }

            return failed && Find(key, now, out reportFull) is { } entry ? Fail(entry, now) : null;
        }
    }

    /// <summary>
    /// Counts a failure of <paramref name="key"/> at <paramref name="now"/> that needed no password check, unless it is
    /// locked out already.
    /// </summary>
    /// <returns>When the lockout this failure began ends; null where it began none.</returns>
    public DateTimeOffset? RecordFailure(string key, DateTimeOffset now, out bool reportFull)
    {
        lock (_lock)
        {
            return Find(key, now, out reportFull) is { } entry ? Fail(entry, now) : null;
        }
    }

    // The key's entry, added where it has none; null where the table is full of live keys.
    private Entry? Find(string key, DateTimeOffset now, out bool reportFull)
    {
        reportFull = false;
        if (_entries.TryGetValue(key, out var entry))
        {
            return entry;
        }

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
        return entry;
    }

    private DateTimeOffset? Fail(Entry entry, DateTimeOffset now)
    {
        // A check that found the key unlocked may fail after another locked it: that is no new failure.
        if (now < entry.LockedUntil)
        {
            return null;
        }

        DropOld(entry, now);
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

    private void DropOld(Entry entry, DateTimeOffset now)
    {
        while (entry.Failures.Count > 0 && entry.Failures.Peek() <= now - window)
        {
            entry.Failures.Dequeue();
        }
    }

    // Drops the keys that are neither locked, nor checked right now, nor have a failure within the window, and notes when
    // the next of the rest could go. The next walk is at least MinPruneInterval away, so a full table of live keys is not
    // walked for every new one, and at most a window away, so keys added since, which no walk has seen, can go in time.
    private void Prune(DateTimeOffset now)
    {
        var next = now + window;
        foreach (var (key, entry) in _entries)
        {
            var lastCounts = entry.LastFailure + window;
            var expires = lastCounts > entry.LockedUntil ? lastCounts : entry.LockedUntil;
            if (entry.Pending > 0)
            {
                // Settles soon: looked at again at the next walk.
                next = now;
            }
            else if (expires <= now)
            {
                _entries.Remove(key);
            }
            else if (expires < next)
            {
                next = expires;
            }
        }

        _nextPrune = next > now + MinPruneInterval ? next : now + MinPruneInterval;
    }

    private sealed class Entry
    {
        public Queue<DateTimeOffset> Failures { get; } = new();

        public int Pending { get; set; }

        public DateTimeOffset LastFailure { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
