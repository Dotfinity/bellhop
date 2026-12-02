using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// Claims: the next job of a claim's queues, and one given job.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// The most ready-list entries one claim reads and hands its script, across its queues and priorities: a claim finds
    /// no job behind that many enqueued jobs it may not take, and the next claim, after one of them is taken, does.
    /// </summary>
    private const int ClaimCandidates = 100;

    /// <inheritdoc/>
    /// <remarks>
    /// The store reads the claim's queues' priorities and the heads of their ready lists, up to 100 entries in the claim's
    /// order, and the fields of those jobs that do not change; it hands the claim script those whose name the claim has.
    /// The script takes the first that is still enqueued and that the maintenance pause, the queue's pause and limit, the
    /// concurrency key, the rate limit and the LongRunning limit admit, all read in the script, and claims it in the same
    /// step. More than 100 enqueued jobs it may not take ahead of one it may hide that one from this claim.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        var queues = claim.Queues.Distinct(StringComparer.Ordinal).ToList();
        _wakeups.Claimed(queues);
        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var controls = database.HashGetAsync(
            _keys.Processing, [ControlFields.Maintenance, .. queues.Select(q => (RedisValue)ControlFields.Paused(q))]);
        var priorities = queues.Select(q => database.SortedSetRangeByRankAsync(_keys.Priorities(q))).ToList();
        var flags = await controls.ConfigureAwait(false);
        if (flags[0] == "1")
        {
            return null;
        }

        var lists = new List<(string Queue, int Priority, Task<RedisValue[]> Ids)>();
        for (var i = 0; i < queues.Count; i++)
        {
            var queuePriorities = await priorities[i].ConfigureAwait(false);
            if (flags[i + 1] == "1")
            {
                continue;
            }

            foreach (var priority in queuePriorities)
            {
                var value = RedisText.ParseInteger((string)priority!);
                lists.Add((queues[i], (int)value, database.ListRangeAsync(_keys.Ready(queues[i], (int)value), 0, ClaimCandidates - 1)));
            }
        }

        var entries = new List<(string Id, string Queue, int Priority)>();
        foreach (var (queue, priority, ids) in lists)
        {
            foreach (var id in await ids.ConfigureAwait(false))
            {
                if (entries.Count < ClaimCandidates)
                {
                    entries.Add(((string)id!, queue, priority));
                }
            }
        }

        var reads = entries.Select(e => database.HashGetAsync(_keys.Job(e.Id), CandidateFields)).ToList();
        var candidates = new List<Candidate>();
        for (var i = 0; i < entries.Count; i++)
        {
            var fields = await reads[i].ConfigureAwait(false);
            if (fields[0] == Enqueued && claim.Names.Contains((string)fields[1]!))
            {
                candidates.Add(new Candidate(entries[i].Id, entries[i].Queue, entries[i].Priority, (string?)fields[2], (string?)fields[3], fields[4] == "1"));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var call = ClaimCall("next", claim.Node, claim.LeaseDuration, claim.LongRunningLimit, now, candidates);
        var reply = await RedisScripts.ClaimJob.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
        return reply.IsNull ? null : Claimed(reply, now);
    }

    /// <inheritdoc/>
    public async Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        RequireRepresentable(now, leaseDuration, nameof(leaseDuration));
        var fields = await database.HashGetAsync(
            _keys.Job(jobId), [RedisJobFields.State, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey, RedisJobFields.LongRunning]).ConfigureAwait(false);
        if (fields[0] != Enqueued)
        {
            return new JobClaimById(JobClaimByIdOutcome.NotEnqueued);
        }

        var candidate = new Candidate(
            jobId.Value, (string)fields[1]!, (int)RedisText.ParseInteger((string)fields[2]!), (string?)fields[3], (string?)fields[4], fields[5] == "1");
        var call = ClaimCall("id", node, leaseDuration, null, now, [candidate]);
        var reply = await RedisScripts.ClaimJob.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
        if (reply.Resp2Type == ResultType.Array)
        {
            return new JobClaimById(Claimed(reply, now));
        }

        return new JobClaimById((string?)reply switch
        {
            "NOT_ENQUEUED" => JobClaimByIdOutcome.NotEnqueued,
            "CONTROLS" => JobClaimByIdOutcome.ProcessingControls,
            "KEY_HELD" => JobClaimByIdOutcome.ConcurrencyKeyHeld,
            "RATE_REACHED" => JobClaimByIdOutcome.RateLimitReached,
            var other => throw new InvalidOperationException($"The claim script answered \"{other}\", which is no claim's outcome."),
        });
    }

    private static readonly RedisValue[] CandidateFields =
        [RedisJobFields.State, RedisJobFields.Name, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey, RedisJobFields.LongRunning];

    private static readonly RedisValue Enqueued = ((int)JobState.Enqueued).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private ScriptCall ClaimCall(string mode, string node, TimeSpan leaseDuration, int? longRunningLimit, long now, IReadOnlyList<Candidate> candidates)
    {
        var call = new ScriptCall();
        call.Add(mode);
        call.Add(node);
        call.Add(RedisText.Microseconds(leaseDuration));
        call.Add(longRunningLimit is { } limit ? RedisText.Integer(limit) : "");
        call.Add(RedisHistory.Middle(JobState.Enqueued, now, node, JobTransitionReason.Claimed));
        call.Add(call.Key(_keys.Processing));
        call.Add(call.Key(_keys.Running));
        call.Add(call.Key(_keys.Throttles));
        call.Add(call.Key(_keys.Leases));
        call.Add(call.Key(_keys.State(JobState.Enqueued)));
        call.Add(call.Key(_keys.State(JobState.Processing)));
        call.Add(call.Key(_keys.Enqueued));
        call.Add(call.Key(_keys.LongRunning));
        call.Add(candidates.Count);
        foreach (var candidate in candidates)
        {
            call.Add(candidate.Id);
            call.Add(candidate.Queue);
            call.Add(candidate.Priority);
            call.Add(call.Key(_keys.Job(candidate.Id)));
            call.Add(call.Key(_keys.History(candidate.Id)));
            call.Add(call.Key(_keys.Ready(candidate.Queue, candidate.Priority)));
            call.Add(call.Key(_keys.Priorities(candidate.Queue)));
            call.Add(call.Key(_keys.Working(candidate.Queue, node)));
            call.Add(candidate.ConcurrencyKey is { } key ? call.Key(_keys.Concurrency(key)) : 0);
            call.Add(candidate.RateLimitKey is { } rate ? call.Key(_keys.Starts(rate)) : 0);
            call.Add(candidate.ConcurrencyKey ?? "");
            call.Add(candidate.RateLimitKey ?? "");
            call.Add(candidate.IsLongRunning ? "1" : "");
        }

        return call;
    }

    /// <summary>The job a claim script claimed, with its token and how long it waited since it last entered Enqueued.</summary>
    private static ClaimedJob Claimed(RedisResult reply, long now)
    {
        var parts = (RedisResult[])reply!;
        var record = RedisJobRecord.From((string)parts[0]!, parts[1])!;
        var enqueued = record.IntegerOf(RedisJobFields.EnqueuedAt) ?? now;
        var waited = now > enqueued ? TimeSpan.FromTicks((now - enqueued) * TimeSpan.TicksPerMicrosecond) : TimeSpan.Zero;
        return new ClaimedJob(record.ToJobInfo(), record[RedisJobFields.LeaseToken]!, waited);
    }

    /// <summary>Throws when the store's time plus <paramref name="duration"/> is past the latest representable time.</summary>
    private static void RequireRepresentable(long now, TimeSpan duration, string paramName)
    {
        var time = RedisText.Time(now);
        if (duration > DateTimeOffset.MaxValue - time)
        {
            throw new ArgumentOutOfRangeException(paramName, duration, $"The store's time {time:O} plus {paramName} is not a representable time.");
        }
    }

    /// <summary>A job a claim may take, with the fields of it that never change.</summary>
    private sealed record Candidate(string Id, string Queue, int Priority, string? ConcurrencyKey, string? RateLimitKey, bool IsLongRunning);
}
