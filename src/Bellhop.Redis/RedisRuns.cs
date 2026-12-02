using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Redis;

/// <summary>
/// The runs this node's store claimed and has not seen end, by lease token: remembered on a claim, their deadline moved
/// on by each renewal, and forgotten once an end of the run gets a reply. An end that throws keeps the run, as the caller
/// may try it again; a run that never gets an end call is forgotten long after its lease ended.
/// </summary>
/// <remarks>Thread-safe: claims, renewals and ends of different runs, and of one, run at once.</remarks>
internal sealed class RedisRuns
{
    private readonly ConcurrentDictionary<string, RedisRun> _runs = new(StringComparer.Ordinal);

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
