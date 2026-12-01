using Bellhop.Execution;
using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>A stored job as it was when it was read.</summary>
/// <remarks>A class, not a record, so that printing it never prints the payload.</remarks>
public sealed class JobInfo
{
    /// <summary>Gets the job's id.</summary>
    public required JobId Id { get; init; }

    /// <summary>Gets the job's stable name, the identity it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the job's state.</summary>
    public required JobState State { get; init; }

    /// <summary>Gets the queue the job is in.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the job's priority within its queue.</summary>
    public int Priority { get; init; }

    /// <summary>Gets the serialized job, a JSON document.</summary>
    public required string Payload { get; init; }

    /// <summary>Gets when the job was stored, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Gets the time the job was scheduled for, by the store's clock: kept after it is enqueued, and set even when that
    /// time had already passed when it was scheduled. Null for a job that was enqueued without a time.
    /// </summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>Gets when a failed job is enqueued again, by the store's clock; null when it is not waiting for a retry.</summary>
    public DateTimeOffset? RetryAt { get; init; }

    /// <summary>Gets the number of the job's latest attempt, counted when a worker claims it; 0 before its first claim.</summary>
    public int Attempt { get; init; }

    /// <summary>Gets how many attempts the job gets in all, as it was stored when the job was created; 5 when not set.</summary>
    public int MaxAttempts { get; init; } = RetryBackoff.DefaultMaxAttempts;

    /// <summary>
    /// Gets the waits after the job's failed attempts, as stored when the job was created (see
    /// <see cref="NewJob.RetryDelays"/>); 10 s, 1 min, 5 min and 30 min when not set.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = RetryBackoff.DefaultDelays;

    /// <summary>
    /// Gets how long one attempt of the job may run, counted from its claim, before its handler's token is signalled,
    /// as stored when the job was created (see <see cref="NewJob.Timeout"/>); 5 minutes when not set.
    /// </summary>
    public TimeSpan Timeout { get; init; } = JobTimeout.Default;

    /// <summary>
    /// Gets the job's unique key, as it was stored when the job was created (see <see cref="NewJob.UniqueKey"/>); null
    /// when it has none.
    /// </summary>
    public string? UniqueKey { get; init; }

    /// <summary>
    /// Gets the job's concurrency key, as it was filled and stored when the job was created (see
    /// <see cref="NewJob.ConcurrencyKey"/>); null when it has none.
    /// </summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>
    /// Gets the job's rate-limit key, as it was stored when the job was created (see <see cref="NewJob.RateLimitKey"/>);
    /// null when it has none.
    /// </summary>
    public string? RateLimitKey { get; init; }

    /// <summary>
    /// Gets whether the job is LongRunning, as it was stored when the job was created (see <see cref="NewJob.IsLongRunning"/>).
    /// </summary>
    public bool IsLongRunning { get; init; }

    /// <summary>Gets the id of the node whose worker holds the job's lease; null when the job is not processing.</summary>
    public string? LeaseOwner { get; init; }

    /// <summary>
    /// Gets when the job's lease ends unless it is renewed, by the store's clock; null when the job is not processing.
    /// </summary>
    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>
    /// Gets whether the job's cancellation was requested while it was processing. Its handler's token is then signalled,
    /// and the job is cancelled rather than run again when its run ends without succeeding or being dead-lettered. It
    /// stays set after the job has left processing.
    /// </summary>
    public bool CancellationRequested { get; init; }

    /// <summary>
    /// Gets the id of the job this one continues, for a continuation (see <see cref="ContinuationCondition"/>), or else
    /// of the job whose execution created it; null for a job created outside any execution that continues no job.
    /// </summary>
    public JobId? ParentId { get; init; }

    /// <summary>
    /// Gets which outcome of its parent releases the job, for a continuation or a chain step after the first; null for
    /// any other job.
    /// </summary>
    public ContinuationCondition? ContinuationCondition { get; init; }

    /// <summary>
    /// Gets the id of the batch the job is a member of (<see cref="IJobClient.CreateBatchAsync"/>) or, for a batch
    /// continuation, whose <see cref="ContinuationCondition"/> is <see cref="Jobs.ContinuationCondition.OnBatchSucceeded"/>
    /// or <see cref="Jobs.ContinuationCondition.OnBatchCompleted"/>, of the batch it continues; null for any other job. A
    /// batch continuation keeps the id after its batch is removed.
    /// </summary>
    public string? BatchId { get; init; }

    /// <summary>
    /// Gets the W3C Trace Context <c>traceparent</c> the job carries, such as
    /// <c>00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01</c>; null when it carries no trace context.
    /// </summary>
    public string? TraceParent { get; init; }

    /// <summary>Gets the W3C Trace Context <c>tracestate</c> that goes with <see cref="TraceParent"/>; null when there is none.</summary>
    public string? TraceState { get; init; }

    /// <summary>
    /// Gets the job's per-job parameters as they are stored: each key with its value as a JSON document. Empty when the
    /// job has none. Read them typed through <see cref="JobContext.Parameters"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = JobParameters.None;

    /// <summary>
    /// Gets the job's tags, each <c>key</c> or <c>key:value</c>, in the order they were first set: at enqueue, by the job
    /// type's <see cref="Attributes.TagAttribute"/>, by enqueue middleware, or by a handler through
    /// <see cref="JobContext.AddTagAsync"/>. Empty when it has none.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = JobTags.None;

    /// <summary>
    /// Gets the job's correlation id: its parent's for a continuation or a job created during a job's execution, and
    /// otherwise the one captured when it was created. Null only for a job stored by a Bellhop version that kept none.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets the latest progress the job's handler reported; null when none was ever reported. A later report replaces it,
    /// and it is kept across attempts and requeues until then, and removed only with the job.
    /// </summary>
    public JobProgress? Progress { get; init; }
}
