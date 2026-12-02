using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// What an application or operator does to a job: cancel, requeue, delete; and the cancellation requests a node reads.
internal sealed partial class RedisJobStore
{
    // The start of an entry that records a run's outcome rather than an index set.
    private const string RunEntryPrefix = "run:";

    private static readonly RedisValue[] KeyFields = [RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Name, RedisJobFields.UniqueKey];

    /// <inheritdoc/>
    public async Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var fields = await database.HashGetAsync(_keys.Job(jobId), KeyFields).ConfigureAwait(false);
        if (fields[0].IsNull)
        {
            return null;
        }

        var (queue, priority, name, unique) = ((string)fields[0]!, (int)RedisText.ParseInteger((string)fields[1]!), (string)fields[2]!, (string?)fields[3]);
        var id = jobId.Value;
        RedisKey[] keys =
        [
            _keys.Job(id), _keys.History(id), _keys.Scheduled, _keys.Retry, _keys.Ready(queue, priority), _keys.Priorities(queue), _keys.Enqueued,
            _keys.Unroutable(name), _keys.State(JobState.Scheduled), _keys.State(JobState.Enqueued), _keys.State(JobState.Failed),
            _keys.State(JobState.Awaiting), _keys.State(JobState.Unroutable), _keys.State(JobState.Cancelled), _keys.Finished(JobState.Cancelled),
            _keys.CancelRequested, _keys.Result(id), _keys.Log(id), .. unique is null ? Array.Empty<RedisKey>() : [_keys.Unique(unique)],
        ];
        var reply = await RedisScripts.CancelJob.EvaluateAsync(
            database,
            keys,
            now,
            id,
            RedisHistory.AfterFrom(now, node, JobTransitionReason.Cancelled),
            RetentionSeconds(_retention.Cancelled),
            priority,
            unique is null ? "" : "1").ConfigureAwait(false);
        if (reply.IsNull)
        {
            return null;
        }

        var parts = (RedisResult[])reply!;
        return new JobCancellation(
            RedisJobRecord.From(id, parts[2])!.ToJobInfo(), StateOf(parts[0]), (long)parts[1] == 1, Resolved(parts[3]));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var requested = await database.SortedSetRangeByRankAsync(_keys.CancelRequested).ConfigureAwait(false);
        var reads = requested
            .Select(id => database.HashGetAsync(_keys.Job((string)id!), [RedisJobFields.State, RedisJobFields.LeaseOwner, RedisJobFields.CancellationRequested]))
            .ToList();
        var ids = new List<JobId>();
        for (var i = 0; i < requested.Length; i++)
        {
            var fields = await reads[i].ConfigureAwait(false);
            if (fields[0] == Processing && fields[1] == node && fields[2] == "1")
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

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var id = jobId.Value;
        for (var read = 1; ; read++)
        {
            var fields = await database.HashGetAsync(_keys.Job(jobId), KeyFields).ConfigureAwait(false);
            if (fields[0].IsNull)
            {
                return null;
            }

            var (queue, priority, unique) = ((string)fields[0]!, (int)RedisText.ParseInteger((string)fields[1]!), (string?)fields[3]);
            var holder = unique is null ? null : (string?)await database.StringGetAsync(_keys.Unique(unique)).ConfigureAwait(false);
            if (holder == id)
            {
                holder = null;
            }

            RedisKey[] keys =
            [
                _keys.Job(id), _keys.History(id), _keys.Result(id), _keys.Log(id), _keys.Ready(queue, priority), _keys.Priorities(queue), _keys.Enqueued,
                _keys.State(JobState.Enqueued), _keys.State(JobState.Succeeded), _keys.State(JobState.DeadLettered), _keys.State(JobState.Cancelled),
                _keys.Finished(JobState.Succeeded), _keys.Finished(JobState.DeadLettered), _keys.Finished(JobState.Cancelled),
                .. unique is null ? Array.Empty<RedisKey>() : [_keys.Unique(unique)],
                .. holder is null ? Array.Empty<RedisKey>() : [_keys.Job(holder)],
            ];
            var reply = await RedisScripts.RequeueJob.EvaluateAsync(
                database,
                keys,
                now,
                id,
                requiredState is { } required ? RedisText.Integer((int)required) : "",
                RedisHistory.AfterFrom(now, node, JobTransitionReason.Requeued),
                priority,
                unique is null ? "" : "1",
                holder ?? "",
                _keys.QueueChannelName(queue),
                _keys.NamespaceChannelName).ConfigureAwait(false);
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
            var job = RedisJobRecord.From(id, parts[2])!.ToJobInfo();
            return (string?)parts[0] switch
            {
                "REQUEUED" => new JobRequeue(job, StateOf(parts[1]), JobRequeueOutcome.Requeued),
                "REFUSED" => new JobRequeue(job, StateOf(parts[1]), JobRequeueOutcome.StateRefused),
                _ => new JobRequeue(job, StateOf(parts[1]), JobRequeueOutcome.KeyHeld, new JobId((string)parts[3]!)),
            };
        }
    }

    /// <inheritdoc/>
    public async Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var id = jobId.Value;
        for (var read = 1; ; read++)
        {
            var read1 = database.HashGetAsync(_keys.Job(jobId), KeyFields);
            var read2 = database.SetMembersAsync(_keys.Entries(id));
            var fields = await read1.ConfigureAwait(false);
            var entries = (await read2.ConfigureAwait(false)).Select(e => (string)e!).ToList();
            if (fields[0].IsNull)
            {
                return null;
            }

            var (queue, priority, name, unique) = ((string)fields[0]!, (int)RedisText.ParseInteger((string)fields[1]!), (string)fields[2]!, (string?)fields[3]);
            var keys = new List<RedisKey>
            {
                _keys.Job(id), _keys.History(id), _keys.Entries(id), _keys.Log(id), _keys.Result(id), _keys.Scheduled, _keys.Retry,
                _keys.Ready(queue, priority), _keys.Priorities(queue), _keys.Enqueued, _keys.Unroutable(name),
            };
            keys.AddRange(Enum.GetValues<JobState>().Select(_keys.State));
            keys.AddRange([_keys.Finished(JobState.Succeeded), _keys.Finished(JobState.DeadLettered), _keys.Finished(JobState.Cancelled), _keys.CancelRequested]);
            keys.Add(unique is null ? _keys.Job(id) : _keys.Unique(unique));
            var places = entries.Select(e => EntryPlace(id, e)).ToList();
            keys.AddRange(places.Select(p => p.Set));
            var reply = await RedisScripts.DeleteJob.EvaluateAsync(
                database,
                [.. keys],
                now,
                [id, priority, unique is null ? "" : "1", entries.Count, .. entries.Select(e => (RedisValue)e), .. places.Select(p => (RedisValue)p.Member)])
                .ConfigureAwait(false);
            if (reply.IsNull)
            {
                return null;
            }

            if (IsStale(reply))
            {
                RequireAnotherRead(read, "delete the job");
                continue;
            }

            var parts = (RedisResult[])reply!;
            var found = RedisJobRecord.From(id, parts[1])!.ToJobInfo();
            return (string?)parts[0] == "PROCESSING" ? new JobDeletion(found) : new JobDeletion(found, Resolved(parts[2]));
        }
    }

    /// <summary>
    /// The set an entry of a job's entries set names, and the job's member in it: the job's id in an index set; the run's
    /// lease token in the set of its outcome, for an entry <c>run:&lt;claim&gt;:&lt;outcome&gt;</c>.
    /// </summary>
    private (RedisKey Set, string Member) EntryPlace(string id, string entry)
    {
        if (entry.StartsWith(RunEntryPrefix, StringComparison.Ordinal))
        {
            var colon = entry.IndexOf(':', RunEntryPrefix.Length);
            return (_keys.Namespace("runs:" + entry[(colon + 1)..]), id + "-" + entry[RunEntryPrefix.Length..colon]);
        }

        return (_keys.Namespace(entry), id);
    }

    private static JobState StateOf(RedisResult reply) => (JobState)int.Parse((string)reply!, NumberStyles.None, CultureInfo.InvariantCulture);
}
