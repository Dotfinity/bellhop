using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// The runs this node's store claimed and has not seen end, by lease token: remembered on a claim, their deadline moved
/// on by each renewal, and forgotten once an end of the run gets a reply. An end that throws keeps the run, as the caller
/// may try it again; a run that never gets an end call is forgotten long after its lease ended.
/// </summary>
/// <remarks>Thread-safe: claims, renewals and ends of different runs, and of one, run at once.</remarks>
internal sealed class RedisRuns
{
    /// <summary>The least time between two walks of the runs for those long past their lease: a minute, in microseconds.</summary>
    public const long PruneInterval = 60_000_000;

    private readonly ConcurrentDictionary<string, RedisRun> _runs = new(StringComparer.Ordinal);

    // The server time from which the next walk is due; a claim takes its turn by moving it on.
    private long _nextPrune = long.MinValue;

    /// <summary>How many runs are remembered.</summary>
    public int Count => _runs.Count;

    /// <summary>Remembers the run a claim took under <paramref name="leaseToken"/>.</summary>
    public void Remember(string leaseToken, RedisRun run) => _runs[leaseToken] = run;

    /// <summary>The run remembered under <paramref name="leaseToken"/>, if any.</summary>
    public bool TryGet(string leaseToken, [MaybeNullWhen(false)] out RedisRun run) => _runs.TryGetValue(leaseToken, out run);

    /// <summary>
    /// The run's lease now ends at <paramref name="leaseExpiresAt"/>, after a renewal or a re-creation of its record; a
    /// deadline earlier than the one remembered leaves it, as a renewal never shortens a lease. A run not remembered is
    /// left so.
    /// </summary>
    public void Renewed(string leaseToken, long leaseExpiresAt)
    {
        while (_runs.TryGetValue(leaseToken, out var run) && run.LeaseExpiresAt < leaseExpiresAt)
        {
            if (_runs.TryUpdate(leaseToken, run with { LeaseExpiresAt = leaseExpiresAt }, run))
            {
                return;
            }
        }
    }

    /// <summary>Forgets the run under <paramref name="leaseToken"/>: an end of it got a reply.</summary>
    public void Forget(string leaseToken) => _runs.TryRemove(leaseToken, out _);

    /// <summary>
    /// Whether a walk of the runs is due at <paramref name="now"/>, the server's time in microseconds: true for one caller
    /// at most per <see cref="PruneInterval"/>, which then walks them. A clock moved back by more than the interval makes
    /// the walk due again, so a failover to a server behind does not stop it.
    /// </summary>
    public bool PruneDue(long now)
    {
        var next = Interlocked.Read(ref _nextPrune);
        return (now >= next || next - now > PruneInterval) && Interlocked.CompareExchange(ref _nextPrune, now + PruneInterval, next) == next;
    }

    /// <summary>
    /// Forgets every run whose remembered lease deadline is before <paramref name="deadline"/>, in microseconds by the
    /// server's clock; a run renewed meanwhile is kept.
    /// </summary>
    public void ForgetLeasesEndedBefore(long deadline)
    {
        foreach (var entry in _runs)
        {
            if (entry.Value.LeaseExpiresAt < deadline)
            {
                _runs.TryRemove(entry);
            }
        }
    }
}
