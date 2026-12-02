using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// Batches: a hash with counts of the members by kind of state, which the scripts that move a member keep in step.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    /// <remarks>
    /// One create script call stores the batch and all its jobs. The batch's id is the namespace's next batch sequence
    /// number, as a job's is its next job sequence number, so batch ids are unique across the store. The batch's hash
    /// counts its members created, those succeeded and those unfinished; every script that finishes, requeues or removes a
    /// member changes the counts, and moves the batch and releases its continuations by them, in its step.
    /// </remarks>
    public async Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        JobTransition.RequireNode(node, nameof(node));
        if (batch.Members.Count == 0)
        {
            throw new ArgumentException("A batch has at least one member.", nameof(batch));
        }

        foreach (var member in batch.Members)
        {
            ContinuationRules.RequireNoTime(member, nameof(batch));
        }

        foreach (var continuation in batch.Continuations)
        {
            ContinuationRules.RequireBatchCondition(continuation.Condition, nameof(batch));
            ContinuationRules.RequireNoTime(continuation.Job, nameof(batch));
            if (continuation.Job.ParentId is not null)
            {
                throw new ArgumentException("A batch continuation continues its batch, not a job, so it has no parent id.", nameof(batch));
            }
        }

        ct.ThrowIfCancellationRequested();
        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);

        // No job of a batch has a time to reschedule, so only DuplicatePolicy.Error differs from ignoring the held key.
        var planned = batch.Members
            .Select(member => new PlannedJob(member, Code(JobState.Enqueued), null, PolicyOf(member)) { BatchRole = "m" })
            .Concat(batch.Continuations.Select(c => new PlannedJob(c.Job, BatchContinuationCode, null, PolicyOf(c.Job))
            {
                Condition = c.Condition,
                BatchRole = "c",
            }))
            .ToList();
        var reply = await CreateAsync(database, now, planned, batch.Name, node, ct).ConfigureAwait(false);
        var count = batch.Members.Count;
        if (reply.RefusedAt is { } refused)
        {
            var before = reply.Outcomes
                .Select((o, i) => o[0] == 'c'
                    ? new JobCreation(new JobId(o[2..]), JobCreationOutcome.Created, i < count ? JobState.Enqueued : JobState.Awaiting)
                    : Creation(o, withState: false))
                .Append(new JobCreation(new JobId(reply.Holder!), JobCreationOutcome.Duplicate))
                .ToList();
            return refused < count
                ? new BatchCreation(null, null, before, [])
                : new BatchCreation(null, null, before[..count], before[count..]);
        }

        var creations = reply.Outcomes.Select(o => Creation(o, withState: true)).ToList();
        return new BatchCreation(reply.BatchId, reply.BatchState, creations[..count], creations[count..]);
    }

    /// <inheritdoc/>
    public async Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        ct.ThrowIfCancellationRequested();
        if (!_ids.TrySequence(batchId, out _))
        {
            return null;
        }

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var fields = await database.HashGetAllAsync(_keys.Batch(batchId)).ConfigureAwait(false);
        return fields.Length == 0 ? null : BatchRecord(batchId, fields.ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal));
    }

    private static char PolicyOf(NewJob job) => job.DuplicatePolicy == DuplicatePolicy.Error ? 'e' : 'i';

    /// <summary>A batch from a script's reply that is an HGETALL's flat list of its hash's fields and values.</summary>
    private static BatchInfo BatchRecord(string id, RedisResult reply)
    {
        var values = (RedisResult[])reply!;
        var fields = new Dictionary<string, string>(values.Length / 2, StringComparer.Ordinal);
        for (var i = 0; i + 1 < values.Length; i += 2)
        {
            fields[(string)values[i]!] = (string)values[i + 1]!;
        }

        return BatchRecord(id, fields);
    }

    private static BatchInfo BatchRecord(string id, Dictionary<string, string> fields) => new()
    {
        Id = id,
        Name = fields[BatchName],
        State = (BatchState)RedisText.ParseInteger(fields[BatchStateField]),
        CreatedAt = RedisText.Time(RedisText.ParseInteger(fields[BatchCreated])),
        MemberCount = (int)RedisText.ParseInteger(fields[BatchMembers]),
    };

    // The create script's record code of a batch continuation: Awaiting while the batch has members, Enqueued otherwise.
    private const char BatchContinuationCode = 'b';

    // The fields of a batch's hash the store reads back.
    private const string BatchName = "name";
    private const string BatchStateField = "state";
    private const string BatchCreated = "created";
    private const string BatchMembers = "members";
    private const string BatchUnfinished = "unfinished";
}
