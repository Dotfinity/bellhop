using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Scheduling;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// Recurring jobs: their definitions, the occurrences they create, their last outcomes and the instants they missed.
internal sealed partial class RedisJobStore
{
    /// <summary>The most miss records one script call removes; a call with more makes several.</summary>
    private const int _maxMissesPerScript = 500;

    /// <inheritdoc/>
    /// <remarks>
    /// The names come from the namespace's set of recurring jobs, and each job from its hash, read in one more round trip;
    /// a store with no recurring job, at any layout version, has no such set and reads none.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var names = await database.SetMembersAsync(_keys.RecurringJobs).ConfigureAwait(false);
        var jobs = await ReadRecurringAsync(database, names.Select(n => (string)n!)).ConfigureAwait(false);
        return [.. jobs.OrderBy(j => j.Name, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>One read of the job's hash.</remarks>
    public async Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobName(name);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        return (await ReadRecurringAsync(database, [name]).ConfigureAwait(false)).SingleOrDefault();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The names come from the namespace's recurring jobs in byte order, a page at a time by the page-names script, and
    /// each job from its hash, read in one more round trip; a job removed between the two is passed over. Names are
    /// compared by Unicode code point, the byte order of their UTF-8 text. A recurring job written by a build of the
    /// layout before the names' set is not in it until its next write.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobPage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        return await PageByNameAsync(
            database, now, _keys.RecurringJobsByName, after, maxCount, names => ReadRecurringAsync(database, names), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write-recurring script call: it checks the store-wide register of names, stores the job with a new version
    /// from the namespace's version counter, and skips the occurrences of the name still waiting, in one step.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another namespace holds the recurring job's name.</exception>
    public async Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await WriteRecurringAsync(
            database, now, new RecurringScriptWrite("add", job.Name, null, job, RecurringOccurrenceSkipReason.Removed), "", ct).ConfigureAwait(false);
        if (reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == "HELD")
        {
            throw new InvalidOperationException(
                $"The recurring job \"{job.Name}\" cannot be added: recurring job names are unique across the store, and " +
                "another application's namespace holds this one. Give the recurring job another name.");
        }

        return reply.Resp2Type == ResultType.Array;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One decide-occurrences script call, which reads the occurrences that can be in the way, the recurring job's
    /// waiting ones and its started ones whose job is unfinished, from sets the scripts that finish, cancel or requeue
    /// those jobs keep; the store reads them first to name the keys of their jobs, and reads again when they changed.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The store is reconciling after a reset or on a new server: occurrences wait until the reconciliation ends.
    /// </exception>
    public async Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var name = occurrence.RecurringJobName;
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            var occurrences = await ReadOccurrencesAsync(database, name, plan, now).ConfigureAwait(false);
            if (await plan.CompleteAsync().ConfigureAwait(false))
            {
                var call = new ScriptCall();
                call.Add("create");
                var block = call.Add(0);
                var resolution = call.Add(0);
                var decision = call.Add(0);
                call.Set(block, RedisText.Integer(AddOccurrenceBlock(call, occurrences, now, node, creating: 1)));
                call.Set(decision, RedisText.Integer(AddDecision(call, occurrence, now, node)));
                call.Set(resolution, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
                AddGeneration(call);
                var (_, reply) = await EvaluateObservedAsync(RedisScripts.DecideOccurrences, database, call, now).ConfigureAwait(false);
                if (IsReconciling(reply))
                {
                    throw new InvalidOperationException(
                        $"No occurrence of the recurring job \"{name}\" was created: the Redis store is reconciling after a reset " +
                        "or on a new server, and claims and recurring occurrences are paused until the reconciliation ends, one " +
                        "lease duration after it started. Try again then.");
                }

                if (!IsStale(reply))
                {
                    return DecisionOf(name, ((RedisResult[])reply!)[0]);
                }
            }

            RequireAnotherRead(read, "create the occurrence");
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The names come from the namespace's set of recurring jobs with a waiting occurrence, in name order; each name's
    /// turn is one decide-occurrences script call, which starts or skips nothing when another node took the turn first.
    /// While the store is reconciling, or the script finds the generation marker missing or flagged, nothing starts.
    /// </remarks>
    public async Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (_readiness.State == RedisStoreState.Reconciling)
        {
            return [];
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var names = (await database.SetMembersAsync(_keys.RecurringWaiting).ConfigureAwait(false)).Select(n => (string)n!).Order(StringComparer.Ordinal);
        var decisions = new List<OccurrenceDecision>();
        foreach (var name in names)
        {
            if (decisions.Count == maxCount)
            {
                break;
            }

            // Once a turn has started or skipped occurrences the call goes on, as its caller must learn of them.
            var turnCt = decisions.Count == 0 ? ct : CancellationToken.None;
            if (await StartTurnAsync(database, now, name, maxCount - decisions.Count, node, turnCt).ConfigureAwait(false) is not { } turn)
            {
                break;
            }

            decisions.AddRange(turn);
        }

        return decisions;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        return RedisOccurrences.All(recurringJobName, await database.HashGetAllAsync(_keys.Occurrences(recurringJobName)).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Three round trips, not one consistent read: the newest ids of the name's occurrence ids, one ZRANGE by rank; their
    /// records, one HMGET of the occurrences hash; then, pipelined, the state and the history list of each occurrence's
    /// job. An occurrence or a job that changes between the reads shows as the later read finds it. The read never loads
    /// the occurrences hash whole, which grows by an entry with every occurrence.
    /// </para>
    /// <para>
    /// An occurrence an earlier build of the layout created, before the occurrence ids came, is not in them, so it is
    /// not read: docs/redis-key-layout.md says why no backfill runs.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var ids = await database.SortedSetRangeByRankAsync(_keys.OccurrenceIds(recurringJobName), -(long)maxCount, -1).ConfigureAwait(false);
        var records = ids.Length == 0 ? [] : await database.HashGetAsync(_keys.Occurrences(recurringJobName), ids).ConfigureAwait(false);
        var latest = new List<RecurringOccurrence>(ids.Length);
        for (var i = ids.Length - 1; i >= 0; i--)
        {
            if (!records[i].IsNull)
            {
                latest.Add(RedisOccurrences.Occurrence(recurringJobName, (string)ids[i]!, (string)records[i]!));
            }
        }

        var reads = latest
            .Select(o => o.JobId is { } jobId
                ? (State: database.HashGetAsync(_keys.Job(jobId), RedisJobFields.State), History: database.ListRangeAsync(_keys.History(jobId.Value)))
                : (State: null, History: null))
            .ToList();

        var runs = new List<RecurringOccurrenceRun>(latest.Count);
        for (var i = 0; i < latest.Count; i++)
        {
            var (stateRead, historyRead) = reads[i];
            var state = stateRead is null ? RedisValue.Null : await stateRead.ConfigureAwait(false);
            var history = historyRead is null ? [] : await historyRead.ConfigureAwait(false);
            runs.Add(state.IsNull
                ? RecurringOccurrenceRun.Of(latest[i], null, null)
                : RecurringOccurrenceRun.Of(
                    latest[i],
                    (JobState)RedisText.ParseInteger((string)state!),
                    RedisHistory.Read(history.Select(e => (string)e!), ImmutableDictionary<string, AttemptDetachment>.Empty)));
        }

        return runs;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Each namespace keeps the outcomes of its own recurring jobs' occurrences, so a name's outcome in one namespace is
    /// never replaced by another's. While another namespace holds the name, by the store-wide register of names, the name's
    /// last outcome is that namespace's, and this one reads none: a late job of an occurrence this namespace started
    /// before the name moved records its outcome here, where only a namespace that holds the name, or one after the name
    /// is free again, reads it.
    /// </remarks>
    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var holder = database.HashGetAsync(_keys.RecurringNames, recurringJobName);
        var outcome = database.HashGetAllAsync(_keys.Outcome(recurringJobName));
        var held = await holder.ConfigureAwait(false);
        var entries = await outcome.ConfigureAwait(false);
        return !held.IsNull && held != _namespace ? null : RedisOccurrences.Outcome(entries);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip: an HMGET of the names' holders in the store-wide register of names, and each name's outcome hash,
    /// sent together, as <see cref="GetLastOutcomeAsync"/> reads one. The reads are not one consistent state.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct)
    {
        var names = StorePages.ValidateRecurringJobNames(recurringJobNames, nameof(recurringJobNames));
        ct.ThrowIfCancellationRequested();
        var outcomes = new Dictionary<string, RecurringJobOutcome>(StringComparer.Ordinal);
        if (names.Count == 0)
        {
            return outcomes;
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var holders = database.HashGetAsync(_keys.RecurringNames, [.. names.Select(static n => (RedisValue)n)]);
        var reads = names.Select(n => database.HashGetAllAsync(_keys.Outcome(n))).ToList();
        var held = await holders.ConfigureAwait(false);
        for (var i = 0; i < names.Count; i++)
        {
            var entries = await reads[i].ConfigureAwait(false);
            if ((held[i].IsNull || held[i] == _namespace) && RedisOccurrences.Outcome(entries) is { } outcome)
            {
                outcomes.Add(names[i], outcome);
            }
        }

        return outcomes;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One range read of the NextRunAt set, which holds the Active jobs that have a NextRunAt, up to the store's time and
    /// the most asked for, then the jobs' hashes in one more round trip; a job changed between the two reads is left out
    /// when it is no longer Active and due. None while the store is reconciling, as no trigger lands then: the misfire
    /// policy handles the instants that pass meanwhile.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        if (_readiness.State == RedisStoreState.Reconciling)
        {
            return [];
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var names = await database.SortedSetRangeByScoreAsync(_keys.RecurringDue, double.NegativeInfinity, now, take: maxCount).ConfigureAwait(false);
        var jobs = await ReadRecurringAsync(database, names.Select(n => (string)n!)).ConfigureAwait(false);
        return [.. jobs.Where(j => RedisRecurringRecord.DueAt(j) <= now)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write-recurring script call. Its compare-and-set is on the job's version, which every write that lands gives
    /// anew from the namespace's version counter; a trigger also reads the store-wide maintenance pause, so the script
    /// spans store-wide keys. The skips of a write that stops the job, a trigger's occurrences, decided as
    /// <see cref="CreateOccurrenceAsync"/> decides one, and the miss record are written by the same call. A trigger loses,
    /// as to another write, while the generation marker is missing or flagged as reconciling.
    /// </remarks>
    public async Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        JobTransition.RequireNode(node, nameof(node));
        var replacement = write.Replacement;
        if (replacement is not null)
        {
            RecurringJobRecord.Validate(replacement, nameof(write));
        }

        ct.ThrowIfCancellationRequested();

        var read = write.Read;
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await WriteRecurringAsync(
            database,
            now,
            new RecurringScriptWrite("write", read.Name, read, replacement, StopReason(read, replacement))
            {
                IsTrigger = write.IsTrigger,
                LandsBefore = write.LandsBefore,
                Occurrences = write.Occurrences,
                Missed = write.Missed,
            },
            node,
            ct).ConfigureAwait(false);
        if (reply.IsNull)
        {
            return null;
        }

        var parts = (RedisResult[])reply!;
        var version = (string)parts[0]!;
        var written = replacement is null
            ? null
            : RedisRecurringRecord.From(read.Name, RedisRecurringRecord.Fields(replacement).Append((RedisRecurringRecord.Version, version)));
        var decisions = ((RedisResult[])parts[1]!).Select(d => DecisionOf(read.Name, d)).ToList();
        var miss = (RedisResult[])parts[2]!;
        return new RecurringJobWriteResult(
            written,
            decisions,
            write.Missed is { } missed && miss.Length == 2
                ? new RecurringMiss
                {
                    Id = RedisText.ParseInteger((string)miss[0]!),
                    RecurringJobName = read.Name,
                    FirstMissed = RedisText.Time(RedisText.Microseconds(missed.First)),
                    LastMissed = RedisText.Time(RedisText.Microseconds(missed.Last)),
                    MissedCount = missed.Count,
                    Occurrences = [.. decisions.Take(missed.CatchUpOccurrences).Select(d => d.Occurrence)],
                    DroppedCount = missed.Dropped,
                    DroppedBy = missed.DroppedBy,
                    RecordedAt = RedisText.Time(RedisText.ParseInteger((string)miss[1]!)),
                }
                : null);
    }

    /// <inheritdoc/>
    /// <remarks>One range read of the misses by id, then their records, in one more round trip.</remarks>
    public async Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var ids = await database.SortedSetRangeByScoreAsync(_keys.Misses, after, double.PositiveInfinity, Exclude.Start, take: maxCount).ConfigureAwait(false);
        if (ids.Length == 0)
        {
            return [];
        }

        var records = await database.HashGetAsync(_keys.MissRecords, ids).ConfigureAwait(false);
        var misses = new List<RecurringMiss>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            // A record removed between the two reads is left out, as one removed before the call.
            if (!records[i].IsNull)
            {
                misses.Add(RedisOccurrences.Miss((string)ids[i]!, (string)records[i]!));
            }
        }

        return misses;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The store reads the oldest records from the misses by recorded time, up to the count, and removes those still
    /// there and expired with the remove-misses script, up to 500 a call of it.
    /// </remarks>
    public async Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var before = now - RedisText.Microseconds(retention);
        var removed = 0;
        for (var pass = 1; removed < maxCount; pass++)
        {
            // Once records are removed the call goes on, as its caller must learn how many.
            if (removed == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var take = Math.Min(maxCount - removed, _maxMissesPerScript);
            var expired = await database.SortedSetRangeByScoreAsync(_keys.MissTimes, double.NegativeInfinity, before, Exclude.Stop, take: take)
                .ConfigureAwait(false);
            if (expired.Length == 0)
            {
                break;
            }

            var count = (int)(long)await RedisScripts.RemoveMisses.EvaluateAsync(
                database, [_keys.Misses, _keys.MissTimes, _keys.MissRecords], now, [RedisText.Integer(before), RedisText.Integer(expired.Length), .. expired]).ConfigureAwait(false);
            removed += count;
            if (expired.Length < take)
            {
                break;
            }

            // Every record read was removed meanwhile by another call: read again, a bounded number of times.
            if (count == 0)
            {
                RequireAnotherRead(pass, "remove expired miss records");
            }
        }

        return removed;
    }

    /// <summary>Why a write from the stored <paramref name="read"/> to <paramref name="replacement"/> stops the job; null when it does not.</summary>
    private static RecurringOccurrenceSkipReason? StopReason(RecurringJobRecord read, RecurringJobRecord? replacement) =>
        replacement switch
        {
            null => RecurringOccurrenceSkipReason.Removed,
            { State: RecurringJobState.Orphaned } when read.State != RecurringJobState.Orphaned => RecurringOccurrenceSkipReason.Orphaned,
            { State: RecurringJobState.Paused } when read.State == RecurringJobState.Active => RecurringOccurrenceSkipReason.Paused,
            _ => null,
        };

    /// <summary>The recurring jobs with the names, in their order, read in one round trip; a name no longer stored is left out.</summary>
    private async Task<IReadOnlyList<RecurringJobRecord>> ReadRecurringAsync(IDatabaseAsync database, IEnumerable<string> names)
    {
        var reads = names.Select(name => (Name: name, Read: database.HashGetAllAsync(_keys.Recurring(name)))).ToList();
        var jobs = new List<RecurringJobRecord>(reads.Count);
        foreach (var (name, read) in reads)
        {
            if (RedisRecurringRecord.From(name, await read.ConfigureAwait(false)) is { } job)
            {
                jobs.Add(job);
            }
        }

        return jobs;
    }

    /// <summary>
    /// Runs the write-recurring script for a write, with the recurring job's occurrences and what cancelling their jobs
    /// may resolve read first, and read again while other calls change them before the script runs. Returns its reply.
    /// </summary>
    private async Task<RedisResult> WriteRecurringAsync(IDatabase database, long now, RecurringScriptWrite write, string node, CancellationToken ct)
    {
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            var occurrences = await ReadOccurrencesAsync(database, write.Name, plan, now).ConfigureAwait(false);
            if (await plan.CompleteAsync().ConfigureAwait(false))
            {
                var call = WriteRecurringCall(now, write, occurrences, plan, node);
                var (_, reply) = await EvaluateObservedAsync(RedisScripts.WriteRecurring, database, call, now).ConfigureAwait(false);
                if (!IsStale(reply))
                {
                    // Only a write that wins answers an array; an add of a held or stored name and a lost write wrote nothing.
                    if (reply.Resp2Type == ResultType.Array)
                    {
                        NamespaceRecorded();
                    }

                    return reply;
                }
            }

            RequireAnotherRead(read, "write the recurring job");
        }
    }

    private ScriptCall WriteRecurringCall(long now, RecurringScriptWrite write, OccurrencesRead occurrences, ResolutionPlan plan, string node)
    {
        var name = write.Name;
        var call = new ScriptCall();
        call.Add(write.Mode);
        call.Add(name);
        call.Add(_namespace);
        call.Add(call.Key(_keys.Recurring(name)));
        call.Add(call.Key(_keys.RecurringDue));
        call.Add(call.Key(_keys.RecurringJobs));
        call.Add(call.Key(_keys.RecurringVersion));
        call.Add(call.Key(_keys.RecurringNames));
        call.Add(write.IsTrigger ? call.Key(_keys.Processing) : 0);
        call.Add(write.Read is { } read ? RedisText.Integer(read.Version) : "");

        // Whole microseconds rounded up, so a time between two of them still decides as the exact time would.
        call.Add(write.LandsBefore is { } landsBefore ? RedisText.Integer(MicrosecondsUp(landsBefore)) : "");
        call.Add(write.IsTrigger ? "1" : "");
        call.Add(write.IsTrigger && write.Read?.NextRunAt is { } next ? RedisText.Integer(MicrosecondsUp(next)) : "");
        call.Add(write.Stored is null ? "" : "1");
        call.Add(write.Stored is { } stored && RedisRecurringRecord.DueAt(stored) is { } due ? RedisText.Integer(due) : "");
        call.Add(write.Stop is { } stop ? RedisText.Integer((int)stop) : "");
        var block = call.Add(0);
        var resolution = call.Add(0);
        var miss = call.Add(0);
        call.Add(NamespaceRegistration(call));
        call.Add(call.Key(_keys.RecurringJobsByName));
        call.Add(write.Occurrences.Count);
        var decisions = write.Occurrences.Select(_ => call.Add(0)).ToList();
        var fields = write.Stored is null ? [] : RedisRecurringRecord.Fields(write.Stored);
        call.Add(fields.Count);
        foreach (var (field, value) in fields)
        {
            call.Add(field);
            call.Add(value);
        }

        call.Set(block, RedisText.Integer(AddOccurrenceBlock(call, occurrences, now, node, write.Occurrences.Count)));
        for (var i = 0; i < decisions.Count; i++)
        {
            call.Set(decisions[i], RedisText.Integer(AddDecision(call, write.Occurrences[i], now, node)));
        }

        if (write.Missed is { } missed)
        {
            var record = call.Add(call.Key(_keys.MissSequence));
            call.Add(call.Key(_keys.Misses));
            call.Add(call.Key(_keys.MissTimes));
            call.Add(call.Key(_keys.MissRecords));
            call.Add(RedisOccurrences.PackMiss(name, missed));
            call.Add(missed.CatchUpOccurrences);
            call.Set(miss, RedisText.Integer(record));
        }

        call.Set(resolution, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
        AddGeneration(call);
        return call;
    }

    /// <summary>
    /// Starts the earliest waiting occurrence of one recurring job when nothing before it holds it back, or skips its
    /// waiting occurrences when the job is no longer stored, in one decide-occurrences script call; null, with nothing
    /// changed, while the generation marker is missing or flagged as reconciling.
    /// </summary>
    private async Task<IReadOnlyList<OccurrenceDecision>?> StartTurnAsync(
        IDatabase database, long now, string name, int maxCount, string node, CancellationToken ct)
    {
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            var occurrences = await ReadOccurrencesAsync(database, name, plan, now).ConfigureAwait(false);
            NewJob? first = null;
            if (occurrences.Waiting.Count > 0)
            {
                var packed = await database.HashGetAsync(_keys.Occurrences(name), RedisOccurrences.JobPrefix + occurrences.Waiting[0]).ConfigureAwait(false);
                first = packed.IsNull ? null : RedisOccurrences.UnpackJob((string)packed!);
            }

            // A waiting occurrence without its job was started or skipped since it was read.
            if ((occurrences.Waiting.Count == 0 || first is not null) && await plan.CompleteAsync().ConfigureAwait(false))
            {
                var call = new ScriptCall();
                call.Add("start");
                var block = call.Add(0);
                var resolution = call.Add(0);
                call.Add(call.Key(_keys.Recurring(name)));
                call.Add(maxCount);
                var record = call.Add(0);
                call.Set(block, RedisText.Integer(AddOccurrenceBlock(call, occurrences, now, node, creating: 1)));
                if (first is not null)
                {
                    call.Set(record, RedisText.Integer(AddOccurrenceJob(call, first, now, node)));
                }

                call.Set(resolution, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
                AddGeneration(call);
                var (_, reply) = await EvaluateObservedAsync(RedisScripts.DecideOccurrences, database, call, now).ConfigureAwait(false);
                if (IsReconciling(reply))
                {
                    return null;
                }

                if (!IsStale(reply))
                {
                    return [.. ((RedisResult[])reply!).Select(d => DecisionOf(name, d))];
                }
            }

            RequireAnotherRead(read, "start the waiting occurrences");
        }
    }

    /// <summary>
    /// Reads what decides a recurring job's next occurrence: its waiting occurrences, its started ones whose job is
    /// unfinished with the fields of those jobs that name their keys, added to the plan as jobs a cancellation may
    /// resolve, and the job sequence number, from which the store names the keys of the jobs the call may create, or, when
    /// it read none, the number a missing counter starts from at <paramref name="now"/>.
    /// </summary>
    private async Task<OccurrencesRead> ReadOccurrencesAsync(IDatabase database, string name, ResolutionPlan plan, long now)
    {
        var sequence = database.StringGetAsync(_keys.Sequence);
        var waiting = database.SortedSetRangeByRankAsync(_keys.WaitingOccurrences(name));
        var activeRead = database.SortedSetRangeByRankAsync(_keys.ActiveOccurrences(name));
        var active = (await activeRead.ConfigureAwait(false)).Select(v => (string)v!).ToList();
        var records = active.Count == 0
            ? []
            : await database.HashGetAsync(_keys.Occurrences(name), [.. active.Select(id => (RedisValue)id)]).ConfigureAwait(false);
        var jobIds = records.Select(r => r.IsNull ? null : RedisOccurrences.JobOf((string)r!)).ToList();
        var fieldReads = jobIds.Select(id => id is null ? null : database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(_keyFields))).ToList();
        var entries = new List<ActiveOccurrence>(active.Count);
        for (var i = 0; i < active.Count; i++)
        {
            var fields = fieldReads[i] is { } fieldsRead ? await fieldsRead.ConfigureAwait(false) : null;
            entries.Add(fields is null || fields[0].IsNull
                ? new ActiveOccurrence(active[i], null, null, 0)
                : new ActiveOccurrence(active[i], jobIds[i], KeyFieldsOf(fields), plan.AddParent(jobIds[i]!)));
        }

        var based = await sequence.ConfigureAwait(false);
        var start = SequenceStart(now);
        return new OccurrencesRead(
            name,
            [.. (await waiting.ConfigureAwait(false)).Select(v => (string)v!)],
            entries,
            based.IsNull ? start : NoteSequence(RedisText.ParseInteger((string)based!)),
            start);
    }

    /// <summary>
    /// Appends the occurrence block Scripts/Parts/occur.lua reads, with the cancel records of the jobs of the active
    /// occurrences after it, and the keys of the ids the call may create; returns the block's ARGV position.
    /// </summary>
    private int AddOccurrenceBlock(ScriptCall call, OccurrencesRead read, long now, string node, int creating)
    {
        var name = read.Name;
        var block = call.Add(name);
        call.Add(call.Key(_keys.Occurrences(name)));
        call.Add(call.Key(_keys.WaitingOccurrences(name)));
        call.Add(call.Key(_keys.ActiveOccurrences(name)));
        call.Add(call.Key(_keys.Outcome(name)));
        call.Add(call.Key(_keys.RecurringWaiting));
        call.Add(call.Key(_keys.OccurrenceSequence));
        call.Add(call.Key(_keys.Sequence));
        call.Add(read.JobBase);
        var slots = creating == 0 ? 0 : creating + _spareIdSlots;
        call.Add(slots);
        call.Add(AddIdSlots(call, read.JobBase, slots));
        call.Add(_namespace == StoreNamespace.Default ? "" : "-" + _namespace);
        call.Add(_keys.NamespaceChannelName);
        call.Add(RedisHistory.AfterFrom(now, node, JobTransitionReason.Cancelled));
        call.Add(RedisHistory.AfterFrom(now, node, JobTransitionReason.Superseded));
        call.Add(call.Key(_keys.State(JobState.Cancelled)));
        call.Add(call.Key(_keys.Finished(JobState.Cancelled)));
        call.Add(ExpirySeconds(_retention.Cancelled));
        var alerts = call.Add(0);
        call.Add(read.Start);
        call.Add(read.Waiting.Count);
        foreach (var id in read.Waiting)
        {
            call.Add(id);
        }

        call.Add(read.Active.Count);
        var records = new List<(int Position, ActiveOccurrence Occurrence)>(read.Active.Count);
        foreach (var occurrence in read.Active)
        {
            call.Add(occurrence.Id);
            records.Add((call.Add(0), occurrence));
        }

        foreach (var (position, occurrence) in records)
        {
            if (occurrence is { JobId: { } job, Job: { } fields })
            {
                call.Set(position, RedisText.Integer(AddCancelRecord(call, job, fields, occurrence.Parent, 0)));
            }
        }

        call.Set(alerts, RedisText.Integer(AddAlertBlock(call)));
        call.Add(call.Key(_keys.AlertEvents(AlertLogs.Starts)));
        call.Add(call.Key(_keys.AlertReaders(AlertLogs.Starts)));
        call.Add(call.Key(_keys.AlertEvents(AlertLogs.Misses)));
        call.Add(call.Key(_keys.AlertReaders(AlertLogs.Misses)));
        call.Add(call.Key(_keys.OccurrenceIds(name)));
        return block;
    }

    /// <summary>Appends a decision record, its job's create record right after it; returns its ARGV position.</summary>
    private int AddDecision(ScriptCall call, NewOccurrence occurrence, long now, string node)
    {
        var decision = call.Add(RedisText.Integer((int)occurrence.OverlapPolicy));
        call.Add(occurrence.MaxQueuedOccurrences);
        call.Add(RedisOccurrences.ScheduledFor(occurrence.ScheduledFor));
        call.Add(RedisOccurrences.PackJob(occurrence.Job));
        var record = call.Add(0);
        call.Set(record, RedisText.Integer(AddOccurrenceJob(call, occurrence.Job, now, node)));
        return decision;
    }

    /// <summary>Appends the create record of an occurrence's job, enqueued when the occurrence starts; returns its ARGV position.</summary>
    private int AddOccurrenceJob(ScriptCall call, NewJob job, long now, string node)
    {
        var record = call.NextArgument;
        AddRecord(
            call,
            new PlannedJob(job, Code(JobState.Enqueued), null, 'i'),
            new JobRead(null, null),
            job.CorrelationId,
            RedisHistory.Middle(null, now, node, JobTransitionReason.Created));
        return record;
    }

    /// <summary>A decision as Scripts/Parts/occur.lua answers it.</summary>
    private static OccurrenceDecision DecisionOf(string name, RedisResult reply)
    {
        var parts = (RedisResult[])reply!;
        var id = (string)parts[0]!;
        var job = (string)parts[3]!;
        var skip = (string)parts[4]!;
        var occurrence = new RecurringOccurrence
        {
            Id = RedisText.ParseInteger(id),
            RecurringJobName = name,
            State = (RecurringOccurrenceState)RedisText.ParseInteger((string)parts[1]!),
            ScheduledFor = RedisText.Time(RedisText.ParseInteger((string)parts[2]!)),
            JobId = job.Length > 0 ? new JobId(job) : null,
            SkipReason = skip.Length > 0 ? (RecurringOccurrenceSkipReason)RedisText.ParseInteger(skip) : null,
        };
        var cancellations = ((RedisResult[])parts[6]!)
            .Select(c => (RedisResult[])c!)
            .Select(c => (Id: (string)c[0]!, Reply: (RedisResult[])c[1]!))
            .Select(c => new JobCancellation(
                RedisJobRecord.From(c.Id, c.Reply[2])!.ToJobInfo(), StateOf(c.Reply[0]), (long)c.Reply[1] == 1, Resolved(c.Reply[3])))
            .ToList();
        return new OccurrenceDecision(occurrence, job.Length > 0 ? RedisJobRecord.From(job, parts[5])!.ToJobInfo() : null, cancellations);
    }

    /// <summary>A time as whole microseconds since the Unix epoch, rounded up.</summary>
    private static long MicrosecondsUp(DateTimeOffset time)
    {
        var ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        return (ticks + TimeSpan.TicksPerMicrosecond - 1) / TimeSpan.TicksPerMicrosecond;
    }

    /// <summary>
    /// A write of a recurring job as the write-recurring script takes it: its mode ('add' or 'write'), the job as read
    /// (none for an add), the job it stores (none for a removal), and the reason the write skips the waiting occurrences.
    /// </summary>
    private sealed record RecurringScriptWrite(
        string Mode, string Name, RecurringJobRecord? Read, RecurringJobRecord? Stored, RecurringOccurrenceSkipReason? Stop)
    {
        public bool IsTrigger { get; init; }

        public DateTimeOffset? LandsBefore { get; init; }

        public IReadOnlyList<NewOccurrence> Occurrences { get; init; } = [];

        public MissedInstants? Missed { get; init; }
    }

    /// <summary>
    /// What the store read of a recurring job's occurrences, and the job sequence number, for one decision call, with the
    /// number a missing job or occurrence counter starts from.
    /// </summary>
    private sealed record OccurrencesRead(string Name, IReadOnlyList<string> Waiting, IReadOnlyList<ActiveOccurrence> Active, long JobBase, long Start);

    /// <summary>
    /// A started occurrence whose job was unfinished when read: its id, and its job's id and fields that name its keys,
    /// with the job's number among the resolution plan's parents, when the job is stored.
    /// </summary>
    private sealed record ActiveOccurrence(string Id, string? JobId, JobKeyFields? Job, int Parent);
}
