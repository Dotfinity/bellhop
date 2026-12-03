using System.Collections.Immutable;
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

    /// <summary>
    /// The most pages of the finished sets that trimmed jobs whose hash had expired one call reads: the bound of one
    /// retention call's work when a store has gone uncleaned for long.
    /// </summary>
    private const int MaxTrimmingPages = 10;

    // The fields KeyFieldsOf reads, then the time of the latest transition.
    private static readonly ImmutableArray<RedisValue> ExpiryFields =
    [
        RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Name, RedisJobFields.UniqueKey, RedisJobFields.ParentId,
        RedisJobFields.Condition, RedisJobFields.BatchId, RedisJobFields.State, RedisJobFields.Recurring, RedisJobFields.ChangedAt,
    ];

    private static readonly ImmutableArray<JobState> FinishedStates = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    /// <inheritdoc/>
    /// <remarks>
    /// The janitor of the retention the job's expiry also keeps: it finds the jobs in the sets of finished jobs, scored by
    /// the time they finished, with ZRANGEBYSCORE ... LIMIT, so it never waits for an expiry to fire. Each job is removed
    /// with every key and index entry of it. A job whose hash has already expired, which happens only when no janitor ran
    /// for the grace after its retention, has its index entries trimmed through its entries set; it is not returned, as it
    /// cannot be read any more, and does not count against <paramref name="maxCount"/>, so a page of them never ends the
    /// call early: it reads on until it has removed <paramref name="maxCount"/> jobs, the sets have no more expired jobs,
    /// or it has read <see cref="MaxTrimmingPages"/> pages that trimmed some, the bound of one call's work. Members of a
    /// batch that is open or completed are passed over.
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

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var before = Before(now, succeededRetention, deadLetteredRetention, cancelledRetention);
        var removed = new List<JobInfo>();
        var resolved = new List<JobInfo>();
        var batches = new List<BatchInfo>();
        var trimming = 0;
        for (var s = 0; s < FinishedStates.Length && removed.Count < maxCount && trimming < MaxTrimmingPages; s++)
        {
            // Jobs passed over stay at the front of the set, so the next read starts after them.
            var skip = 0;
            while (removed.Count < maxCount && trimming < MaxTrimmingPages)
            {
                // Once jobs are removed the call goes on, as its caller must learn of them; trimmed ones it never learns of.
                if (removed.Count == 0 && resolved.Count == 0 && batches.Count == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var ids = await database.SortedSetRangeByScoreAsync(
                    _keys.Finished(FinishedStates[s]), double.NegativeInfinity, before[s], Exclude.Stop, skip: skip, take: MaxJobsPerScript).ConfigureAwait(false);
                if (ids.Length == 0)
                {
                    break;
                }

                var pass = await RemoveExpiredAsync(database, now, node, [.. ids.Select(i => (string)i!)], before, maxCount - removed.Count).ConfigureAwait(false);
                removed.AddRange(pass.Removed);
                resolved.AddRange(pass.Resolved.Jobs);
                batches.AddRange(pass.Resolved.Batches);
                trimming += pass.Trimmed > 0 ? 1 : 0;
                skip += ids.Length - pass.Removed.Count - pass.Trimmed;
                if (ids.Length < MaxJobsPerScript)
                {
                    break;
                }
            }
        }

        return new JobRemoval(removed, resolved.Count == 0 && batches.Count == 0 ? ResolvedContinuations.None : new ResolvedContinuations(resolved, batches));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The batches that completed or succeeded are kept in a set scored by when each last finished, which the call reads
    /// with ZRANGEBYSCORE ... LIMIT up to the store's time minus the shortest retention: a batch that finished later
    /// still has a member within its retention. A batch qualifies by its members' states and the times they entered
    /// them, checked first from its hash and its members' hashes, stopping at the first member still kept, so only a
    /// batch that will be removed has its members' entries and continuations read. Each batch is removed by one script
    /// call with all of its members, however many it has, as the contract makes it one step.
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

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var before = Before(now, succeededRetention, deadLetteredRetention, cancelledRetention);
        var finishedBefore = before.Max();
        var removals = new List<BatchRemoval>();
        var membersRemoved = 0;

        // Batches kept stay at the front of the set, so the next read starts after them.
        var skip = 0;
        while (removals.Count < maxCount)
        {
            // Once batches are removed the call goes on, as its caller must learn of them.
            if (removals.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var page = await database.SortedSetRangeByScoreAsync(
                _keys.FinishedBatches, double.NegativeInfinity, finishedBefore, Exclude.Stop, skip: skip, take: BatchPage).ConfigureAwait(false);
            foreach (var entry in page)
            {
                if (removals.Count == maxCount)
                {
                    break;
                }

                var budget = removals.Count == 0 ? int.MaxValue : maxCount - membersRemoved;
                var outcome = await RemoveBatchAsync(database, now, node, (string)entry!, before, budget).ConfigureAwait(false);
                if (outcome.TooLarge)
                {
                    return removals;
                }

                if (outcome.Removal is { } removal)
                {
                    removals.Add(removal);
                    membersRemoved += removal.Members.Count;
                }
                else
                {
                    skip++;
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
    private async Task<JobDeletion?> DeleteAsync(IDatabase database, long now, string id, string node, CancellationToken ct)
    {
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            var parent = plan.AddParent(id);
            var fieldsRead = database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(KeyFields));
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
    /// Removes up to <paramref name="limit"/> of the expired jobs among <paramref name="ids"/>, and trims every one whose
    /// hash has expired, in one script call, passing over the members of batches that keep them; reads again while other
    /// calls change what it read first.
    /// </summary>
    /// <remarks>
    /// The job hashes and the states of their batches are read first, so a job that will stay costs no read of its
    /// entries or continuations.
    /// </remarks>
    private async Task<ExpiredPass> RemoveExpiredAsync(IDatabase database, long now, string node, IReadOnlyList<string> ids, long[] before, int limit)
    {
        for (var read = 1; ; read++)
        {
            var fieldReads = ids.Select(id => database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(ExpiryFields))).ToList();
            var jobs = new JobKeyFields?[ids.Count];
            var expired = new bool[ids.Count];
            for (var i = 0; i < ids.Count; i++)
            {
                var fields = await fieldReads[i].ConfigureAwait(false);
                if (!fields[0].IsNull)
                {
                    jobs[i] = KeyFieldsOf(fields);
                    expired[i] = Expired(jobs[i]!, fields, before);
                }
            }

            // A member of a stored batch that has not succeeded is kept for the batch's removal.
            var batchStates = await Task.WhenAll(ids.Select((_, i) => expired[i] && jobs[i]!.Batch is { } batch
                ? database.HashGetAsync(_keys.Batch(batch), RedisJobFields.State)
                : Task.FromResult(RedisValue.Null))).ConfigureAwait(false);
            var chosen = new List<int>();
            var live = 0;
            for (var i = 0; i < ids.Count; i++)
            {
                if (jobs[i] is null)
                {
                    chosen.Add(i);
                }
                else if (expired[i] && live < limit && (batchStates[i].IsNull || batchStates[i] == RedisText.Integer((int)BatchState.Succeeded)))
                {
                    chosen.Add(i);
                    live++;
                }
            }

            if (chosen.Count == 0)
            {
                return new ExpiredPass([], ResolvedContinuations.None, 0);
            }

            var plan = new ResolutionPlan(database, _keys);
            var parents = chosen.Select(i => plan.AddParent(ids[i])).ToList();
            var entryReads = chosen.Select(i => database.SetMembersAsync(_keys.Entries(ids[i]))).ToList();
            foreach (var i in chosen)
            {
                if (jobs[i]?.Batch is { } batch)
                {
                    plan.AddBatch(batch);
                }
            }

            var entries = new List<string>[chosen.Count];
            for (var c = 0; c < chosen.Count; c++)
            {
                entries[c] = [.. (await entryReads[c].ConfigureAwait(false)).Select(e => (string)e!)];
            }

            if (!await plan.CompleteAsync().ConfigureAwait(false))
            {
                RequireAnotherRead(read, "remove expired jobs");
                continue;
            }

            var records = chosen.Select((i, c) => new Removal(ids[i], jobs[i], entries[c], parents[c], jobs[i]?.Batch is { } batch ? plan.BatchNumber(batch) : 0)).ToList();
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
    /// Whether a job, read with <see cref="ExpiryFields"/>, is in a finished state since before that state's time in
    /// <paramref name="before"/>.
    /// </summary>
    private static bool Expired(JobKeyFields job, RedisValue[] fields, long[] before)
    {
        var state = FinishedStates.IndexOf(job.State);
        return state >= 0 && RedisText.ParseInteger((string)fields[^1]!) < before[state];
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
            var batch = await database.HashGetAsync(_keys.Batch(batchId), [BatchStateField, BatchUnfinished]).ConfigureAwait(false);
            if (batch[0].IsNull || batch[0] == RedisText.Integer((int)BatchState.Open) || RedisText.ParseInteger((string?)batch[1] ?? "0") > 0)
            {
                return BatchOutcome.Kept;
            }

            var members = (await database.SortedSetRangeByRankAsync(_keys.BatchMembers(batchId)).ConfigureAwait(false)).Select(m => (string)m!).ToList();
            var jobs = new JobKeyFields?[members.Count];
            var stored = 0;
            for (var first = 0; first < members.Count; first += BatchPage)
            {
                var chunk = members.Skip(first).Take(BatchPage).Select(id => database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(ExpiryFields))).ToList();
                for (var c = 0; c < chunk.Count; c++)
                {
                    var fields = await chunk[c].ConfigureAwait(false);
                    if (fields[0].IsNull)
                    {
                        continue;
                    }

                    var job = KeyFieldsOf(fields);
                    if (!Expired(job, fields, before))
                    {
                        await Task.WhenAll(chunk).ConfigureAwait(false);
                        return BatchOutcome.Kept;
                    }

                    jobs[first + c] = job;
                    stored++;
                }
            }

            if (stored > budget)
            {
                return BatchOutcome.Large;
            }

            var plan = new ResolutionPlan(database, _keys);
            var parents = members.Select(plan.AddParent).ToList();
            var entryReads = members.Select(id => database.SetMembersAsync(_keys.Entries(id))).ToList();
            plan.AddBatch(batchId);
            var entries = new List<string>[members.Count];
            for (var i = 0; i < members.Count; i++)
            {
                entries[i] = [.. (await entryReads[i].ConfigureAwait(false)).Select(e => (string)e!)];
            }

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

            // A tag whose set the removal empties leaves the namespace's tags.
            var tagged = entries.Select((entry, e) => (Tag: RedisKeys.TagOfEntry(entry), places[e].Set)).Where(t => t.Tag is not null).ToList();
            call.Add(tagged.Count);
            call.Add(tagged.Count == 0 ? 0 : call.Key(_keys.Tags));
            foreach (var (tag, set) in tagged)
            {
                call.Add(call.Key(set));
                call.Add(tag);
            }
        }

        call.Set(block, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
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
