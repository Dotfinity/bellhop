using System.Data.Common;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// Creating jobs and reading them back.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// How many more ids than its jobs a create names keys for, so that many creates on other nodes may take sequence
    /// numbers between its read and its script before it has to read again.
    /// </summary>
    private const int _spareIdSlots = 16;

    /// <inheritdoc/>
    /// <remarks>
    /// The job's id is the namespace's next sequence number, taken in the create script; the store first reads the
    /// sequence and the holder of the job's unique key to name the keys the script writes, and reads again when another
    /// create changed them meanwhile. An enqueued job is published on its queue's wake channel and the namespace's.
    /// </remarks>
    public async Task<JobCreation> CreateJobAsync(NewJob job, DbTransaction? transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (transaction is not null)
        {
            throw new NotSupportedException(
                $"The store {GetType().FullName} does not support transactional enqueue " +
                $"({nameof(StoreCapabilities)}.{nameof(StoreCapabilities.TransactionalEnqueue)}): Redis cannot take part in the " +
                "application's database transaction, so a job cannot be created inside one on it, and nothing was stored.");
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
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
        var created = await StoreJobsAsync(database, now, [new PlannedJob(job, Code(state), scheduledAt, policy)], node, ct).ConfigureAwait(false);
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

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var planned = jobs
            .Select(job => new PlannedJob(job, Code(JobState.Enqueued), null, job.DuplicatePolicy == DuplicatePolicy.Error ? 'e' : 'i'))
            .ToList();
        return await StoreJobsAsync(database, now, planned, node, ct).ConfigureAwait(false);
    }

    /// <summary>The create script's record code of a state a job is created in.</summary>
    private static char Code(JobState state) => (char)('0' + (int)state);

    /// <inheritdoc/>
    public async Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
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

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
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
        var reply = await CreateAsync(database, now, jobs, null, node, ct).ConfigureAwait(false);
        if (reply.RefusedAt is { } refused)
        {
            var job = jobs[refused].Job;
            throw new DuplicateJobException(job.Name, job.UniqueKey!, new JobId(reply.Holder!));
        }

        return [.. reply.Outcomes.Select(o => Creation(o, withState: false))];
    }

    /// <summary>
    /// Runs the create script for the jobs and, when given, the batch they belong to: reads the sequences, the unique
    /// keys' holders, and the jobs the new ones continue, and reads them again while other calls change them first.
    /// </summary>
    private async Task<CreateReply> CreateAsync(
        IDatabase database, long now, IReadOnlyList<PlannedJob> jobs, string? batch, string node, CancellationToken ct)
    {
        var extended = batch is not null || jobs.Any(j => j.Continues is not null || j.ContinuesStep > 0);
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var sequence = database.StringGetAsync(_keys.Sequence);
            var batchSequence = batch is null ? null : database.StringGetAsync(_keys.BatchSequence);
            var holders = jobs.Select(j => j.Job.UniqueKey is { } key ? database.StringGetAsync(_keys.Unique(key)) : null).ToList();
            var parents = jobs.Select(j => j.Continues is { } parent ? database.HashGetAsync(_keys.Job(parent), RedisJobFields.Read(_continuedFields)) : null).ToList();
            var based = await sequence.ConfigureAwait(false);
            var batchBased = batchSequence is null ? RedisValue.Null : await batchSequence.ConfigureAwait(false);
            var reads = new JobRead[jobs.Count];
            for (var i = 0; i < jobs.Count; i++)
            {
                var holder = holders[i] is { } holderRead ? (string?)await holderRead.ConfigureAwait(false) : null;
                var parent = parents[i] is { } parentRead ? await parentRead.ConfigureAwait(false) : null;
                if (parent is not null && parent[0].IsNull)
                {
                    return CreateReply.NoParent;
                }

                reads[i] = new JobRead(holder, parent is null ? null : (string?)parent[1]);
            }

            // What each holder is, for a call whose next job may continue it in its place.
            if (extended)
            {
                var holderFields = reads.Select(r => r.Holder is { } holder ? database.HashGetAsync(_keys.Job(holder), RedisJobFields.Read(_continuedFields)) : null).ToList();
                for (var i = 0; i < jobs.Count; i++)
                {
                    if (holderFields[i] is { } fieldsRead)
                    {
                        var fields = await fieldsRead.ConfigureAwait(false);
                        reads[i] = reads[i] with { HolderActive = !fields[0].IsNull && _activeStates.Contains((string)fields[0]!), HolderCorrelation = (string?)fields[1] };
                    }
                }
            }

            var start = SequenceStart(now);
            var call = CreateCall(
                now,
                start,
                based.IsNull ? start : NoteSequence(RedisText.ParseInteger((string)based!)),
                jobs,
                reads,
                node,
                extended,
                batch,
                batchBased.IsNull ? 0 : RedisText.ParseInteger((string)batchBased!));
            var reply = await RedisScripts.CreateJobs.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "create jobs");
                continue;
            }

            if (reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == "NOPARENT")
            {
                return CreateReply.NoParent;
            }

            var results = ((RedisResult[])reply!).Select(r => (string)r!).ToList();
            if (results.Count >= 3 && results[0] == "ERROR")
            {
                return new CreateReply(results.Skip(3).ToList(), int.Parse(results[1], NumberStyles.None, CultureInfo.InvariantCulture) - 1, results[2]);
            }

            NamespaceRecorded();
            foreach (var result in results)
            {
                if (result.StartsWith('c') && result.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon && _ids.TrySequence(result[(colon + 1)..], out var created))
                {
                    NoteSequence(created);
                }
            }

            return batch is null
                ? new CreateReply(results)
                : new CreateReply([.. results.Take(results.Count - 2)], BatchId: results[^2], BatchState: (BatchState)RedisText.ParseInteger(results[^1]));
        }
    }

    private ScriptCall CreateCall(
        long now, long start, long based, IReadOnlyList<PlannedJob> jobs, IReadOnlyList<JobRead> reads, string node, bool extended, string? batch, long batchBased)
    {
        var call = new ScriptCall();
        call.Key(_keys.Sequence);
        var slots = jobs.Count + _spareIdSlots;
        var first = AddIdSlots(call, based, slots);

        call.Add(based);
        call.Add(slots);
        call.Add(first);
        call.Add(jobs.Count);
        call.Add(_namespace == StoreNamespace.Default ? "" : "-" + _namespace);
        call.Add(_keys.NamespaceChannelName);
        var extension = call.Add(0);
        call.Add(NamespaceRegistration(call));
        call.Add(_namespace);
        call.Add(start);
        var records = call.NextArgument;
        for (var i = 0; i < jobs.Count; i++)
        {
            call.Add(0);
        }

        if (extended)
        {
            call.Set(extension, RedisText.Integer(call.NextArgument));
            call.Add(call.Key(_keys.State(JobState.Awaiting)));
            call.Add(call.Key(_keys.State(JobState.Cancelled)));
            call.Add(call.Key(_keys.Finished(JobState.Cancelled)));
            call.Add(ExpirySeconds(_retention.Cancelled));
            call.Add(RedisText.Pack(RedisText.Integer(now), node));
            call.Add(batch is null ? "" : "1");
            call.Add(batch ?? "");
            call.Add(call.Key(_keys.BatchSequence));
            call.Add(batchBased);
            var batchSlots = batch is null ? 0 : _spareIdSlots + 1;
            call.Add(batchSlots);
            var firstBatch = 0;
            for (var slot = 1; slot <= batchSlots; slot++)
            {
                var id = _ids.IdOf(batchBased + slot);
                var position = call.KeyAtEnd(_keys.Batch(id));
                call.KeyAtEnd(_keys.BatchMembers(id));
                call.KeyAtEnd(_keys.BatchContinuations(id));
                firstBatch = firstBatch == 0 ? position : firstBatch;
            }

            call.Add(firstBatch);
            call.Add(call.Key(_keys.FinishedBatches));
            call.Add(jobs.Any(j => j.ContinuesStep > 0) ? AddChildrenSlots(call, based, slots) : 0);
        }

        var middle = RedisHistory.Middle(null, now, node, JobTransitionReason.Created);
        var correlations = Correlations(jobs, reads, out var predictedHeld);
        for (var i = 0; i < jobs.Count; i++)
        {
            call.Set(records + i, RedisText.Integer(call.NextArgument));
            AddRecord(call, jobs[i], reads[i], correlations[i], middle);
            if (extended)
            {
                AddExtension(call, jobs[i], reads[i], predictedHeld[i], jobs[i].ContinuesStep > 0 ? correlations.Continued[i] : reads[i].ParentCorrelation);
            }
        }

        return call;
    }

    /// <summary>
    /// Names the keys of the ids a create may give, from the sequence number read on: for each, its hash, history, entries
    /// set and continuations, at the end of KEYS. Returns the KEYS position of the first slot's hash; 0 for no slot.
    /// </summary>
    private int AddIdSlots(ScriptCall call, long based, int slots)
    {
        var first = 0;
        for (var slot = 1; slot <= slots; slot++)
        {
            var id = _ids.IdOf(based + slot);
            var position = call.KeyAtEnd(_keys.Job(id));
            call.KeyAtEnd(_keys.History(id));
            call.KeyAtEnd(_keys.Entries(id));
            call.KeyAtEnd(_keys.Continuations(id));
            first = first == 0 ? position : first;
        }

        return first;
    }

    /// <summary>
    /// Names the sets of children of the ids a create may give, from the sequence number read on, one per id slot, at the
    /// end of KEYS, for the chain steps that continue a step created in the same call. Returns the KEYS position of the
    /// first slot's.
    /// </summary>
    private int AddChildrenSlots(ScriptCall call, long based, int slots)
    {
        var first = 0;
        for (var slot = 1; slot <= slots; slot++)
        {
            var position = call.KeyAtEnd(_keys.Children(_ids.IdOf(based + slot)));
            first = first == 0 ? position : first;
        }

        return first;
    }

    /// <summary>
    /// The correlation id each job is stored with: a continuation's is the one of the job it continues, or its own when
    /// that job has none. A chain step continues the step before it, or the job that holds that step's key in its place,
    /// as the store predicts from what it read; the script checks the prediction held.
    /// </summary>
    private static Correlated Correlations(IReadOnlyList<PlannedJob> jobs, IReadOnlyList<JobRead> reads, out bool[] predictedHeld)
    {
        var stored = new string?[jobs.Count];
        var continued = new string?[jobs.Count];
        var standing = new string?[jobs.Count];
        predictedHeld = new bool[jobs.Count];
        var taken = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            continued[i] = job.Continues is not null ? reads[i].ParentCorrelation : job.ContinuesStep > 0 ? standing[job.ContinuesStep - 1] : null;
            stored[i] = job.Continues is not null || job.ContinuesStep > 0 ? continued[i] ?? job.Job.CorrelationId : job.Job.CorrelationId;
            if (job.Job.UniqueKey is { } key && taken.TryGetValue(key, out var earlier))
            {
                predictedHeld[i] = true;
                standing[i] = standing[earlier];
            }
            else if (reads[i].Holder is not null && reads[i].HolderActive)
            {
                predictedHeld[i] = true;
                standing[i] = reads[i].HolderCorrelation;
            }
            else
            {
                standing[i] = stored[i];
                if (job.Job.UniqueKey is { } created)
                {
                    taken[created] = i;
                }
            }
        }

        return new Correlated(stored, continued);
    }

    private void AddRecord(ScriptCall call, PlannedJob planned, JobRead read, string? correlation, string middle)
    {
        var job = planned.Job;
        var scheduled = planned.Code == _scheduledCode;
        var holder = read.Holder;
        call.Add(planned.Code.ToString());
        call.Add(job.Priority);
        call.Add(call.Key(_keys.State(scheduled ? JobState.Scheduled : JobState.Enqueued)));
        call.Add(call.Key(scheduled ? _keys.Scheduled : _keys.Ready(job.Queue, job.Priority)));
        call.Add(scheduled ? 0 : call.Key(_keys.Priorities(job.Queue)));
        call.Add(scheduled ? 0 : call.Key(_keys.Enqueued));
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
        var parent = planned.ContinuesStep > 0 ? null : job.ParentId?.Value;
        Optional(RedisJobFields.ParentId, parent);
        Optional(RedisJobFields.TraceParent, job.TraceParent);
        Optional(RedisJobFields.TraceState, job.TraceState);
        Optional(RedisJobFields.CorrelationId, correlation);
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

        AddIndexEntries(call, job.Queue, job.Name, job.Tags, correlation, parent);
        call.Add(call.Key(_keys.Queues));
        call.Add(call.Key(_keys.QueuesByName));
        call.AddWaiting(_keys, job.ConcurrencyKey, job.RateLimitKey);
    }

    /// <summary>
    /// Adds the index entries a job is filed under when it is created, as Scripts/Parts/create.lua reads them: their
    /// number, then each one's KEYS position and its name in the job's entries set; then its tags, which enter the
    /// namespace's tags: their number, the KEYS positions of the namespace's tags and of its tag counter (0 twice for a
    /// job with no tag), and each tag. A job with a parent id is filed among its parent's children.
    /// </summary>
    private void AddIndexEntries(ScriptCall call, string queue, string name, IEnumerable<string> tags, string? correlation, string? parent)
    {
        var tagged = tags.ToList();
        var entries = new List<string> { RedisKeys.AllJobsEntry, RedisKeys.QueueJobsEntry(queue), RedisKeys.NameJobsEntry(name) };
        entries.AddRange(tagged.Select(tag => RedisKeys.IndexEntry(IJobIndex.TagIndex, tag)));
        if (correlation is not null)
        {
            entries.Add(RedisKeys.IndexEntry(IJobIndex.CorrelationIdIndex, correlation));
        }

        if (parent is not null)
        {
            entries.Add(RedisKeys.ChildrenEntry(parent));
        }

        call.Add(entries.Count);
        foreach (var entry in entries)
        {
            call.Add(call.Key(_keys.Namespace(entry)));
            call.Add(entry);
        }

        call.Add(tagged.Count);
        call.Add(tagged.Count == 0 ? 0 : call.Key(_keys.Tags));
        call.Add(tagged.Count == 0 ? 0 : call.Key(_keys.TagSequence));
        foreach (var tag in tagged)
        {
            call.Add(tag);
        }
    }

    /// <summary>The record's extension: what the job continues, as the store read it, and its place in a batch.</summary>
    private void AddExtension(ScriptCall call, PlannedJob planned, JobRead read, bool predictedHeld, string? continuedCorrelation)
    {
        call.Add(planned.Condition is { } condition ? RedisText.Integer((int)condition) : "");
        call.Add(planned.Continues is not null ? "k" : planned.ContinuesStep > 0 ? RedisText.Integer(planned.ContinuesStep) : "");
        call.Add(planned.Continues is { } parent ? call.Key(_keys.Job(parent)) : 0);
        call.Add(planned.Continues is { } continued ? call.Key(_keys.Continuations(continued)) : 0);
        call.Add(read.Holder is { } holder ? call.Key(_keys.Continuations(holder)) : 0);
        call.Add(continuedCorrelation is null ? "" : "1");
        call.Add(continuedCorrelation ?? "");
        call.Add(predictedHeld ? "1" : "");
        call.Add(planned.BatchRole);
        call.Add(read.Holder is { } held ? call.Key(_keys.Children(held)) : 0);
    }

    /// <summary>A job's outcome as the create script answers it; the state of a job created only when asked.</summary>
    private static JobCreation Creation(string result, bool withState) => result[0] switch
    {
        'c' => new JobCreation(
            new JobId(result[3..]),
            JobCreationOutcome.Created,
            withState ? (JobState)(result[1] - '0') : null),
        'd' => new JobCreation(new JobId(result[2..]), JobCreationOutcome.Duplicate),
        'r' => new JobCreation(new JobId(result[2..]), JobCreationOutcome.Rescheduled),
        _ => throw new InvalidOperationException($"The create script answered \"{result}\", which is not a creation."),
    };

    // The record code of a job created Scheduled; the create script decides the state of a continuation ('p') and a
    // batch continuation ('b') itself.
    private const char _scheduledCode = '0';

    private static readonly ImmutableArray<RedisValue> _continuedFields = [RedisJobFields.State, RedisJobFields.CorrelationId];

    // Scheduled, Enqueued, Processing, Failed, Awaiting and Unroutable jobs hold their unique keys.
    private static readonly FrozenSet<string> _activeStates = new[] { "0", "1", "2", "4", "7", "8" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>A job a create call stores, in the state its time puts it in, with its scheduledAt and duplicate policy.</summary>
    /// <param name="Job">The job.</param>
    /// <param name="Code">The state the script creates it in, as the create script's record names it.</param>
    /// <param name="ScheduledAt">Its time, for a scheduled job.</param>
    /// <param name="Policy">What a held key does: 'i' ignore, 'e' fail the call, 'r' move the scheduled holder.</param>
    private sealed record PlannedJob(NewJob Job, char Code, long? ScheduledAt, char Policy)
    {
        /// <summary>The condition of a continuation or batch continuation.</summary>
        public ContinuationCondition? Condition { get; init; }

        /// <summary>The stored job a continuation continues.</summary>
        public string? Continues { get; init; }

        /// <summary>The number, from 1, of the chain step before this one, which it continues; 0 for none.</summary>
        public int ContinuesStep { get; init; }

        /// <summary>"m" for a batch member, "c" for a batch continuation, "" otherwise.</summary>
        public string BatchRole { get; init; } = "";
    }

    /// <summary>What the store read for one job: the holder of its key, what that holder is, and the correlation id of the job it continues.</summary>
    private sealed record JobRead(string? Holder, string? ParentCorrelation)
    {
        public bool HolderActive { get; init; }

        public string? HolderCorrelation { get; init; }
    }

    /// <summary>The correlation id each job is stored with, and that of the job each continues.</summary>
    private sealed record Correlated(string?[] Stored, string?[] Continued)
    {
        public string? this[int index] => Stored[index];
    }

    /// <summary>
    /// The create script's answer: each job's outcome; for a call refused under DuplicatePolicy.Error, the job refused
    /// and its key's holder, with the outcomes of the jobs before it; for a batch, its id and state.
    /// </summary>
    private sealed record CreateReply(
        IReadOnlyList<string> Outcomes, int? RefusedAt = null, string? Holder = null, string? BatchId = null, BatchState? BatchState = null)
    {
        public static CreateReply NoParent { get; } = new([]) { IsNoParent = true };

        /// <summary>Whether the job a continuation continues is not stored, so nothing was.</summary>
        public bool IsNoParent { get; private init; }
    }
}
