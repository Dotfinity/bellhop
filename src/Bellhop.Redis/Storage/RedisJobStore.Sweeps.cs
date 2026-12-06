using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// What the nodes' duties move: due jobs into Enqueued, and jobs into and out of Unroutable.
internal sealed partial class RedisJobStore
{
    /// <summary>How many enqueued jobs one read of a sweep for Unroutable jobs looks at.</summary>
    private const int _unroutablePage = 500;

    /// <inheritdoc/>
    /// <remarks>
    /// The store reads the earliest due jobs from the scheduled and retry sets by score, up to 500 per script call; the
    /// script moves each one still in the state it was read in and still due. The next due time is read from the same
    /// sets, by score, in the same pipeline as the first read.
    /// </remarks>
    public async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lookAhead, TimeSpan.Zero);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var ahead = RedisText.Microseconds(lookAhead);
        var latest = RedisText.Microseconds(DateTimeOffset.MaxValue);
        var until = ahead >= latest - now ? latest : now + ahead;
        var promoted = new List<JobId>();
        SortedSetEntry[] nextScheduled = [];
        SortedSetEntry[] nextRetried = [];
        for (var pass = 1; promoted.Count < maxCount; pass++)
        {
            // Once jobs are promoted the call goes on, as its caller must learn of them.
            if (promoted.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var take = Math.Min(maxCount - promoted.Count, _maxJobsPerScript);
            var scheduled = database.SortedSetRangeByScoreWithScoresAsync(_keys.Scheduled, double.NegativeInfinity, now, skip: 0, take: take);
            var retried = database.SortedSetRangeByScoreWithScoresAsync(_keys.Retry, double.NegativeInfinity, now, skip: 0, take: take);
            if (pass == 1)
            {
                var nextScheduledRead = database.SortedSetRangeByScoreWithScoresAsync(_keys.Scheduled, now, until, Exclude.Start, skip: 0, take: 1);
                var nextRetriedRead = database.SortedSetRangeByScoreWithScoresAsync(_keys.Retry, now, until, Exclude.Start, skip: 0, take: 1);

                // Awaited together, so no read is left unobserved when another fails; they share one round trip.
                await Task.WhenAll(scheduled, retried, nextScheduledRead, nextRetriedRead).ConfigureAwait(false);
                nextScheduled = await nextScheduledRead.ConfigureAwait(false);
                nextRetried = await nextRetriedRead.ConfigureAwait(false);
            }

            var due = (await scheduled.ConfigureAwait(false)).Select(e => (Due: e.Score, Id: (string)e.Element!, From: JobState.Scheduled))
                .Concat((await retried.ConfigureAwait(false)).Select(e => (Due: e.Score, Id: (string)e.Element!, From: JobState.Failed)))
                .OrderBy(e => e.Due)
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            var found = due.Count;
            due = [.. due.Take(take)];
            if (due.Count == 0)
            {
                break;
            }

            var moves = await MovesAsync(database, due.Select(d => d.Id), (id, fields) =>
            {
                var from = due.First(d => d.Id == id).From;
                return new Move(id, from, (string)fields[0]!, (int)RedisText.ParseInteger((string)fields[1]!),
                    from == JobState.Scheduled ? _keys.Scheduled : _keys.Retry, true, from == JobState.Failed,
                    RedisHistory.Middle(from, now, node, JobTransitionReason.Promoted));
            }).ConfigureAwait(false);
            var moved = await EnqueueAsync(database, now, moves).ConfigureAwait(false);
            promoted.AddRange(moved.Select(id => new JobId(id)));
            if (found < take)
            {
                break;
            }

            if (moved.Count == 0)
            {
                RequireAnotherRead(pass, "promote the due jobs");
            }
        }

        return new JobPromotion(promoted, NextDueIn(now, nextScheduled, nextRetried));
    }

    /// <summary>How long after <paramref name="now"/> the earlier of the two reads' first entries falls due, if either has one.</summary>
    private static TimeSpan? NextDueIn(long now, SortedSetEntry[] scheduled, SortedSetEntry[] retried)
    {
        double? next = null;
        foreach (var read in new[] { scheduled, retried })
        {
            if (read is [var first, ..] && (next is null || first.Score < next))
            {
                next = first.Score;
            }
        }

        // Scores are whole microseconds; one past now is at least a microsecond later.
        return next is { } due ? TimeSpan.FromTicks(((long)Math.Ceiling(due) - now) * TimeSpan.TicksPerMicrosecond) : null;
    }

    /// <inheritdoc/>
    /// <remarks>This store returns the jobs with the lowest ids first.</remarks>
    public async Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var take = Math.Min(maxCount, _maxJobsPerScript);
        var reads = heartbeat.Names.Select(name => (Name: name, Ids: database.SortedSetRangeByRankAsync(_keys.Unroutable(name), 0, take - 1))).ToList();
        var parked = new List<(string Id, string Name)>();
        foreach (var (name, ids) in reads)
        {
            parked.AddRange((await ids.ConfigureAwait(false)).Select(id => ((string)id!, name)));
        }

        parked = [.. parked.OrderBy(p => p.Id, StringComparer.Ordinal).Take(take)];
        if (parked.Count == 0)
        {
            return [];
        }

        var moves = await MovesAsync(database, parked.Select(p => p.Id), (id, fields) => new Move(
            id, JobState.Unroutable, (string)fields[0]!, (int)RedisText.ParseInteger((string)fields[1]!),
            _keys.Unroutable(parked.First(p => p.Id == id).Name), false, false,
            RedisHistory.Middle(JobState.Unroutable, now, heartbeat.Node, JobTransitionReason.HandlerRegistered))).ConfigureAwait(false);
        return [.. (await EnqueueAsync(database, now, moves).ConfigureAwait(false)).Select(id => new JobId(id))];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A node is live while its registration is in the registry, which lets a node go once its last heartbeat is older
    /// than StaleNodeAge, and while less than <paramref name="nodeLostAfter"/> has passed since that heartbeat. The store
    /// reads the live nodes' names and the jobs enqueued longest, by the enqueued set; the script marks each job still
    /// enqueued since then, while the live nodes are still the ones read.
    /// </remarks>
    public async Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(unroutableAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nodeLostAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var middle = RedisHistory.Middle(JobState.Enqueued, now, node, JobTransitionReason.Unroutable);
        var marked = new List<JobInfo>();
        for (var read = 1; ; read++)
        {
            // Once jobs are marked the call goes on, as its caller must learn of them.
            if (marked.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var (bound, exclude) = LiveBound(now, nodeLostAfter);
            var live = await database.SortedSetRangeByScoreWithScoresAsync(_keys.Nodes, bound, double.PositiveInfinity, exclude).ConfigureAwait(false);
            var names = await Task.WhenAll(live.Select(n => database.HashGetAsync(_keys.Node((string)n.Element!), NodeFields.Names))).ConfigureAwait(false);
            var routable = names.Where(n => !n.IsNull).SelectMany(n => RedisText.Unpack((string)n!)).ToHashSet(StringComparer.Ordinal);

            var candidates = new List<(string Id, long Since, RedisValue[] Fields)>();
            var limit = now - RedisText.Microseconds(unroutableAfter);
            for (var skip = 0; candidates.Count < maxCount - marked.Count; skip += _unroutablePage)
            {
                var waiting = await database.SortedSetRangeByScoreWithScoresAsync(
                    _keys.Enqueued, double.NegativeInfinity, limit, Exclude.Stop, skip: skip, take: _unroutablePage).ConfigureAwait(false);
                var reads = waiting.Select(w => database.HashGetAsync(
                    _keys.Job((string)w.Element!), [RedisJobFields.Name, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey]))
                    .ToList();
                for (var i = 0; i < waiting.Length && candidates.Count < Math.Min(maxCount - marked.Count, _maxJobsPerScript); i++)
                {
                    var fields = await reads[i].ConfigureAwait(false);
                    if (!fields[0].IsNull && !routable.Contains((string)fields[0]!))
                    {
                        candidates.Add(((string)waiting[i].Element!, (long)waiting[i].Score, fields));
                    }
                }

                if (waiting.Length < _unroutablePage || candidates.Count >= _maxJobsPerScript)
                {
                    break;
                }
            }

            if (candidates.Count == 0)
            {
                return marked;
            }

            var call = new ScriptCall();
            call.Key(_keys.Nodes);
            call.Key(_keys.Enqueued);
            call.Key(_keys.State(JobState.Enqueued));
            call.Key(_keys.State(JobState.Unroutable));
            call.Add((exclude == Exclude.Start ? "(" : "") + RedisText.Integer((long)bound));
            call.Add(live.Length);
            foreach (var entry in live)
            {
                call.Add((string)entry.Element!);
                call.Add((long)entry.Score);
            }

            call.Add(candidates.Count);
            foreach (var (id, since, fields) in candidates)
            {
                var (name, queue, priority) = ((string)fields[0]!, (string)fields[1]!, (int)RedisText.ParseInteger((string)fields[2]!));
                call.Add(id);
                call.Add(call.Key(_keys.Job(id)));
                call.Add(call.Key(_keys.History(id)));
                call.Add(call.Key(_keys.Ready(queue, priority)));
                call.Add(call.Key(_keys.Priorities(queue)));
                call.Add(call.Key(_keys.Unroutable(name)));
                call.Add(priority);
                call.Add(since);
                call.Add(middle);
                call.AddWaiting(_keys, (string?)fields[3], (string?)fields[4]);
            }

            var reply = await RedisScripts.MarkUnroutable.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "mark the Unroutable jobs");
                continue;
            }

            var jobs = ((RedisResult[])reply!).Select(j => (RedisResult[])j!).Select(j => RedisJobRecord.From((string)j[0]!, j[1])!.ToJobInfo()).ToList();
            marked.AddRange(jobs);
            if (marked.Count >= maxCount || candidates.Count < _maxJobsPerScript)
            {
                return marked;
            }
        }
    }

    /// <summary>
    /// The lowest registry score of a live node: its last heartbeat less than <paramref name="nodeLostAfter"/> ago and no
    /// more than StaleNodeAge, whichever is later.
    /// </summary>
    private (double Bound, Exclude Exclude) LiveBound(long now, TimeSpan nodeLostAfter)
    {
        var lost = now - RedisText.Microseconds(nodeLostAfter);
        var stale = now - _staleNodeAge;
        return lost >= stale ? (lost, Exclude.Start) : (stale, Exclude.None);
    }

    /// <summary>Reads the queue and priority of jobs found in a set, and makes each one still there a move into Enqueued.</summary>
    private async Task<IReadOnlyList<Move>> MovesAsync(IDatabase database, IEnumerable<string> ids, Func<string, RedisValue[], Move> move)
    {
        var list = ids.ToList();
        var reads = list.Select(id => database.HashGetAsync(
            _keys.Job(id), [RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey])).ToList();
        var moves = new List<Move>();
        for (var i = 0; i < list.Count; i++)
        {
            var fields = await reads[i].ConfigureAwait(false);
            if (!fields[0].IsNull)
            {
                moves.Add(move(list[i], fields) with { ConcurrencyKey = (string?)fields[2], RateLimitKey = (string?)fields[3] });
            }
        }

        return moves;
    }

    /// <summary>Moves jobs into Enqueued with one enqueue-jobs script call; returns the ids it moved.</summary>
    private async Task<IReadOnlyList<string>> EnqueueAsync(IDatabase database, long now, IReadOnlyList<Move> moves)
    {
        if (moves.Count == 0)
        {
            return [];
        }

        var call = new ScriptCall();
        call.Add(call.Key(_keys.State(JobState.Enqueued)));
        call.Add(call.Key(_keys.Enqueued));
        call.Add(moves.Count);
        call.Add(_keys.NamespaceChannelName);
        var records = call.NextArgument;
        foreach (var _ in moves)
        {
            call.Add(0);
        }

        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            call.Set(records + i, RedisText.Integer(call.NextArgument));
            call.Add(move.Id);
            call.Add(RedisText.Integer((int)move.From));
            call.Add(call.Key(_keys.Job(move.Id)));
            call.Add(call.Key(_keys.History(move.Id)));
            call.Add(call.Key(_keys.Ready(move.Queue, move.Priority)));
            call.Add(call.Key(_keys.Priorities(move.Queue)));
            call.Add(call.Key(move.Source));
            call.Add(call.Key(_keys.State(move.From)));
            call.Add(move.MustBeDue ? "1" : "");
            call.Add(move.ClearsRetry ? "1" : "");
            call.Add(move.Priority);
            call.Add(_keys.QueueChannelName(move.Queue));
            call.Add(move.Middle);
            call.AddWaiting(_keys, move.ConcurrencyKey, move.RateLimitKey);
        }

        var reply = await RedisScripts.EnqueueJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
        return [.. ((RedisResult[])reply!).Select(r => (string)r!)];
    }

    /// <summary>A job's move into Enqueued from the state it was found in and the set that holds it there.</summary>
    private sealed record Move(
        string Id, JobState From, string Queue, int Priority, RedisKey Source, bool MustBeDue, bool ClearsRetry, string Middle)
    {
        public string? ConcurrencyKey { get; init; }

        public string? RateLimitKey { get; init; }
    }
}
