using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// Removing jobs whole: a deletion, retention's removal of expired jobs, and of finished batches with their members, all
// through the remove-jobs script.
internal sealed partial class RedisJobStore
{
    // How many finished batches one read of the finished set takes.
    private const int BatchPage = 100;

    // The fields KeyFieldsOf reads, then the time of the latest transition.
    private static readonly RedisValue[] ExpiryFields =
    [
        RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Name, RedisJobFields.UniqueKey, RedisJobFields.ParentId,
        RedisJobFields.Condition, RedisJobFields.BatchId, RedisJobFields.State, RedisJobFields.Recurring, RedisJobFields.ChangedAt,
    ];

    private static readonly JobState[] FinishedStates = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    /// <inheritdoc/>
    /// <remarks>
    /// The janitor of the retention the job's expiry also keeps: it finds the jobs in the sets of finished jobs, scored by
    /// the time they finished, with ZRANGEBYSCORE ... LIMIT, so it never waits for an expiry to fire. Each job is removed
    /// with every key and index entry of it, and a job whose hash has already expired has its index entries trimmed
    /// through its entries set; those count against <paramref name="maxCount"/> but are not returned, as the job cannot
    /// be read any more. Members of a batch that is open or completed are passed over.
    /// </remarks>
    public async Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var before = Before(now, succeededRetention, deadLetteredRetention, cancelledRetention);
        var removed = new List<JobInfo>();
        var resolved = new List<JobInfo>();
        var batches = new List<BatchInfo>();
        var budget = maxCount;
        for (var s = 0; s < FinishedStates.Length && budget > 0; s++)
        {
            // Jobs passed over stay at the front of the set, so the next read starts after them.
            var skip = 0;
            while (budget > 0)
            {
                var take = Math.Min(budget, MaxJobsPerScript);
                var ids = await database.SortedSetRangeByScoreAsync(
                    _keys.Finished(FinishedStates[s]), double.NegativeInfinity, before[s], Exclude.Stop, skip: skip, take: take).ConfigureAwait(false);
                if (ids.Length == 0)
                {
                    break;
                }

                var pass = await RemoveExpiredAsync(database, now, node, [.. ids.Select(i => (string)i!)], before).ConfigureAwait(false);
                removed.AddRange(pass.Removed);
                resolved.AddRange(pass.Resolved.Jobs);
                batches.AddRange(pass.Resolved.Batches);
                budget -= pass.Removed.Count + pass.Trimmed;
                skip += ids.Length - pass.Removed.Count - pass.Trimmed;
                if (ids.Length < take)
                {
                    break;
                }
            }
        }

        return new JobRemoval(removed, resolved.Count == 0 && batches.Count == 0 ? ResolvedContinuations.None : new ResolvedContinuations(resolved, batches));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The batches that completed or succeeded are kept in a set by batch sequence, which the call reads lowest first;
    /// a batch qualifies by its members' states and the times they entered them. Each batch is removed by one script call
    /// with all of its members, however many it has, as the contract makes it one step.
    /// </remarks>
    public async Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var before = Before(now, succeededRetention, deadLetteredRetention, cancelledRetention);
        var removals = new List<BatchRemoval>();
        var membersRemoved = 0;
        var after = double.NegativeInfinity;
        while (removals.Count < maxCount)
        {
            var page = await database.SortedSetRangeByScoreWithScoresAsync(
                _keys.FinishedBatches, after, double.PositiveInfinity, Exclude.Start, take: BatchPage).ConfigureAwait(false);
            foreach (var entry in page)
            {
                after = entry.Score;
                if (removals.Count == maxCount)
                {
                    break;
                }

                var budget = removals.Count == 0 ? int.MaxValue : maxCount - membersRemoved;
                var outcome = await RemoveBatchAsync(database, now, node, (string)entry.Element!, before, budget).ConfigureAwait(false);
                if (outcome.TooLarge)
                {
                    return removals;
                }

                if (outcome.Removal is { } removal)
                {
                    removals.Add(removal);
                    membersRemoved += removal.Members.Count;
                }
            }

            if (page.Length < BatchPage)
            {
                break;
            }
        }

        return removals;
    }

    /// <summary>
    /// Deletes one job through the remove-jobs script, reading its entries and what its removal resolves again while
    /// other calls change them first.
    /// </summary>
    private async Task<JobDeletion?> DeleteAsync(IDatabase database, long now, string id, string node)
    {
        for (var read = 1; ; read++)
        {
            var plan = new ResolutionPlan(database, _keys);
            var parent = plan.AddParent(id);
            var fieldsRead = database.HashGetAsync(_keys.Job(id), KeyFields);
            var entriesRead = database.SetMembersAsync(_keys.Entries(id));
            var fields = await fieldsRead.ConfigureAwait(false);
            var entries = (await entriesRead.ConfigureAwait(false)).Select(e => (string)e!).ToList();
            if (fields[0].IsNull)
            {
                return null;
            }

            var job = KeyFieldsOf(fields);
            if (job.Batch is { } batch)
            {
                plan.AddBatch(batch);
            }

            if (await plan.CompleteAsync().ConfigureAwait(false))
            {
                var call = RemoveCall("delete", now, node, plan, [new Removal(id, job, entries, parent, job.Batch is { } member ? plan.BatchNumber(member) : 0)], null, 0);
                var reply = await RedisScripts.RemoveJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
                if (reply.IsNull)
                {
                    return null;
                }

                if (!IsStale(reply))
                {
                    var parts = (RedisResult[])reply!;
                    var found = RedisJobRecord.From(id, parts[1])!.ToJobInfo();
                    return (string?)parts[0] == "PROCESSING" ? new JobDeletion(found) : new JobDeletion(found, Resolved(parts[2]));
                }
            }

            RequireAnotherRead(read, "delete the job");
        }
    }

    /// <summary>
    /// Removes the expired jobs among <paramref name="ids"/>, in one script call, passing over the members of batches
    /// that keep them; reads again while other calls change what it read first.
    /// </summary>
    private async Task<ExpiredPass> RemoveExpiredAsync(IDatabase database, long now, string node, IReadOnlyList<string> ids, long[] before)
    {
        for (var read = 1; ; read++)
        {
            var plan = new ResolutionPlan(database, _keys);
            var parents = ids.Select(plan.AddParent).ToList();
            var fieldReads = ids.Select(id => database.HashGetAsync(_keys.Job(id), KeyFields)).ToList();
            var entryReads = ids.Select(id => database.SetMembersAsync(_keys.Entries(id))).ToList();
            var jobs = new JobKeyFields?[ids.Count];
            var entries = new List<string>[ids.Count];
            for (var i = 0; i < ids.Count; i++)
            {
                var fields = await fieldReads[i].ConfigureAwait(false);
                jobs[i] = fields[0].IsNull ? null : KeyFieldsOf(fields);
                entries[i] = [.. (await entryReads[i].ConfigureAwait(false)).Select(e => (string)e!)];
                if (jobs[i]?.Batch is { } batch)
                {
                    plan.AddBatch(batch);
                }
            }

            if (!await plan.CompleteAsync().ConfigureAwait(false))
            {
                RequireAnotherRead(read, "remove expired jobs");
                continue;
            }

            // A member of a stored batch that has not succeeded is kept for the batch's removal.
            var states = await Task.WhenAll(ids.Select((_, i) => jobs[i]?.Batch is { } batch && plan.BatchNumber(batch) > 0
                ? database.HashGetAsync(_keys.Batch(batch), RedisJobFields.State)
                : Task.FromResult(RedisValue.Null))).ConfigureAwait(false);
            var records = new List<Removal>();
            for (var i = 0; i < ids.Count; i++)
            {
                if (!states[i].IsNull && states[i] != RedisText.Integer((int)BatchState.Succeeded))
                {
                    continue;
                }

                var member = jobs[i]?.Batch is { } batch ? plan.BatchNumber(batch) : 0;
                records.Add(new Removal(ids[i], jobs[i], entries[i], parents[i], member));
            }

            if (records.Count == 0)
            {
                return new ExpiredPass([], ResolvedContinuations.None, 0);
            }

            var call = RemoveCall("expired", now, node, plan, records, before, 0);
            var reply = await RedisScripts.RemoveJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "remove expired jobs");
                continue;
            }

            var parts = (RedisResult[])reply!;
            var removed = ((RedisResult[])parts[0]!).Select(r => (RedisResult[])r!).Select(r => RedisJobRecord.From((string)r[0]!, r[1])!.ToJobInfo()).ToList();
            return new ExpiredPass(removed, Resolved(parts[1]), (int)(long)parts[2]);
        }
    }

    /// <summary>
    /// Removes one finished batch with its members, when every member's retention has passed and, unless
    /// <paramref name="budget"/> is unlimited, it has no more members than the budget; reads again while other calls
    /// change what it read first.
    /// </summary>
    private async Task<BatchOutcome> RemoveBatchAsync(IDatabase database, long now, string node, string batchId, long[] before, int budget)
    {
        for (var read = 1; ; read++)
        {
            var members = (await database.SortedSetRangeByRankAsync(_keys.BatchMembers(batchId)).ConfigureAwait(false)).Select(m => (string)m!).ToList();
            var fieldReads = members.Select(id => database.HashGetAsync(_keys.Job(id), ExpiryFields)).ToList();
            var entryReads = members.Select(id => database.SetMembersAsync(_keys.Entries(id))).ToList();
            var jobs = new JobKeyFields?[members.Count];
            var entries = new List<string>[members.Count];
            var stored = 0;
            for (var i = 0; i < members.Count; i++)
            {
                var fields = await fieldReads[i].ConfigureAwait(false);
                entries[i] = [.. (await entryReads[i].ConfigureAwait(false)).Select(e => (string)e!)];
                if (fields[0].IsNull)
                {
                    continue;
                }

                var job = KeyFieldsOf(fields);
                var state = Array.IndexOf(FinishedStates, job.State);
                if (state < 0 || RedisText.ParseInteger((string)fields[^1]!) >= before[state])
                {
                    return BatchOutcome.Kept;
                }

                jobs[i] = job;
                stored++;
            }

            if (stored > budget)
            {
                return BatchOutcome.Large;
            }

            var plan = new ResolutionPlan(database, _keys);
            var parents = members.Select(plan.AddParent).ToList();
            plan.AddBatch(batchId);
            if (await plan.CompleteAsync().ConfigureAwait(false))
            {
                var number = plan.BatchNumber(batchId);
                if (number == 0)
                {
                    return BatchOutcome.Kept;
                }

                var records = members.Select((id, i) => new Removal(id, jobs[i], entries[i], parents[i], 0)).ToList();
                var call = RemoveCall("batch", now, node, plan, records, before, number);
                var reply = await RedisScripts.RemoveJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
                if (!IsStale(reply))
                {
                    if ((string?)((RedisResult[])reply!)[0] != "REMOVED")
                    {
                        return BatchOutcome.Kept;
                    }

                    var parts = (RedisResult[])reply!;
                    var removed = ((RedisResult[])parts[2]!).Select(r => (RedisResult[])r!).Select(r => RedisJobRecord.From((string)r[0]!, r[1])!.ToJobInfo()).ToList();
                    return new BatchOutcome(new BatchRemoval(BatchRecord(batchId, parts[1]), removed, Resolved(parts[3])), false);
                }
            }

            RequireAnotherRead(read, "remove the batch");
        }
    }

    /// <summary>The remove-jobs script's call for the mode, the jobs to remove, and what their removal may resolve.</summary>
    private ScriptCall RemoveCall(string mode, long now, string node, ResolutionPlan plan, IReadOnlyList<Removal> removals, long[]? before, int batch)
    {
        var call = new ScriptCall();
        call.Add(mode);
        var block = call.Add(0);
        call.Add(call.Key(_keys.Scheduled));
        call.Add(call.Key(_keys.Retry));
        call.Add(call.Key(_keys.Enqueued));
        call.Add(call.Key(_keys.CancelRequested));
        foreach (var state in Enum.GetValues<JobState>())
        {
            call.Add(call.Key(_keys.State(state)));
        }

        foreach (var state in FinishedStates)
        {
            call.Add(call.Key(_keys.Finished(state)));
        }

        for (var s = 0; s < FinishedStates.Length; s++)
        {
            call.Add(before is null ? "" : RedisText.Integer(before[s]));
        }

        call.Add(batch);
        call.Add(removals.Count);
        var records = call.NextArgument;
        foreach (var _ in removals)
        {
            call.Add(0);
        }

        for (var i = 0; i < removals.Count; i++)
        {
            var (id, job, entries, parent, member) = removals[i];
            call.Set(records + i, RedisText.Integer(call.NextArgument));
            call.Add(id);
            call.Add(call.Key(_keys.Job(id)));
            call.Add(call.Key(_keys.History(id)));
            call.Add(call.Key(_keys.Entries(id)));
            call.Add(call.Key(_keys.Log(id)));
            call.Add(call.Key(_keys.Result(id)));
            call.Add(call.Key(_keys.Continuations(id)));
            call.Add(job is null ? 0 : call.Key(_keys.Ready(job.Queue, job.Priority)));
            call.Add(job is null ? 0 : call.Key(_keys.Priorities(job.Queue)));
            call.Add(job is null ? 0 : call.Key(_keys.Unroutable(job.Name)));
            call.Add(job?.Unique is { } unique ? call.Key(_keys.Unique(unique)) : 0);
            call.Add(job?.Priority ?? 0);
            call.Add(parent);
            call.Add(member);
            call.Add(job is not null && AwaitedBy(job) is { } awaited ? call.Key(awaited) : 0);
            var places = entries.Select(e => EntryPlace(id, e)).ToList();
            call.Add(entries.Count);
            foreach (var entry in entries)
            {
                call.Add(entry);
            }

            foreach (var place in places)
            {
                call.Add(place.Member);
            }

            foreach (var place in places)
            {
                call.Add(call.Key(place.Set));
            }
        }

        call.Set(block, RedisText.Integer(plan.Write(call, now, node, RetentionSeconds(_retention.Cancelled))));
        return call;
    }

    /// <summary>
    /// The time before which a job must have become Succeeded, DeadLettered or Cancelled for that state's retention to
    /// have passed by <paramref name="now"/>, in the order of <see cref="FinishedStates"/>.
    /// </summary>
    private static long[] Before(long now, TimeSpan succeeded, TimeSpan deadLettered, TimeSpan cancelled) =>
        [now - RedisText.Microseconds(succeeded), now - RedisText.Microseconds(deadLettered), now - RedisText.Microseconds(cancelled)];

    /// <summary>A job a remove-jobs call removes: what the store read of it, null when its hash had expired, and its plan numbers.</summary>
    private sealed record Removal(string Id, JobKeyFields? Job, IReadOnlyList<string> Entries, int Parent, int Batch);

    /// <summary>What one expired pass removed, resolved, and trimmed of jobs whose hash had expired.</summary>
    private sealed record ExpiredPass(IReadOnlyList<JobInfo> Removed, ResolvedContinuations Resolved, int Trimmed);

    /// <summary>A batch's removal, or why there is none: kept, or more members than the call may still remove.</summary>
    private sealed record BatchOutcome(BatchRemoval? Removal, bool TooLarge)
    {
        public static BatchOutcome Kept { get; } = new(null, false);

        public static BatchOutcome Large { get; } = new(null, true);
    }
}
