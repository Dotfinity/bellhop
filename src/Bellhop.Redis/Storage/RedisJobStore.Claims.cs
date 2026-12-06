using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// Claims: the next job of a claim's queues, and one given job.
internal sealed partial class RedisJobStore
{
    /// <summary>The most candidates one claim script call is handed, and how many ready-list entries one read takes.</summary>
    private const int _claimWindow = 100;

    /// <summary>
    /// The most ready-list entries one claim reads, over every script call it makes: the bound of one claim's work.
    /// </summary>
    private const int _maxClaimEntries = 10 * _claimWindow;

    /// <summary>How long past its remembered lease deadline the store keeps a run that never got an end call.</summary>
    private static readonly TimeSpan _forgottenRunAge = TimeSpan.FromDays(1);

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The store reads the processing controls, the claim's queues' running counts and priorities, and leaves out a queue
    /// that is paused or at its limit. It then reads the heads of the other queues' ready lists in the claim's order,
    /// 100 entries a read, and the fields of those jobs that do not change, and gathers a window of up to 100 candidates:
    /// jobs still enqueued whose name the claim has, one per concurrency key, and no LongRunning job while the node is at
    /// its LongRunning limit. The script takes the first candidate that the maintenance pause, the queue's pause and
    /// limit, the concurrency key, the rate limit and the LongRunning limit admit, all read again in the script, and
    /// claims it in the same step. While it takes none and the lists hold more, the store gathers the next window and
    /// calls the script again with the same time.
    /// </para>
    /// <para>
    /// A claim reads at most 1,000 ready entries of the queues it does not leave out, so more than 1,000 enqueued jobs
    /// it may not take ahead of one it may hide that one from this claim; the next claim, after one of them is taken,
    /// reads past it.
    /// </para>
    /// <para>
    /// The script claims nothing while the namespace's generation marker is missing or flagged as reconciling, and a
    /// worker's script replaces a missing or older one in the same step. On a worker node the call first runs the duties
    /// of the marker: it ends a reconciliation that is due, or advances a marker unchanged for RecurringReconcileInterval;
    /// while the store is Reconciling it reads only the marker, and a call that ran no script that reads it reads it with
    /// the generation script, so an idle worker reads the marker every PollInterval.
    /// </para>
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        var queues = claim.Queues.Distinct(StringComparer.Ordinal).ToList();
        _wakeups.Claimed(queues);
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var read = await RunGenerationDutiesAsync(database, now).ConfigureAwait(false);
        if (_readiness.State == RedisStoreState.Reconciling)
        {
            if (!read)
            {
                await ReadGenerationAsync(database, now).ConfigureAwait(false);
            }

            return null;
        }

        var controls = database.HashGetAsync(
            _keys.Processing,
            [ControlFields.Maintenance, .. queues.SelectMany(q => new RedisValue[] { ControlFields.Paused(q), ControlFields.Limit(q) })]);
        var running = database.HashGetAsync(_keys.Running, [.. queues.Select(q => (RedisValue)q)]);
        var longRunning = claim.LongRunningLimit is null ? null : database.HashGetAsync(_keys.LongRunning, claim.Node);
        var priorities = queues.Select(q => database.SortedSetRangeByRankAsync(_keys.Priorities(q))).ToList();
        var flags = await controls.ConfigureAwait(false);
        var counts = await running.ConfigureAwait(false);
        if (flags[0] == "1")
        {
            await ReadIdleGenerationAsync(database, now, read).ConfigureAwait(false);
            return null;
        }

        var lists = new List<(string Queue, int Priority)>();
        for (var i = 0; i < queues.Count; i++)
        {
            var queuePriorities = await priorities[i].ConfigureAwait(false);
            if (!QueueAdmits(flags[(2 * i) + 1], flags[(2 * i) + 2], counts[i]))
            {
                continue;
            }

            lists.AddRange(queuePriorities.Select(p => (queues[i], (int)RedisText.ParseInteger((string)p!))));
        }

        var longRunningFull = longRunning is not null && RedisText.ParseInteger((string?)await longRunning.ConfigureAwait(false) ?? "0") >= claim.LongRunningLimit;
        var ready = new ReadyLists(database, _keys, lists);
        while (ready.Read < _maxClaimEntries && !ready.Ended)
        {
            var candidates = new List<Candidate>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (candidates.Count < _claimWindow && ready.Read < _maxClaimEntries && !ready.Ended)
            {
                var entries = await ready.NextAsync(Math.Min(_claimWindow - candidates.Count, _maxClaimEntries - ready.Read)).ConfigureAwait(false);
                var reads = entries.Select(e => database.HashGetAsync(_keys.Job(e.Id), RedisJobFields.Read(_candidateFields))).ToList();
                for (var i = 0; i < entries.Count; i++)
                {
                    var fields = await reads[i].ConfigureAwait(false);
                    var candidate = new Candidate(entries[i].Id, entries[i].Queue, entries[i].Priority, (string?)fields[2], (string?)fields[3], fields[4] == "1");
                    if (fields[0] == _enqueued && claim.Names.Contains((string)fields[1]!)
                        && !(candidate.IsLongRunning && longRunningFull)
                        && (candidate.ConcurrencyKey is not { } key || keys.Add(key)))
                    {
                        candidates.Add(candidate);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                continue;
            }

            var call = ClaimCall("next", claim.Node, claim.LeaseDuration, claim.LongRunningLimit, now, candidates);
            var (generation, reply) = await EvaluateObservedAsync(RedisScripts.ClaimJob, database, call, now).ConfigureAwait(false);
            read = true;
            if (!reply.IsNull)
            {
                return Claimed(reply, now, generation);
            }

            // The pause holds for every candidate.
            if (generation.Paused)
            {
                return null;
            }
        }

        await ReadIdleGenerationAsync(database, now, read).ConfigureAwait(false);
        return null;
    }

    /// <inheritdoc/>
    public async Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        RequireRepresentable(now, leaseDuration, nameof(leaseDuration));
        var fields = await database.HashGetAsync(
            _keys.Job(jobId), [RedisJobFields.State, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey, RedisJobFields.LongRunning]).ConfigureAwait(false);
        if (fields[0] != _enqueued)
        {
            return new JobClaimById(JobClaimByIdOutcome.NotEnqueued);
        }

        var candidate = new Candidate(
            jobId.Value, (string)fields[1]!, (int)RedisText.ParseInteger((string)fields[2]!), (string?)fields[3], (string?)fields[4], fields[5] == "1");
        var call = ClaimCall("id", node, leaseDuration, null, now, [candidate]);
        var (generation, reply) = await EvaluateObservedAsync(RedisScripts.ClaimJob, database, call, now).ConfigureAwait(false);
        if (reply.Resp2Type == ResultType.Array)
        {
            return new JobClaimById(Claimed(reply, now, generation));
        }

        // The pause after a reset stops every claim of the store, as a processing control does.
        return new JobClaimById((string?)reply switch
        {
            "NOT_ENQUEUED" => JobClaimByIdOutcome.NotEnqueued,
            _reconcilingReply or "CONTROLS" => JobClaimByIdOutcome.ProcessingControls,
            "KEY_HELD" => JobClaimByIdOutcome.ConcurrencyKeyHeld,
            "RATE_REACHED" => JobClaimByIdOutcome.RateLimitReached,
            var other => throw new InvalidOperationException($"The claim script answered \"{other}\", which is no claim's outcome."),
        });
    }

    private static readonly ImmutableArray<RedisValue> _candidateFields =
        [RedisJobFields.State, RedisJobFields.Name, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey, RedisJobFields.LongRunning];

    private static readonly RedisValue _enqueued = ((int)JobState.Enqueued).ToString(System.Globalization.CultureInfo.InvariantCulture);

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
            call.AddWaiting(_keys, candidate.ConcurrencyKey, candidate.RateLimitKey);
            call.AddHolding(_keys, candidate.ConcurrencyKey);
        }

        AddGeneration(call);
        return call;
    }

    /// <summary>On a worker, reads the marker when the claim ran no script that reads it.</summary>
    private async Task ReadIdleGenerationAsync(IDatabaseAsync database, long now, bool read)
    {
        if (!read && _generation.IsWorker)
        {
            await ReadGenerationAsync(database, now).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The job a claim script claimed, with its token and how long it waited since it last entered Enqueued. The store
    /// remembers the run with the generation read of <paramref name="claimRead"/>, the claim's script, and the node's epoch
    /// now that the reply was taken in.
    /// </summary>
    private ClaimedJob Claimed(RedisResult reply, long now, RedisGenerationRead claimRead)
    {
        var parts = (RedisResult[])reply!;
        var record = RedisJobRecord.From((string)parts[0]!, parts[1])!;
        var token = record[RedisJobFields.LeaseToken]!;
        NoteSequence(record.IntegerOf(RedisJobFields.Sequence) ?? 0);

        // A run whose lease the store refused to renew, or whose end the node gave up, never gets an end call, so its
        // memory would stay: a run a day past its lease is let go. Its outcome is then no longer kept after a reset.
        if (_runs.PruneDue(now))
        {
            _runs.ForgetLeasesEndedBefore(now - RedisText.Microseconds(_forgottenRunAge));
        }

        _runs.Remember(
            token, new RedisRun(record, claimRead.Marker, claimRead.LastReset, _generation.Epoch, record.IntegerOf(RedisJobFields.LeaseExpiresAt)!.Value));
        var enqueued = record.IntegerOf(RedisJobFields.EnqueuedAt) ?? now;
        var waited = now > enqueued ? TimeSpan.FromTicks((now - enqueued) * TimeSpan.TicksPerMicrosecond) : TimeSpan.Zero;
        return new ClaimedJob(record.ToJobInfo(), token, waited);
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

    /// <summary>
    /// Whether the read of a queue's pause, limit and running count admits a claim; the claim script checks them again.
    /// </summary>
    private static bool QueueAdmits(RedisValue paused, RedisValue limit, RedisValue running) =>
        paused != "1" && (limit.IsNull || (running.IsNull ? 0 : RedisText.ParseInteger((string)running!)) < RedisText.ParseInteger((string)limit!));

    /// <summary>A job a claim may take, with the fields of it that never change.</summary>
    private sealed record Candidate(string Id, string Queue, int Priority, string? ConcurrencyKey, string? RateLimitKey, bool IsLongRunning);
}
