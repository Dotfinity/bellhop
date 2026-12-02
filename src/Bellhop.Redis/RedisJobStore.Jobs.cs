using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// Creating jobs and reading them back.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// How many more ids than its jobs a create names keys for, so that many creates on other nodes may take sequence
    /// numbers between its read and its script before it has to read again.
    /// </summary>
    private const int SpareIdSlots = 16;

    /// <inheritdoc/>
    /// <remarks>
    /// The job's id is the namespace's next sequence number, taken in the create script; the store first reads the
    /// sequence and the holder of the job's unique key to name the keys the script writes, and reads again when another
    /// create changed them meanwhile. An enqueued job is published on its queue's wake channel and the namespace's.
    /// </remarks>
    public async Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        long? scheduledAt = null;
        if (job.ScheduledAt is { } at)
        {
            scheduledAt = RedisText.Microseconds(at);
        }
        else if (job.Delay is { } delay)
        {
            var time = RedisText.Time(now);
            if ((delay > TimeSpan.Zero && delay > DateTimeOffset.MaxValue - time) || (delay < TimeSpan.Zero && delay < DateTimeOffset.MinValue - time))
            {
                throw new ArgumentOutOfRangeException(nameof(job), delay, $"The store's time {time:O} plus the delay is not a representable time.");
            }

            scheduledAt = RedisText.Microseconds(time + delay);
        }

        var state = scheduledAt > now ? JobState.Scheduled : JobState.Enqueued;
        var policy = job.DuplicatePolicy == DuplicatePolicy.ReplaceSchedule ? 'r' : 'i';
        var created = await StoreJobsAsync(database, now, [new PlannedJob(job, state, scheduledAt, policy)], node, ct).ConfigureAwait(false);
        return created[0];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One script call stores the whole call, however many jobs it has: the contract makes the call all or nothing, so it
    /// is not split. That script's loops are bounded by the call's size, which the caller chose, rather than by the 500
    /// entries of the other scripts.
    /// </remarks>
    public async Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        JobTransition.RequireNode(node, nameof(node));
        NewJob.RequireBulkEnqueue(jobs, nameof(jobs));
        ct.ThrowIfCancellationRequested();
        if (jobs.Count == 0)
        {
            return [];
        }

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var planned = jobs
            .Select(job => new PlannedJob(job, JobState.Enqueued, null, job.DuplicatePolicy == DuplicatePolicy.Error ? 'e' : 'i'))
            .ToList();
        return await StoreJobsAsync(database, now, planned, node, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        return RedisJobRecord.From(jobId.Value, await database.HashGetAllAsync(_keys.Job(jobId)).ConfigureAwait(false))?.ToJobInfo();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The job's state and its history list are read in one round trip, its attempts' detachments after them. No
    /// transaction makes them one read: StackExchange.Redis sends SELECT with MULTI, which the store never sends.
    /// </remarks>
    public async Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var state = database.HashGetAsync(_keys.Job(jobId), RedisJobFields.State);
        var list = database.ListRangeAsync(_keys.History(jobId.Value));
        if ((await state.ConfigureAwait(false)).IsNull)
        {
            return null;
        }

        var entries = (await list.ConfigureAwait(false)).Select(e => (string)e!).ToList();
        var tokens = RedisHistory.Tokens(entries).ToList();
        var detachments = new Dictionary<string, AttemptDetachment>(StringComparer.Ordinal);
        if (tokens.Count > 0)
        {
            var values = await database.HashGetAsync(
                _keys.Job(jobId), [.. tokens.Select(t => (RedisValue)(RedisJobFields.DetachmentPrefix + t))]).ConfigureAwait(false);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (!values[i].IsNull)
                {
                    detachments[tokens[i]] = (AttemptDetachment)int.Parse((string)values[i]!, NumberStyles.None, CultureInfo.InvariantCulture);
                }
            }
        }

        return RedisHistory.Read(entries, detachments);
    }

    /// <summary>
    /// Stores the jobs with one create script call, reading the sequence and the unique keys' holders again while other
    /// creates change them first; throws <see cref="DuplicateJobException"/> for the first job under
    /// <see cref="DuplicatePolicy.Error"/> whose key is held, having stored nothing.
    /// </summary>
    private async Task<IReadOnlyList<JobCreation>> StoreJobsAsync(
        IDatabase database, long now, IReadOnlyList<PlannedJob> jobs, string node, CancellationToken ct)
    {
        for (var read = 1; ; read++)
        {
            var sequence = database.StringGetAsync(_keys.Sequence);
            var holders = jobs.Select(j => j.Job.UniqueKey is { } key ? database.StringGetAsync(_keys.Unique(key)) : null).ToList();
            var based = await sequence.ConfigureAwait(false);
            var held = new string?[jobs.Count];
            for (var i = 0; i < jobs.Count; i++)
            {
                held[i] = holders[i] is { } holder ? (string?)await holder.ConfigureAwait(false) : null;
            }

            var call = CreateCall(now, based.IsNull ? 0 : RedisText.ParseInteger((string)based!), jobs, held, node);
            var reply = await RedisScripts.CreateJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "create jobs");
                continue;
            }

            var results = (RedisResult[])reply!;
            if (results.Length == 3 && (string?)results[0] == "ERROR")
            {
                var refused = jobs[(int)results[1] - 1].Job;
                throw new DuplicateJobException(refused.Name, refused.UniqueKey!, new JobId((string)results[2]!));
            }

            return [.. results.Select(r => Creation((string)r!))];
        }
    }

    private ScriptCall CreateCall(long now, long based, IReadOnlyList<PlannedJob> jobs, string?[] holders, string node)
    {
        var call = new ScriptCall();
        call.Key(_keys.Sequence);
        var slots = jobs.Count + SpareIdSlots;
        var first = 0;
        for (var slot = 1; slot <= slots; slot++)
        {
            var id = IdOf(based + slot);
            var position = call.KeyAtEnd(_keys.Job(id));
            call.KeyAtEnd(_keys.History(id));
            call.KeyAtEnd(_keys.Entries(id));
            first = first == 0 ? position : first;
        }

        call.Add(based);
        call.Add(slots);
        call.Add(first);
        call.Add(jobs.Count);
        call.Add(_namespace == StoreNamespace.Default ? "" : "-" + _namespace);
        call.Add(_keys.NamespaceChannelName);
        var records = call.NextArgument;
        for (var i = 0; i < jobs.Count; i++)
        {
            call.Add(0);
        }

        var middle = RedisHistory.Middle(null, now, node, JobTransitionReason.Created);
        for (var i = 0; i < jobs.Count; i++)
        {
            call.Set(records + i, RedisText.Integer(call.NextArgument));
            AddRecord(call, jobs[i], holders[i], middle);
        }

        return call;
    }

    private void AddRecord(ScriptCall call, PlannedJob planned, string? holder, string middle)
    {
        var job = planned.Job;
        var enqueued = planned.State == JobState.Enqueued;
        call.Add(RedisText.Integer((int)planned.State));
        call.Add(job.Priority);
        call.Add(call.Key(_keys.State(planned.State)));
        call.Add(call.Key(enqueued ? _keys.Ready(job.Queue, job.Priority) : _keys.Scheduled));
        call.Add(enqueued ? call.Key(_keys.Priorities(job.Queue)) : 0);
        call.Add(enqueued ? call.Key(_keys.Enqueued) : 0);
        call.Add(planned.ScheduledAt is { } at ? RedisText.Integer(at) : "");
        call.Add(job.UniqueKey is { } key ? call.Key(_keys.Unique(key)) : 0);
        call.Add(holder ?? "");
        call.Add(holder is null ? 0 : call.Key(_keys.Job(holder)));
        call.Add(planned.Policy.ToString());
        call.Add(middle);
        call.Add(_keys.QueueChannelName(job.Queue));
        call.Add(job.Name);
        call.Add(job.Queue);
        call.Add(job.Payload);
        call.Add(job.MaxAttempts);
        call.Add(string.Join(',', job.RetryDelays.Select(d => RedisText.Integer(d.Ticks))));
        call.Add(job.Timeout.Ticks);

        var fields = new List<(string Field, string Value)>();
        void Optional(string field, string? value)
        {
            if (value is not null)
            {
                fields.Add((field, value));
            }
        }

        Optional(RedisJobFields.UniqueKey, job.UniqueKey);
        Optional(RedisJobFields.ConcurrencyKey, job.ConcurrencyKey);
        Optional(RedisJobFields.RateLimitKey, job.RateLimitKey);
        Optional(RedisJobFields.LongRunning, job.IsLongRunning ? "1" : null);
        Optional(RedisJobFields.ParentId, job.ParentId?.Value);
        Optional(RedisJobFields.TraceParent, job.TraceParent);
        Optional(RedisJobFields.TraceState, job.TraceState);
        Optional(RedisJobFields.CorrelationId, job.CorrelationId);
        Optional(RedisJobFields.Tags, job.Tags.Count > 0 ? RedisText.Pack(job.Tags) : null);
        foreach (var (name, value) in job.Parameters)
        {
            fields.Add((RedisJobFields.ParameterPrefix + name, value));
        }

        call.Add(fields.Count);
        foreach (var (field, value) in fields)
        {
            call.Add(field);
            call.Add(value);
        }

        var entries = new List<string> { RedisKeys.QueueJobsEntry(job.Queue), RedisKeys.NameJobsEntry(job.Name) };
        entries.AddRange(job.Tags.Select(tag => RedisKeys.IndexEntry(IJobIndex.TagIndex, tag)));
        if (job.CorrelationId is { } correlationId)
        {
            entries.Add(RedisKeys.IndexEntry(IJobIndex.CorrelationIdIndex, correlationId));
        }

        call.Add(entries.Count);
        foreach (var entry in entries)
        {
            call.Add(call.Key(_keys.Namespace(entry)));
            call.Add(entry);
        }
    }

    /// <summary>The id of the namespace's job with the sequence number: 19 digits, then the namespace but in the default one.</summary>
    private string IdOf(long sequence) =>
        sequence.ToString("D19", CultureInfo.InvariantCulture) + (_namespace == StoreNamespace.Default ? "" : "-" + _namespace);

    private static JobCreation Creation(string result) => result[..2] switch
    {
        "c:" => new JobCreation(new JobId(result[2..]), JobCreationOutcome.Created),
        "d:" => new JobCreation(new JobId(result[2..]), JobCreationOutcome.Duplicate),
        "r:" => new JobCreation(new JobId(result[2..]), JobCreationOutcome.Rescheduled),
        _ => throw new InvalidOperationException($"The create script answered \"{result}\", which is not a creation."),
    };

    /// <summary>A job a create call stores, in the state its time puts it in, with its scheduledAt and duplicate policy.</summary>
    private sealed record PlannedJob(NewJob Job, JobState State, long? ScheduledAt, char Policy);
}
