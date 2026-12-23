using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// A processing run: its lease's renewal, its end by success, failure, cancellation or hand-back, its detachment, the
// recovery of an expired lease, and the result a success stores.
internal sealed partial class RedisJobStore
{
    /// <summary>The most jobs one script call takes back from expired leases; a call with more makes several.</summary>
    private const int _maxJobsPerScript = 500;

    private static readonly ImmutableArray<RedisValue> _runFields =
    [
        RedisJobFields.State, RedisJobFields.LeaseToken, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.ConcurrencyKey,
        RedisJobFields.UniqueKey, RedisJobFields.LeaseOwner, RedisJobFields.LongRunning, RedisJobFields.BatchId, RedisJobFields.Condition,
        RedisJobFields.Recurring, RedisJobFields.Attempt, RedisJobFields.Name, RedisJobFields.RateLimitKey,
        RedisJobFields.CancellationRequested,
    ];

    private static readonly RedisValue _processing = ((int)JobState.Processing).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    /// <remarks>
    /// The script reads the generation marker first, and a worker's script replaces a missing or older one. When the job's
    /// hash is missing and this store claimed the run, a reset may have erased it: the store re-creates the record, with
    /// the lease renewed, where the recreate-run script allows it, and renews once more when the hash is there again.
    /// </remarks>
    public async Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            var call = new ScriptCall();
            call.Key(_keys.Job(jobId));
            call.Key(_keys.Leases);
            call.Add(jobId.Value);
            call.Add(leaseToken);
            call.Add(RedisText.Microseconds(leaseDuration));
            AddGeneration(call);
            var (_, reply) = await EvaluateObservedAsync(RedisScripts.RenewLease, database, call, now).ConfigureAwait(false);
            if (reply.IsNull)
            {
                return null;
            }

            if (!IsReply(reply, _missingReply))
            {
                var renewed = RedisText.ParseInteger((string)reply!);
                _runs.Renewed(leaseToken, renewed);
                return RedisText.Time(renewed);
            }

            if (attempt > 1 || !TryGetRun(jobId, leaseToken, out var run))
            {
                return null;
            }

            var recreation = await RecreateRunAsync(database, now, leaseToken, run, RedisText.Microseconds(leaseDuration), ct).ConfigureAwait(false);
            if (recreation.Deadline is { } deadline)
            {
                return RedisText.Time(deadline);
            }

            if (!recreation.Present)
            {
                return null;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Reads the job's fields that name its keys, with its awaiting continuations, then runs the end-runs script. When a
    /// reset erased the record of a run this store claimed, the outcome is kept in a minimal record instead
    /// (<see cref="RecordOutcomeAsync"/>), unless the store was not reset since the claim, also when the record was there at
    /// the read and gone when the script ran. The store forgets the run once the call has a reply that ends it or shows it
    /// is no longer this run's to end.
    /// </remarks>
    public async Task<RunEnded?> EndRunAsync(JobId jobId, string leaseToken, string node, RunOutcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(outcome);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        // A hand-back at shutdown has no outcome to keep once a reset erased the record.
        var keepsOutcome = outcome.State != JobState.Enqueued;
        var mode = ModeOf(outcome);
        var middle = RedisHistory.Middle(JobState.Processing, now, node, outcome.Reason, outcome.Failure);
        for (var attempt = 1; ; attempt++)
        {
            // The job's awaiting continuations are read in the same round trip as its fields.
            var plan = new ResolutionPlan(database, _keys);
            plan.AddParent(jobId.Value);
            var fieldsRead = database.HashGetAsync(_keys.Job(jobId), RedisJobFields.Read(_runFields));

            // Awaited together, so neither read is left unobserved when the other fails or the run is not this call's to end.
            await Task.WhenAll(fieldsRead, plan.WhenReadAsync()).ConfigureAwait(false);
            var fields = await fieldsRead.ConfigureAwait(false);

            // A reset may have erased the record of a run this store claimed: its outcome is kept in a minimal record. A
            // record there again ends the run as usual.
            if (fields[0].IsNull && keepsOutcome && TryGetRun(jobId, leaseToken, out var run))
            {
                if (await RecordOutcomeAsync(database, now, outcome, node, run).ConfigureAwait(false) is not { } written)
                {
                    RequireAnotherRead(attempt, "end the run");
                    continue;
                }

                _runs.Forget(leaseToken);
                return written ? new RunEnded(KeptState(outcome), ResolvedContinuations.None) : null;
            }

            if (fields[1] != leaseToken || RunEndOf(mode, jobId.Value, fields, leaseToken, middle) is not { } end)
            {
                _runs.Forget(leaseToken);
                return null;
            }

            // A requested cancellation is never withdrawn from a run, so the script stores no retry for it.
            long? retryAt = null;
            if (outcome.RetryDelay is { } delay && fields[^1] != "1")
            {
                RequireRepresentable(now, delay, nameof(outcome));
                retryAt = RedisText.Microseconds(RedisText.Time(now) + delay);
            }

            end = end with
            {
                Parameters = outcome.Parameters,
                Result = outcome.Result,
                RetryAt = retryAt,
                CancelledMiddle = outcome.YieldsToCancellation
                    ? RedisHistory.Middle(JobState.Processing, now, node, JobTransitionReason.Cancelled, outcome.Failure)
                    : null,
            };
            var reply = await EndRunsAsync(database, now, [end], node, ct, plan).ConfigureAwait(false);
            var ended = (RedisResult[])reply[0]!;

            // A reset between the read and the script erases the record the read found: read again, so the run's outcome is
            // kept in a minimal record rather than lost with it.
            if (ended.Length == 0 && keepsOutcome && TryGetRun(jobId, leaseToken, out _)
                && (await database.HashGetAsync(_keys.Job(jobId), RedisJobFields.State).ConfigureAwait(false)).IsNull)
            {
                RequireAnotherRead(attempt, "end the run");
                continue;
            }

            _runs.Forget(leaseToken);
            return ended.Length == 0
                ? null
                : new RunEnded((JobState)(int)RedisText.ParseInteger((string)((RedisResult[])ended[0]!)[1]!), Resolved(reply[1]));
        }
    }

    private static string ModeOf(RunOutcome outcome) => outcome.State switch
    {
        JobState.Succeeded => "succeed",
        JobState.Failed => "retry",
        JobState.DeadLettered => "dead",
        JobState.Cancelled => "cancel",
        _ => "release",
    };

    /// <inheritdoc/>
    public async Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var fields = (await database.HashGetAllAsync(_keys.Result(jobId.Value)).ConfigureAwait(false))
            .ToStringDictionary();
        if (!fields.TryGetValue("size", out var size))
        {
            return null;
        }

        return fields.TryGetValue("json", out var json) ? StoredResult.Of(json) : StoredResult.Dropped(RedisText.ParseInteger(size));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The store reads the expired leases from the lease set, earliest deadline first, and the fields of those jobs; the
    /// script takes back each that is still processing under the lease read and whose deadline has passed, up to 500 per
    /// call of it.
    /// </remarks>
    public async Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var middle = RedisHistory.Middle(JobState.Processing, now, node, JobTransitionReason.Interrupted);
        var recovered = new List<JobInfo>();
        var resolved = new List<JobInfo>();
        var batches = new List<BatchInfo>();
        for (var pass = 1; recovered.Count < maxCount; pass++)
        {
            // Once a pass has taken jobs back the call goes on, as its caller must learn of them.
            var untouched = recovered.Count == 0 && resolved.Count == 0 && batches.Count == 0;
            var passCt = untouched ? ct : CancellationToken.None;
            passCt.ThrowIfCancellationRequested();
            var take = Math.Min(maxCount - recovered.Count, _maxJobsPerScript);
            var expired = await database.SortedSetRangeByScoreAsync(_keys.Leases, double.NegativeInfinity, now, Exclude.Stop, skip: 0, take: take)
                .ConfigureAwait(false);
            if (expired.Length == 0)
            {
                break;
            }

            var reads = expired.Select(id => database.HashGetAsync(_keys.Job((string)id!), RedisJobFields.Read(_runFields))).ToList();
            var ends = new List<RunEnd>();
            for (var i = 0; i < expired.Length; i++)
            {
                if (RunEndOf("recover", (string)expired[i]!, await reads[i].ConfigureAwait(false), null, middle) is { } end)
                {
                    ends.Add(end);
                }
            }

            var reply = ends.Count == 0 ? null : await EndRunsAsync(database, now, ends, node, passCt).ConfigureAwait(false);
            var moved = reply is null ? [] : (RedisResult[])reply[0]!;
            recovered.AddRange(moved.Select(m => (RedisResult[])m!).Select(m => RedisJobRecord.From((string)m[0]!, m[1])!.ToJobInfo()));
            if (reply is not null)
            {
                var each = Resolved(reply[1]);
                resolved.AddRange(each.Jobs);
                batches.AddRange(each.Batches);
            }

            if (expired.Length < take)
            {
                break;
            }

            // Every job read was moved meanwhile by another call: read again, a bounded number of times.
            if (moved.Length == 0)
            {
                RequireAnotherRead(pass, "take back expired leases");
            }
        }

        return new LeaseRecovery(
            recovered, resolved.Count == 0 && batches.Count == 0 ? ResolvedContinuations.None : new ResolvedContinuations(resolved, batches));
    }

    /// <inheritdoc/>
    public async Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        if (!Enum.IsDefined(detachment))
        {
            throw new ArgumentOutOfRangeException(nameof(detachment), detachment, "The reason is not a defined value.");
        }

        ct.ThrowIfCancellationRequested();

        // A token is the job's id, a hyphen and the claim's number: one of another form started no attempt of this job.
        var prefix = jobId.Value + "-";
        if (!leaseToken.StartsWith(prefix, StringComparison.Ordinal)
            || !long.TryParse(leaseToken.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var claim) || claim < 1)
        {
            return false;
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.RecordDetachment.EvaluateAsync(
            database, [_keys.Job(jobId)], now, leaseToken, claim, (int)detachment).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <summary>The end of a run as the script takes it, from the job's fields; null when the job is not processing.</summary>
    private static RunEnd? RunEndOf(string mode, string id, RedisValue[] fields, string? leaseToken, string middle) =>
        fields[0] != _processing
            ? null
            : new RunEnd(
                mode,
                id,
                leaseToken ?? (string)fields[1]!,
                (string)fields[2]!,
                (int)RedisText.ParseInteger((string)fields[3]!),
                (string?)fields[4],
                (string?)fields[5],
                (string)fields[6]!,
                fields[7] == "1",
                fields[9].IsNull ? (string?)fields[8] : null,
                (string?)fields[10],
                (int)RedisText.ParseInteger((string)fields[11]!),
                (string)fields[12]!,
                (string?)fields[13],
                middle);

    /// <summary>
    /// Runs the end-runs script for the ends, with what their jobs' ends may resolve, read first and read again while
    /// other calls change it before the script runs.
    /// </summary>
    private async Task<RedisResult[]> EndRunsAsync(
        IDatabase database, long now, IReadOnlyList<RunEnd> ends, string node, CancellationToken ct, ResolutionPlan? started = null)
    {
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = read == 1 && started is not null ? started : new ResolutionPlan(database, _keys);
            var parents = ends.Select(e => plan.AddParent(e.Id)).ToList();
            foreach (var end in ends)
            {
                if (end.BatchId is { } batch)
                {
                    plan.AddBatch(batch);
                }
            }

            if (await plan.CompleteAsync().ConfigureAwait(false))
            {
                var (_, reply) = await EvaluateObservedAsync(RedisScripts.EndRuns, database, EndRunsCall(now, ends, node, plan, parents), now)
                    .ConfigureAwait(false);
                if (!IsStale(reply))
                {
                    return (RedisResult[])reply!;
                }
            }

            RequireAnotherRead(read, "end the runs");
        }
    }

    private ScriptCall EndRunsCall(long now, IReadOnlyList<RunEnd> ends, string node, ResolutionPlan plan, List<int> parents)
    {
        var call = new ScriptCall();
        call.Add(ends.Count);
        call.Add(ExpirySeconds(_retention.Succeeded));
        call.Add(ExpirySeconds(_retention.Cancelled));
        call.Add(ExpirySeconds(_retention.DeadLettered));
        call.Add(call.Key(_keys.Leases));
        call.Add(call.Key(_keys.State(JobState.Processing)));
        call.Add(call.Key(_keys.Running));
        call.Add(call.Key(_keys.LongRunning));
        call.Add(call.Key(_keys.CancelRequested));
        call.Add(call.Key(_keys.Processing));
        call.Add(call.Key(_keys.State(JobState.Enqueued)));
        call.Add(call.Key(_keys.State(JobState.Succeeded)));
        call.Add(call.Key(_keys.State(JobState.Failed)));
        call.Add(call.Key(_keys.State(JobState.DeadLettered)));
        call.Add(call.Key(_keys.State(JobState.Cancelled)));
        call.Add(call.Key(_keys.Finished(JobState.Succeeded)));
        call.Add(call.Key(_keys.Finished(JobState.DeadLettered)));
        call.Add(call.Key(_keys.Finished(JobState.Cancelled)));
        call.Add(call.Key(_keys.Retry));
        call.Add(call.Key(_keys.Enqueued));
        call.Add(_keys.NamespaceChannelName);
        call.Add(_keys.ControlsChannelName);
        call.Add(call.Key(_keys.SucceededRuns));
        call.Add(call.Key(_keys.FailedAttempts));
        var block = call.Add(0);
        var alerts = call.Add(0);
        var records = call.NextArgument;
        foreach (var _ in ends)
        {
            call.Add(0);
        }

        for (var i = 0; i < ends.Count; i++)
        {
            var end = ends[i];
            call.Set(records + i, RedisText.Integer(call.NextArgument));
            call.Add(end.Mode);
            call.Add(end.Id);
            call.Add(end.LeaseToken);
            call.Add(call.Key(_keys.Job(end.Id)));
            call.Add(call.Key(_keys.History(end.Id)));
            call.Add(call.Key(_keys.Working(end.Queue, end.Owner)));
            call.Add(end.ConcurrencyKey is { } key ? call.Key(_keys.Concurrency(key)) : 0);
            call.Add(end.UniqueKey is { } unique ? call.Key(_keys.Unique(unique)) : 0);
            call.Add(call.Key(_keys.Result(end.Id)));
            call.Add(call.Key(_keys.Log(end.Id)));
            call.Add(call.Key(_keys.Ready(end.Queue, end.Priority)));
            call.Add(call.Key(_keys.Priorities(end.Queue)));
            call.Add(end.Queue);
            call.Add(end.Priority);
            call.Add(end.Middle);
            call.Add(end.RetryAt is { } at ? RedisText.Integer(at) : "");
            call.Add(end.CancelledMiddle ?? "");
            call.Add(_keys.QueueChannelName(end.Queue));
            call.Add(end.Owner);
            call.Add(end.IsLongRunning ? "1" : "");
            call.Add(call.Key(_keys.Entries(end.Id)));
            call.Add(parents[i]);
            call.Add(end.BatchId is { } batch ? plan.BatchNumber(batch) : 0);
            AddOccurrenceKeys(call, end.Recurring);
            if (end.Mode is "retry" or "dead")
            {
                var log = AlertLogs.Failures(end.Attempt);
                call.Add(call.Key(_keys.AlertEvents(log)));
                call.Add(call.Key(_keys.AlertReaders(log)));
            }
            else
            {
                call.Add(0);
                call.Add(0);
            }

            call.Add(call.Key(_keys.Rate(end.Name)));
            call.AddWaiting(_keys, end.ConcurrencyKey, end.RateLimitKey);
            call.AddHolding(_keys, end.ConcurrencyKey);
            if (end.Parameters is { } parameters)
            {
                call.Add(parameters.Count);
                foreach (var (name, value) in parameters)
                {
                    call.Add(RedisJobFields.ParameterPrefix + name);
                    call.Add(value);
                }
            }
            else
            {
                call.Add("-");
            }

            switch (end.Result)
            {
                case null:
                    call.Add("");
                    break;
                case { Json: { } json } stored:
                    call.Add("json");
                    call.Add(json);
                    call.Add(stored.Size);
                    break;
                case var dropped:
                    call.Add("dropped");
                    call.Add(dropped.Size);
                    break;
            }
        }

        call.Set(block, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
        call.Set(alerts, RedisText.Integer(AddAlertBlock(call)));
        call.Add(call.Key(_keys.AlertEvents(AlertLogs.DeadLetters)));
        call.Add(call.Key(_keys.AlertReaders(AlertLogs.DeadLetters)));
        call.Add(call.Key(_keys.RateTotals));
        call.Add(now - RedisText.Microseconds(NotificationRule.MaxDuration));
        AddGeneration(call);
        return call;
    }

    /// <summary>
    /// The jobs and batches a write resolved, as a script's reply lists them (Scripts/Parts/resolve.lua): the jobs, then
    /// the batches, as {id, fields and values} each. A transition resolves the continuations and batches of the jobs it
    /// finishes in the same script, and reports them here.
    /// </summary>
    private static ResolvedContinuations Resolved(RedisResult reply)
    {
        var parts = (RedisResult[])reply!;
        var jobs = (RedisResult[])parts[0]!;
        var batches = (RedisResult[])parts[1]!;
        return jobs.Length == 0 && batches.Length == 0
            ? ResolvedContinuations.None
            : new ResolvedContinuations(
                [.. jobs.Select(j => (RedisResult[])j!).Select(j => RedisJobRecord.From((string)j[0]!, j[1])!.ToJobInfo())],
                [.. batches.Select(b => (RedisResult[])b!).Select(b => BatchRecord((string)b[0]!, b[1]))]);
    }

    /// <summary>The expiry of a job finished in a state with <paramref name="retention"/>, in whole seconds as EXPIRE takes it.</summary>
    private static long ExpirySeconds(TimeSpan retention) => WholeSeconds(retention + ExpiryGrace);

    /// <summary>A span in whole seconds, rounded up.</summary>
    private static long WholeSeconds(TimeSpan span) => (span.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;

    /// <summary>How a run ends, with the fields of its job that name the keys the end changes.</summary>
    private sealed record RunEnd(
        string Mode,
        string Id,
        string LeaseToken,
        string Queue,
        int Priority,
        string? ConcurrencyKey,
        string? UniqueKey,
        string Owner,
        bool IsLongRunning,
        string? BatchId,
        string? Recurring,
        int Attempt,
        string Name,
        string? RateLimitKey,
        string Middle)
    {
        public IReadOnlyDictionary<string, string>? Parameters { get; init; }

        public StoredResult? Result { get; init; }

        public long? RetryAt { get; init; }

        /// <summary>The middle of the transition to Cancelled, for an end that yields to a requested cancellation; null for any other.</summary>
        public string? CancelledMiddle { get; init; }
    }
}
