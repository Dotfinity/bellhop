using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// After a reset erased a run's job record: re-creating it for a run this node still runs, from what its claim read.
internal sealed partial class RedisJobStore
{
    // The answer of a lease renewal or progress write that found no hash of the job.
    private const string _missingReply = "MISSING";

    // The answer of recreate-run when the job's hash exists after all.
    private const string _presentReply = "PRESENT";

    // The answer of recreate-run when the run may not re-create its record.
    private const string _refusedReply = "REFUSED";

    // The claim's fields a re-created record leaves out: the script writes them anew, or what they refer to is gone. The
    // log's size would charge the capture limit for lines the reset erased with the log.
    private static readonly FrozenSet<string> _notRecreated = new[]
    {
        RedisJobFields.State, RedisJobFields.ChangedAt, RedisJobFields.LeaseExpiresAt, RedisJobFields.BatchId, RedisJobFields.ParentId,
        RedisJobFields.Condition, RedisJobFields.CancellationRequested, RedisJobFields.Progress, RedisJobFields.ProgressMessage,
        RedisJobFields.ProgressAttempt, RedisJobFields.ProgressAt, RedisJobFields.LogSize,
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The run this node claimed under <paramref name="leaseToken"/>, if it remembers one for the job: only such a run
    /// may re-create a record a reset erased.
    /// </summary>
    private bool TryGetRun(JobId jobId, string leaseToken, [MaybeNullWhen(false)] out RedisRun run) =>
        _runs.TryGet(leaseToken, out run) && run.JobId == jobId.Value;

    /// <summary>
    /// Re-creates the record of a remembered run whose job's hash a lease renewal or progress write found missing, with
    /// the recreate-run script's mode 'run': its lease is renewed by <paramref name="leaseDuration"/> microseconds, or
    /// kept for 0. A job that took the run's unique key during the pause is cancelled with reason DuplicateAfterReset in
    /// the same script; a Processing or Failed holder keeps the key and the script refuses the re-creation, as two active
    /// jobs never hold one key. Reads the key's holder again while other calls change what was read before the script runs.
    /// </summary>
    private async Task<RunRecreation> RecreateRunAsync(
        IDatabase database, long now, string leaseToken, RedisRun run, long leaseDuration, CancellationToken ct)
    {
        var unique = run.Claim[RedisJobFields.UniqueKey];
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            string? holder = null;
            JobKeyFields? holderFields = null;
            var parent = 0;
            if (unique is not null)
            {
                holder = (string?)await database.StringGetAsync(_keys.Unique(unique)).ConfigureAwait(false);
                if (holder is not null && holder != run.JobId)
                {
                    var fields = await database.HashGetAsync(_keys.Job(holder), RedisJobFields.Read(_keyFields)).ConfigureAwait(false);
                    if (!fields[0].IsNull)
                    {
                        holderFields = KeyFieldsOf(fields);
                        parent = plan.AddParent(holder);
                        if (holderFields.Batch is { } batch)
                        {
                            plan.AddBatch(batch);
                        }
                    }
                }
            }

            if (!await plan.CompleteAsync().ConfigureAwait(false))
            {
                RequireAnotherRead(read, "re-create the record of a run");
                continue;
            }

            var call = RecreateRunCall(now, run, leaseDuration, holder, holderFields, parent, plan);
            var (_, reply) = await EvaluateObservedAsync(RedisScripts.RecreateRun, database, call, now).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "re-create the record of a run");
                continue;
            }

            if (IsReply(reply, _presentReply))
            {
                return new RunRecreation(null, Present: true);
            }

            if (IsReply(reply, _refusedReply))
            {
                return new RunRecreation(null, Present: false);
            }

            var parts = (RedisResult[])reply!;
            var deadline = RedisText.ParseInteger((string)parts[0]!);
            _runs.Renewed(leaseToken, deadline);
            RedisLog.RunRecordRecreated(_logger, run.JobId, _namespace);

            // The cancelled job and what its cancellation resolved have no place in a renewal's or a progress write's
            // answer: the log says what happened, and the script woke whatever it enqueued.
            if (((RedisResult[])parts[1]!) is [var cancelled, _])
            {
                RedisLog.DuplicateCancelledAfterReset(_logger, (string)cancelled!, run.JobId, _namespace);
            }

            return new RunRecreation(deadline, Present: false);
        }
    }

    private ScriptCall RecreateRunCall(
        long now, RedisRun run, long leaseDuration, string? holder, JobKeyFields? holderFields, int parent, ResolutionPlan plan)
    {
        var claim = run.Claim;
        var id = run.JobId;
        var queue = claim.Queue;
        var owner = claim[RedisJobFields.LeaseOwner]!;
        var call = new ScriptCall();
        var fields = AddRecreateHeader(call, "run", run);
        var entries = call.Add(0);
        var block = call.Add(0);

        call.Set(block, RedisText.Integer(call.NextArgument));
        call.Add(run.LeaseExpiresAt);
        call.Add(leaseDuration);
        call.Add(call.Key(_keys.Leases));
        call.Add(call.Key(_keys.State(JobState.Processing)));
        call.Add(call.Key(_keys.Working(queue, owner)));
        call.Add(call.Key(_keys.Running));
        call.Add(queue);
        call.Add(claim[RedisJobFields.ConcurrencyKey] is { } key ? call.Key(_keys.Concurrency(key)) : 0);
        call.Add(call.Key(_keys.LongRunning));
        call.Add(owner);
        call.Add(claim[RedisJobFields.LongRunning] == "1" ? "1" : "");
        call.Add(call.Key(_keys.Queues));
        var recurring = claim[RedisJobFields.Recurring];
        call.Add(recurring is null ? 0 : call.Key(_keys.Occurrences(recurring)));
        call.Add(recurring is null ? 0 : call.Key(_keys.ActiveOccurrences(recurring)));
        call.Add(claim[RedisJobFields.UniqueKey] is { } unique ? call.Key(_keys.Unique(unique)) : 0);
        var other = holder is not null && holder != id ? holder : null;
        call.Add(holder ?? "");
        call.Add(other is null ? 0 : call.Key(_keys.Job(other)));
        var record = call.Add(0);
        call.Add(RedisHistory.AfterFrom(now, owner, JobTransitionReason.DuplicateAfterReset));
        var resolution = call.Add(0);
        call.Add(call.Key(_keys.QueuesByName));
        call.Add(recurring is null ? 0 : call.Key(_keys.OccurrenceIds(recurring)));
        call.AddHolding(_keys, claim[RedisJobFields.ConcurrencyKey]);

        AddRecreateFields(call, fields, claim.Fields.Where(f => !_notRecreated.Contains(f.Key) && !f.Key.StartsWith(RedisJobFields.DetachmentPrefix, StringComparison.Ordinal)));
        call.Set(entries, RedisText.Integer(call.NextArgument));
        AddIndexEntries(call, queue, claim.Name, TagsOf(claim), claim[RedisJobFields.CorrelationId], parent: null);
        if (other is not null && holderFields is not null)
        {
            call.Set(record, RedisText.Integer(AddCancelRecord(call, other, holderFields, parent, holderFields.Batch is { } member ? plan.BatchNumber(member) : 0)));
        }

        call.Set(resolution, RedisText.Integer(plan.Write(call, now, owner, ExpirySeconds(_retention.Cancelled))));
        AddGeneration(call);
        return call;
    }

    /// <summary>
    /// Keeps the outcome of a remembered run that ended without its job's record, with the recreate-run script's mode
    /// 'outcome': a success as Succeeded, any failure as DeadLettered, since no retry schedule survived and the claim's run
    /// is over, and a cancellation as Cancelled, recorded with reason RecreatedAfterReset. True once written; false when
    /// the store was not reset since the claim, which refuses the end as a stale token is refused; null when the job's
    /// hash is there again, so the run ends as usual.
    /// </summary>
    private async Task<bool?> RecordOutcomeAsync(
        IDatabase database, long now, string mode, string node, RedisRun run, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters)
    {
        var state = mode switch
        {
            "succeed" => JobState.Succeeded,
            "retry" or "dead" => JobState.DeadLettered,
            "cancel" => JobState.Cancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only a success, a failure or a cancellation has an outcome to keep."),
        };
        var claim = run.Claim;
        var call = new ScriptCall();
        var fields = AddRecreateHeader(call, "outcome", run);
        var entries = call.Add(0);
        var block = call.Add(0);

        call.Set(block, RedisText.Integer(call.NextArgument));
        call.Add(RedisText.Integer((int)state));
        call.Add(RedisHistory.Middle(JobState.Processing, now, node, JobTransitionReason.RecreatedAfterReset, failure));
        call.Add(call.Key(_keys.State(state)));
        call.Add(call.Key(_keys.Finished(state)));
        call.Add(ExpirySeconds(state switch
        {
            JobState.Succeeded => _retention.Succeeded,
            JobState.DeadLettered => _retention.DeadLettered,
            _ => _retention.Cancelled,
        }));

        // The run's parameters replace the job's, as they would at the end of a run that kept its record.
        var kept = claim.Fields.Where(f => !_notRecreated.Contains(f.Key) && f.Key is not (RedisJobFields.LeaseOwner or RedisJobFields.LeaseToken)
            && !f.Key.StartsWith(RedisJobFields.DetachmentPrefix, StringComparison.Ordinal)
            && !(parameters is not null && f.Key.StartsWith(RedisJobFields.ParameterPrefix, StringComparison.Ordinal)));
        var replaced = parameters?.Select(p => KeyValuePair.Create(RedisJobFields.ParameterPrefix + p.Key, p.Value)) ?? [];
        AddRecreateFields(call, fields, kept.Concat(replaced));
        call.Set(entries, RedisText.Integer(call.NextArgument));
        AddIndexEntries(call, claim.Queue, claim.Name, TagsOf(claim), claim[RedisJobFields.CorrelationId], parent: null);
        AddGeneration(call);

        var (_, reply) = await EvaluateObservedAsync(RedisScripts.RecreateRun, database, call, now).ConfigureAwait(false);
        if (IsReply(reply, _presentReply))
        {
            return null;
        }

        if (IsReply(reply, _refusedReply))
        {
            return false;
        }

        RedisLog.RunOutcomeRecreated(_logger, run.JobId, claim.Name, _namespace, state);
        return true;
    }

    /// <summary>
    /// Adds the arguments every mode of recreate-run begins with, from ARGV[2]: the mode, the job's id, what the claim
    /// read of the marker, whether the node learned of a reconciliation since, and the KEYS positions of the job's hash,
    /// history and entries set. Returns the ARGV position of the argument that names where the fields begin, which the
    /// caller sets.
    /// </summary>
    private int AddRecreateHeader(ScriptCall call, string mode, RedisRun run)
    {
        var id = run.JobId;
        call.Add(mode);
        call.Add(id);
        call.Add(run.ClaimMarker is { } marker ? RedisText.Integer(marker) : "");
        call.Add(run.ClaimLastReset is { } lastReset ? RedisText.Integer(lastReset) : "");
        call.Add(run.Epoch != _generation.Epoch ? "1" : "");
        call.Add(call.Key(_keys.Job(id)));
        call.Add(call.Key(_keys.History(id)));
        call.Add(call.Key(_keys.Entries(id)));
        return call.Add(0);
    }

    /// <summary>Adds the fields a re-created record is written with, their number first, at the position the header names.</summary>
    private static void AddRecreateFields(ScriptCall call, int position, IEnumerable<KeyValuePair<string, string>> fields)
    {
        call.Set(position, RedisText.Integer(call.NextArgument));
        var count = call.Add(0);
        var written = 0;
        foreach (var (field, value) in fields)
        {
            call.Add(field);
            call.Add(value);
            written++;
        }

        call.Set(count, RedisText.Integer(written));
    }

    private static IEnumerable<string> TagsOf(RedisJobRecord record) =>
        record[RedisJobFields.Tags] is { } tags ? RedisText.Unpack(tags).Select(t => t!) : [];

    private static bool IsReply(RedisResult reply, string text) =>
        !reply.IsNull && reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == text;

    /// <summary>
    /// What a re-creation did: the lease's new deadline once it re-created the record; otherwise none, and whether the
    /// job's hash was there after all, so the plain path is tried again.
    /// </summary>
    private readonly record struct RunRecreation(long? Deadline, bool Present);
}
