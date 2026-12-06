using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// What an application or operator does to a job: cancel, requeue, delete; and the cancellation requests a node reads.
internal sealed partial class RedisJobStore
{
    // The start of an entry that records a run's outcome rather than an index set.
    private const string _runEntryPrefix = "run:";

    private static readonly ImmutableArray<RedisValue> _keyFields =
    [
        RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Name, RedisJobFields.UniqueKey, RedisJobFields.ParentId,
        RedisJobFields.Condition, RedisJobFields.BatchId, RedisJobFields.State, RedisJobFields.Recurring, RedisJobFields.ConcurrencyKey,
        RedisJobFields.RateLimitKey,
    ];

    // The fields KeyFieldsOf reads, then the time of the latest transition: retention's read of a finished job. Declared
    // after KeyFields in this file, as static initialisers run in text order only within one file of a partial class.
    private static readonly ImmutableArray<RedisValue> _expiryFields = [.. _keyFields, RedisJobFields.ChangedAt];

    /// <inheritdoc/>
    public async Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var id = jobId.Value;
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new ResolutionPlan(database, _keys);
            var parent = plan.AddParent(id);
            var fields = await database.HashGetAsync(_keys.Job(jobId), RedisJobFields.Read(_keyFields)).ConfigureAwait(false);
            if (fields[0].IsNull)
            {
                return null;
            }

            var job = KeyFieldsOf(fields);
            if (job.Batch is { } batch)
            {
                plan.AddBatch(batch);
            }

            if (!await plan.CompleteAsync().ConfigureAwait(false))
            {
                RequireAnotherRead(read, "cancel the job");
                continue;
            }

            var call = new ScriptCall();
            var record = call.Add(0);
            call.Add(RedisHistory.AfterFrom(now, node, JobTransitionReason.Cancelled));
            var block = call.Add(0);
            call.Set(record, RedisText.Integer(AddCancelRecord(call, id, job, parent, job.Batch is { } member ? plan.BatchNumber(member) : 0)));
            call.Set(block, RedisText.Integer(plan.Write(call, now, node, ExpirySeconds(_retention.Cancelled))));
            var reply = await RedisScripts.CancelJob.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (reply.IsNull)
            {
                return null;
            }

            if (IsStale(reply))
            {
                RequireAnotherRead(read, "cancel the job");
                continue;
            }

            var parts = (RedisResult[])reply!;
            return new JobCancellation(
                RedisJobRecord.From(id, parts[2])!.ToJobInfo(), StateOf(parts[0]), (long)parts[1] == 1, Resolved(parts[3]));
        }
    }

    /// <summary>
    /// Adds a job's cancel record, as Scripts/Parts/cancel.lua reads one, to the call; returns its ARGV position.
    /// </summary>
    /// <param name="call">The script call.</param>
    /// <param name="id">The job's id.</param>
    /// <param name="job">The job's fields that name its keys.</param>
    /// <param name="parent">The job's number among the resolution block's parents.</param>
    /// <param name="batch">The number of the job's batch among the block's batches; 0 for none.</param>
    private int AddCancelRecord(ScriptCall call, string id, JobKeyFields job, int parent, int batch)
    {
        var record = call.Add(id);
        foreach (var key in (RedisKey[])
            [
                _keys.Job(id), _keys.History(id), _keys.Scheduled, _keys.Retry, _keys.Ready(job.Queue, job.Priority), _keys.Priorities(job.Queue),
                _keys.Enqueued, _keys.Unroutable(job.Name), _keys.State(JobState.Scheduled), _keys.State(JobState.Enqueued),
                _keys.State(JobState.Failed), _keys.State(JobState.Awaiting), _keys.State(JobState.Unroutable), _keys.State(JobState.Cancelled),
                _keys.Finished(JobState.Cancelled), _keys.CancelRequested, _keys.Result(id), _keys.Log(id),
            ])
        {
            call.Add(call.Key(key));
        }

        call.Add(ExpirySeconds(_retention.Cancelled));
        call.Add(job.Priority);
        call.Add(job.Unique is { } unique ? call.Key(_keys.Unique(unique)) : 0);
        call.Add(parent);
        call.Add(batch);
        call.Add(AwaitedBy(job) is { } awaited ? call.Key(awaited) : 0);
        AddOccurrenceKeys(call, job.Recurring);
        call.AddWaiting(_keys, job.ConcurrencyKey, job.RateLimitKey);
        return record;
    }

    /// <summary>
    /// Adds the KEYS positions of the occurrences hash, active set and outcome hash of the recurring job whose occurrence
    /// started a job (Scripts/Parts/outcome.lua); '0' three times when none did.
    /// </summary>
    private void AddOccurrenceKeys(ScriptCall call, string? recurring)
    {
        call.Add(recurring is null ? 0 : call.Key(_keys.Occurrences(recurring)));
        call.Add(recurring is null ? 0 : call.Key(_keys.ActiveOccurrences(recurring)));
        call.Add(recurring is null ? 0 : call.Key(_keys.Outcome(recurring)));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var requested = await database.SortedSetRangeByRankAsync(_keys.CancelRequested).ConfigureAwait(false);
        var reads = requested
            .Select(id => database.HashGetAsync(_keys.Job((string)id!), [RedisJobFields.State, RedisJobFields.LeaseOwner, RedisJobFields.CancellationRequested]))
            .ToList();
        var ids = new List<JobId>();
        for (var i = 0; i < requested.Length; i++)
        {
            var fields = await reads[i].ConfigureAwait(false);
            if (fields[0] == _processing && fields[1] == node && fields[2] == "1")
            {
                ids.Add(new JobId((string)requested[i]!));
            }
        }

        return [.. ids.OrderBy(id => id.Value, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The job's hash, history and log, which its finished state gave an expiry, are written anew without one, in the
    /// same script; its result is removed.
    /// </remarks>
    public async Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        JobRequeue.RequireFinished(requiredState, nameof(requiredState));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var id = jobId.Value;
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var fields = await database.HashGetAsync(_keys.Job(jobId), RedisJobFields.Read(_keyFields)).ConfigureAwait(false);
            if (fields[0].IsNull)
            {
                return null;
            }

            var job = KeyFieldsOf(fields);
            var (queue, priority, unique) = (job.Queue, job.Priority, job.Unique);
            var holder = unique is null ? null : (string?)await database.StringGetAsync(_keys.Unique(unique)).ConfigureAwait(false);
            if (holder == id)
            {
                holder = null;
            }

            List<RedisKey> keys =
            [
                _keys.Job(id), _keys.History(id), _keys.Result(id), _keys.Log(id), _keys.Ready(queue, priority), _keys.Priorities(queue), _keys.Enqueued,
                _keys.State(JobState.Enqueued), _keys.State(JobState.Succeeded), _keys.State(JobState.DeadLettered), _keys.State(JobState.Cancelled),
                _keys.Finished(JobState.Succeeded), _keys.Finished(JobState.DeadLettered), _keys.Finished(JobState.Cancelled),
                .. unique is null ? Array.Empty<RedisKey>() : [_keys.Unique(unique)],
                .. holder is null ? Array.Empty<RedisKey>() : [_keys.Job(holder)],
            ];
            var batchPosition = 0;
            if (job.Batch is { } batch)
            {
                keys.Add(_keys.Batch(batch));
                batchPosition = keys.Count;
            }

            var occurrencesPosition = 0;
            if (job.Recurring is { } recurring)
            {
                keys.Add(_keys.Occurrences(recurring));
                occurrencesPosition = keys.Count;
                keys.Add(_keys.ActiveOccurrences(recurring));
            }

            var concurrencyWaiting = 0;
            if (job.ConcurrencyKey is { } concurrency)
            {
                keys.Add(_keys.ConcurrencyWaiting(concurrency));
                concurrencyWaiting = keys.Count;
            }

            var rateWaiting = 0;
            if (job.RateLimitKey is { } rate)
            {
                keys.Add(_keys.RateWaiting(rate));
                rateWaiting = keys.Count;
            }

            var reply = await RedisScripts.RequeueJob.EvaluateAsync(
                database,
                [.. keys],
                now,
                id,
                requiredState is { } required ? RedisText.Integer((int)required) : "",
                RedisHistory.AfterFrom(now, node, JobTransitionReason.Requeued),
                priority,
                unique is null ? "" : "1",
                holder ?? "",
                _keys.QueueChannelName(queue),
                _keys.NamespaceChannelName,
                batchPosition,
                occurrencesPosition,
                occurrencesPosition == 0 ? 0 : occurrencesPosition + 1,
                concurrencyWaiting,
                rateWaiting).ConfigureAwait(false);
            if (reply.IsNull)
            {
                return null;
            }

            if (IsStale(reply))
            {
                RequireAnotherRead(read, "requeue the job");
                continue;
            }

            var parts = (RedisResult[])reply!;
            var found = RedisJobRecord.From(id, parts[2])!.ToJobInfo();
            return (string?)parts[0] switch
            {
                "REQUEUED" => new JobRequeue(found, StateOf(parts[1]), JobRequeueOutcome.Requeued),
                "REFUSED" => new JobRequeue(found, StateOf(parts[1]), JobRequeueOutcome.StateRefused),
                _ => new JobRequeue(found, StateOf(parts[1]), JobRequeueOutcome.KeyHeld, new JobId((string)parts[3]!)),
            };
        }
    }

    /// <inheritdoc/>
    public async Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        return await DeleteAsync(database, now, jobId.Value, node, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The set an entry of a job's entries set names, and the job's member in it: the job's id in an index set; the run's
    /// lease token in the set of its outcome, for an entry <c>run:&lt;claim&gt;:&lt;outcome&gt;</c>.
    /// </summary>
    private (RedisKey Set, string Member) EntryPlace(string id, string entry)
    {
        if (entry.StartsWith(_runEntryPrefix, StringComparison.Ordinal))
        {
            var colon = entry.IndexOf(':', _runEntryPrefix.Length);
            return (_keys.Namespace("runs:" + entry[(colon + 1)..]), id + "-" + entry[_runEntryPrefix.Length..colon]);
        }

        return (_keys.Namespace(entry), id);
    }

    private static JobKeyFields KeyFieldsOf(RedisValue[] fields) => new(
        (string)fields[0]!,
        (int)RedisText.ParseInteger((string)fields[1]!),
        (string)fields[2]!,
        (string?)fields[3],
        (string?)fields[4],
        (string?)fields[5],
        (string?)fields[6],
        (JobState)RedisText.ParseInteger((string)fields[7]!),
        (string?)fields[8],
        (string?)fields[9],
        (string?)fields[10]);

    /// <summary>
    /// The set of awaiting continuations that lists the job while it awaits: its parent's, for a continuation of a job,
    /// or its batch's, for a batch continuation; null for a job that continues nothing.
    /// </summary>
    private RedisKey? AwaitedBy(JobKeyFields job) => job.Condition switch
    {
        "0" or "1" or "2" when job.Parent is { } parent => _keys.Continuations(parent),
        "3" or "4" when job.BatchField is { } batch => _keys.BatchContinuations(batch),
        _ => (RedisKey?)null,
    };

    private static JobState StateOf(RedisResult reply) => (JobState)int.Parse((string)reply!, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>The fields of a job that name the keys a change of it touches.</summary>
    private sealed record JobKeyFields(
        string Queue,
        int Priority,
        string Name,
        string? Unique,
        string? Parent,
        string? Condition,
        string? BatchField,
        JobState State,
        string? Recurring,
        string? ConcurrencyKey,
        string? RateLimitKey)
    {
        /// <summary>The batch the job is a member of: its batch, unless it is a batch continuation.</summary>
        public string? Batch => Condition is null ? BatchField : null;
    }
}
