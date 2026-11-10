using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop;

/// <summary>
/// The context of one execution of a job, passed to its handler and exposed to the services of the execution through
/// <see cref="IJobContextAccessor"/>.
/// </summary>
/// <remarks>Build one for a handler's unit test with <see cref="CreateForTest"/>.</remarks>
public sealed class JobContext
{
    /// <summary>The max attempts of a job whose type sets none.</summary>
    internal const int DefaultMaxAttempts = 5;

    internal static readonly IReadOnlyDictionary<string, string> EmptyTags = ReadOnlyDictionary<string, string>.Empty;

    private readonly Func<double, string?, Task> _reportProgress;

    internal JobContext(
        JobId jobId,
        string jobName,
        int attempt,
        int maxAttempts,
        DateTimeOffset enqueuedAt,
        DateTimeOffset? scheduledAt,
        string queue,
        IReadOnlyDictionary<string, string> tags,
        JobId? parentId,
        string? batchId,
        string? correlationId,
        ActivityContext traceContext,
        ILogger logger,
        Func<double, string?, Task> reportProgress)
    {
        JobId = jobId;
        JobName = jobName;
        Attempt = attempt;
        MaxAttempts = maxAttempts;
        EnqueuedAt = enqueuedAt;
        ScheduledAt = scheduledAt;
        Queue = queue;
        Tags = tags;
        ParentId = parentId;
        BatchId = batchId;
        CorrelationId = correlationId;
        TraceContext = traceContext;
        Logger = logger;
        _reportProgress = reportProgress;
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

    /// <summary>Gets the job's tags; empty in this version, which stores none.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; }

    /// <summary>Gets the id of the job that created this one; null in this version, which records none.</summary>
    public JobId? ParentId { get; }

    /// <summary>Gets the id of the batch the job belongs to; null in this version, which has no batches.</summary>
    public string? BatchId { get; }

    /// <summary>Gets the job's correlation id; null in this version, which stores none.</summary>
    public string? CorrelationId { get; }

    /// <summary>
    /// Gets the job's per-job parameters. This version stores none, so every call on them throws
    /// <see cref="NotSupportedException"/> rather than losing a value.
    /// </summary>
    public JobParameters Parameters { get; } = new();

    /// <summary>Gets the trace context the job carries; the default, no trace, in this version, which records none.</summary>
    public ActivityContext TraceContext { get; }

    /// <summary>Gets a logger whose entries carry the job's id, name and attempt in a logging scope.</summary>
    public ILogger Logger { get; }

    /// <summary>
    /// Reports how far the execution has come. This version stores no progress: the report is checked and then
    /// dropped.
    /// </summary>
    /// <param name="fraction">How much of the work is done, from 0 to 1.</param>
    /// <param name="message">What the handler is doing, or null.</param>
    /// <returns>A task that completes when the report has been taken.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fraction"/> is not between 0 and 1.</exception>
    public Task ReportProgressAsync(double fraction, string? message = null)
    {
        if (double.IsNaN(fraction) || fraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "Progress is a fraction from 0 to 1.");
        }

        return _reportProgress(fraction, message);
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
    /// <param name="tags">The tags; none when null.</param>
    /// <param name="parentId">The parent job's id, or null.</param>
    /// <param name="batchId">The batch id, or null.</param>
    /// <param name="correlationId">The correlation id, or null.</param>
    /// <param name="traceContext">The trace context.</param>
    /// <param name="logger">The logger; one that discards everything when null.</param>
    /// <param name="onProgress">Receives each progress report; reports are dropped when null.</param>
    /// <returns>The context.</returns>
    /// <exception cref="ArgumentException">The job name or queue is blank or padded.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The attempt or max attempts is out of range.</exception>
    public static JobContext CreateForTest(
        JobId? jobId = null,
        string jobName = "test-job",
        int attempt = 1,
        int maxAttempts = DefaultMaxAttempts,
        DateTimeOffset? enqueuedAt = null,
        DateTimeOffset? scheduledAt = null,
        string queue = BellhopWorkerOptions.DefaultQueue,
        IReadOnlyDictionary<string, string>? tags = null,
        JobId? parentId = null,
        string? batchId = null,
        string? correlationId = null,
        ActivityContext traceContext = default,
        ILogger? logger = null,
        Func<double, string?, Task>? onProgress = null)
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

        return new JobContext(
            jobId ?? new JobId("test-job-1"),
            jobName,
            attempt,
            maxAttempts,
            enqueuedAt ?? DateTimeOffset.UnixEpoch,
            scheduledAt,
            queue,
            tags ?? EmptyTags,
            parentId,
            batchId,
            correlationId,
            traceContext,
            logger ?? NullLogger.Instance,
            onProgress ?? DropProgress);
    }

    /// <summary>What a report does on a worker until progress is stored.</summary>
    internal static Task DropProgress(double fraction, string? message) => Task.CompletedTask;
}

/// <summary>
/// The typed per-job parameters of a job. This version does not store them yet, so every call throws
/// <see cref="NotSupportedException"/> instead of losing a value.
/// </summary>
public sealed class JobParameters
{
    internal JobParameters()
    {
    }

    /// <summary>Reads a parameter.</summary>
    /// <typeparam name="T">The parameter's type.</typeparam>
    /// <param name="key">The parameter's key.</param>
    /// <returns>The parameter's value.</returns>
    /// <exception cref="NotSupportedException">Always, in this version.</exception>
    public T Get<T>(string key) => throw NotSupported();

    /// <summary>Sets a parameter.</summary>
    /// <typeparam name="T">The parameter's type.</typeparam>
    /// <param name="key">The parameter's key.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="NotSupportedException">Always, in this version.</exception>
    public void Set<T>(string key, T value) => throw NotSupported();

    private static NotSupportedException NotSupported() =>
        new("This preview of Bellhop does not store per-job parameters yet, so they can be neither set nor read.");
}
