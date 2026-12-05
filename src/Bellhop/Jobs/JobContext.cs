using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Bellhop.Execution;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.Jobs;

/// <summary>
/// The context of one execution of a job, passed to its handler and exposed to the services of the execution through
/// <see cref="IJobContextAccessor"/>.
/// </summary>
/// <remarks>Build one for a handler's unit test with <see cref="CreateForTest"/>.</remarks>
public sealed class JobContext
{
    /// <summary>The max attempts of a job when nothing sets them.</summary>
    internal const int DefaultMaxAttempts = RetryBackoff.DefaultMaxAttempts;

    private readonly Func<double, string?, Task> _reportProgress;

    // Null in a test context, whose tags are kept here only.
    private readonly Func<string, CancellationToken, Task<bool>>? _storeTag;

    private readonly object _tagGate = new();

    // Replaced, never changed, so a reader of Tags holds a list no writer touches.
    private IReadOnlyList<string> _tags;

    // The tags being written to the store, each with the failure its write ended with, so a second call for one waits.
    private readonly Dictionary<string, Task<Exception?>> _pendingTags = new(StringComparer.Ordinal);

    internal JobContext(
        JobId jobId,
        string jobName,
        int attempt,
        int maxAttempts,
        DateTimeOffset enqueuedAt,
        DateTimeOffset? scheduledAt,
        string queue,
        IReadOnlyList<string> tags,
        JobId? parentId,
        string? batchId,
        string? correlationId,
        JobParameters parameters,
        ActivityContext traceContext,
        ILogger logger,
        Func<double, string?, Task> reportProgress,
        Func<string, CancellationToken, Task<bool>>? storeTag)
    {
        JobId = jobId;
        JobName = jobName;
        Attempt = attempt;
        MaxAttempts = maxAttempts;
        EnqueuedAt = enqueuedAt;
        ScheduledAt = scheduledAt;
        Queue = queue;
        _tags = tags;
        ParentId = parentId;
        BatchId = batchId;
        CorrelationId = correlationId;
        Parameters = parameters;
        TraceContext = traceContext;
        Logger = logger;
        _reportProgress = reportProgress;
        _storeTag = storeTag;
    }

    /// <summary>Gets the job's id.</summary>
    public JobId JobId { get; }

    /// <summary>Gets the job's stable name, as it is stored.</summary>
    public string JobName { get; }

    /// <summary>Gets the number of this attempt, from 1; an attempt is counted when a worker claims the job.</summary>
    public int Attempt { get; }

    /// <summary>Gets how many attempts the job gets in all.</summary>
    public int MaxAttempts { get; }

    /// <summary>Gets when the job was created, by enqueueing or scheduling it, by the store's clock.</summary>
    public DateTimeOffset EnqueuedAt { get; }

    /// <summary>Gets the time the job was scheduled for, by the store's clock; null for a job enqueued without a time.</summary>
    public DateTimeOffset? ScheduledAt { get; }

    /// <summary>Gets the queue the job ran from.</summary>
    public string Queue { get; }

    /// <summary>
    /// Gets the job's tags, each <c>key</c> or <c>key:value</c>, in the order they were first set: those it was stored
    /// with, then those this execution added with <see cref="AddTagAsync"/>. Empty when it has none.
    /// </summary>
    public IReadOnlyList<string> Tags
    {
        get
        {
            lock (_tagGate)
            {
                return _tags;
            }
        }
    }

    /// <summary>Gets the id of the job whose execution created this one; null for a job created outside any execution.</summary>
    public JobId? ParentId { get; }

    /// <summary>
    /// Gets the id of the batch the job is a member of, or that it continues as a batch continuation
    /// (<see cref="IJobClient.CreateBatchAsync"/>); null for any other job.
    /// </summary>
    public string? BatchId { get; }

    /// <summary>
    /// Gets the job's correlation id: its parent's for a continuation or a job created during a job's execution, and
    /// otherwise the one captured when it was created. The jobs this execution creates carry it. Null only for a job
    /// stored by a Bellhop version that kept none.
    /// </summary>
    public string? CorrelationId { get; }

    /// <summary>
    /// Gets the job's per-job parameters, shared with the execution middleware; values set here are stored with the job
    /// when the attempt's outcome is written.
    /// </summary>
    public JobParameters Parameters { get; }

    /// <summary>
    /// Gets the trace context stored on the job, which jobs enqueued or scheduled during this execution carry over; the
    /// default, no trace, when the job has none.
    /// </summary>
    public ActivityContext TraceContext { get; }

    /// <summary>
    /// Gets a logger whose entries carry the job's id, name, attempt, queue and correlation id in a logging scope, and are
    /// kept in the job's captured log (<see cref="BellhopOptions.CapturedLogLevel"/>); its category is the handler type's
    /// full name.
    /// </summary>
    public ILogger Logger { get; }

    /// <summary>
    /// Reports how far the execution has come: stores the report as the job's progress, replacing the earlier one, so a
    /// report without a message stores none.
    /// </summary>
    /// <remarks>
    /// Reports made while one is being written are not queued: only the latest is written next. A report the store refuses
    /// because this attempt no longer holds the job, as its lease was lost or the job left processing, or one the store
    /// cannot write, is dropped and logged, not thrown. Once the handler has returned, a report still waiting to be written
    /// is dropped and a later one is ignored. In a context built by <see cref="CreateForTest"/>, the report is
    /// checked the same way and passed to its <c>onProgress</c>.
    /// </remarks>
    /// <param name="fraction">How much of the work is done, from 0 to 1.</param>
    /// <param name="message">
    /// What the handler is doing, at most <see cref="JobProgress.MaxMessageLength"/> characters, or null.
    /// </param>
    /// <returns>
    /// A task that completes once this report or a later one is stored, or dropped; it is cancelled when the execution's
    /// cancellation token is.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fraction"/> is not between 0 and 1.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is longer than <see cref="JobProgress.MaxMessageLength"/>, or holds a NUL character or an
    /// unpaired surrogate. The exception's message never quotes it.
    /// </exception>
    public Task ReportProgressAsync(double fraction, string? message = null)
    {
        JobProgress.Validate(fraction, message);
        return _reportProgress(fraction, message);
    }

    /// <summary>
    /// Tags the job, as <see cref="EnqueueOptions.Tags"/> describes a tag: the tag is stored on the job and the job filed
    /// under it in the store's index at once, in one atomic step, and it shows on <see cref="Tags"/>. It is kept whatever
    /// the attempt's outcome, also when the attempt fails. A tag the job already carries changes nothing.
    /// </summary>
    /// <remarks>
    /// Safe to call from several threads at once. A call for a tag another call is still writing waits for that write and
    /// fails as it failed, except when it was cancelled: then the waiting call writes the tag itself, under its own token.
    /// In a context built by <see cref="CreateForTest"/>, the tag is checked the same way and added to
    /// <see cref="Tags"/> only.
    /// </remarks>
    /// <param name="tag">The tag, <c>key</c> or <c>key:value</c>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes once the tag is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tag"/> is null.</exception>
    /// <exception cref="ArgumentException">The tag is not valid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The tag is new and the job already carries <see cref="NewJob.MaxTagCount"/> tags, the most a job carries (this is
    /// not an <see cref="ArgumentException"/>: the tag itself is valid); or this attempt no longer holds the job, as its
    /// lease was lost or the job left processing, so nothing was stored.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public Task AddTagAsync(string tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid, so it was not added. {problem} {JobTags.Shape}", nameof(tag));
        }

        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<Exception?> written;
        lock (_tagGate)
        {
            if (_tags.Contains(tag, StringComparer.Ordinal))
            {
                return Task.CompletedTask;
            }

            if (_pendingTags.TryGetValue(tag, out var pending))
            {
                return AwaitPendingAsync(tag, pending, ct);
            }

            if (_tags.Count + _pendingTags.Count >= NewJob.MaxTagCount)
            {
                throw new InvalidOperationException(
                    $"Job {JobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.");
            }

            if (_storeTag is null)
            {
                _tags = [.. _tags, tag];
                return Task.CompletedTask;
            }

            written = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTags.Add(tag, written.Task);
        }

        return StoreTagAsync(_storeTag, tag, written, ct);
    }

    /// <summary>
    /// Builds a context for a handler's unit test, with no host, store or service provider. Every member returns what
    /// is given here, or the default shown.
    /// </summary>
    /// <param name="jobId">The job's id; <c>test-job-1</c> when null.</param>
    /// <param name="jobName">The job's stable name.</param>
    /// <param name="attempt">The attempt number, at least 1.</param>
    /// <param name="maxAttempts">How many attempts the job gets, at least <paramref name="attempt"/>.</param>
    /// <param name="enqueuedAt">When the job was created; the Unix epoch when null.</param>
    /// <param name="scheduledAt">The time the job was scheduled for, or null.</param>
    /// <param name="queue">The queue.</param>
    /// <param name="tags">
    /// The tags the job was stored with, each valid as <see cref="EnqueueOptions.Tags"/> describes it; a tag given twice
    /// is kept once. None when null. <see cref="AddTagAsync"/> adds to them.
    /// </param>
    /// <param name="parentId">The parent job's id, or null.</param>
    /// <param name="batchId">The batch id, or null.</param>
    /// <param name="correlationId">The correlation id, or null.</param>
    /// <param name="traceContext">The trace context.</param>
    /// <param name="logger">The logger; one that discards everything when null.</param>
    /// <param name="onProgress">Receives each progress report; reports are dropped when null.</param>
    /// <param name="serializer">
    /// Writes and reads the parameters, which start empty; the reflection-based <see cref="SystemTextJsonJobSerializer"/>
    /// when null, created when a parameter is first used.
    /// </param>
    /// <returns>The context.</returns>
    /// <exception cref="ArgumentException">The job name or queue is blank or padded, or the tags are not valid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The attempt or max attempts is out of range.</exception>
    public static JobContext CreateForTest(
        JobId? jobId = null,
        string jobName = "test-job",
        int attempt = 1,
        int maxAttempts = DefaultMaxAttempts,
        DateTimeOffset? enqueuedAt = null,
        DateTimeOffset? scheduledAt = null,
        string queue = BellhopWorkerOptions.DefaultQueue,
        IReadOnlyList<string>? tags = null,
        JobId? parentId = null,
        string? batchId = null,
        string? correlationId = null,
        ActivityContext traceContext = default,
        ILogger? logger = null,
        Func<double, string?, Task>? onProgress = null,
        IJobSerializer? serializer = null)
    {
        if (!JobMetadataRules.IsValidIdentifier(jobName))
        {
            throw new ArgumentException("The job name must not be blank or start or end with white space.", nameof(jobName));
        }

        if (!JobMetadataRules.IsValidIdentifier(queue))
        {
            throw new ArgumentException("The queue must not be blank or start or end with white space.", nameof(queue));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, attempt);
        var kept = JobTags.None;
        if (tags is not null && JobTags.TryCopy(tags, out kept) is { } problem)
        {
            throw new ArgumentException($"The tags are not valid. {problem} {JobTags.Shape}", nameof(tags));
        }

        return new JobContext(
            jobId ?? new JobId("test-job-1"),
            jobName,
            attempt,
            maxAttempts,
            enqueuedAt ?? DateTimeOffset.UnixEpoch,
            scheduledAt,
            queue,
            kept,
            parentId,
            batchId,
            correlationId,
            new JobParameters(serializer, JobParameters.None),
            traceContext,
            logger ?? NullLogger.Instance,
            onProgress ?? DropProgressAsync,
            storeTag: null);
    }

    private async Task StoreTagAsync(
        Func<string, CancellationToken, Task<bool>> storeTag, string tag, TaskCompletionSource<Exception?> written, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            var held = await (storeTag(tag, ct) ?? throw new InvalidOperationException("The store returned no task for the tag.")).ConfigureAwait(false);
            if (!held)
            {
                failure = new InvalidOperationException(
                    $"This attempt of job {JobId} no longer holds the job: its lease was lost or the job left processing, so the " +
                    "tag was not stored.");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        lock (_tagGate)
        {
            _pendingTags.Remove(tag);
            if (failure is null)
            {
                _tags = [.. _tags, tag];
            }
        }

        written.SetResult(failure);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Waits for another call's write of the same tag and fails as it failed, unless it was cancelled, which is that
    /// call's own: the tag is then added again under this call's token.
    /// </summary>
    private async Task AwaitPendingAsync(string tag, Task<Exception?> pending, CancellationToken ct)
    {
        switch (await pending.WaitAsync(ct).ConfigureAwait(false))
        {
            case OperationCanceledException:
                await AddTagAsync(tag, ct).ConfigureAwait(false);
                break;
            case { } failure:
                ExceptionDispatchInfo.Throw(failure);
                break;
        }
    }

    /// <summary>What a report does in a test context built without <c>onProgress</c>.</summary>
    private static Task DropProgressAsync(double fraction, string? message) => Task.CompletedTask;
}
