using Bellhop.Execution;
using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// A job for <see cref="IJobStore.CreateJobAsync"/> to store: what the client built from the application's call.
/// </summary>
/// <remarks>
/// With neither <see cref="ScheduledAt"/> nor <see cref="Delay"/>, the job is enqueued. With one of them, the store
/// decides against its own clock whether the requested time is still in the future, so the decision never depends on
/// a node's clock.
/// </remarks>
public sealed class NewJob
{
    /// <summary>The longest job name, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxNameLength = 200;

    /// <summary>The longest queue name, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxQueueLength = 200;

    /// <summary>The longest unique key, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxUniqueKeyLength = 200;

    /// <summary>The longest concurrency or rate-limit key, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxThrottleKeyLength = 200;

    /// <summary>The longest tracestate, in characters, that W3C Trace Context allows and every store must keep.</summary>
    public const int MaxTraceStateLength = TraceContextText.MaxTraceStateLength;

    /// <summary>The most retry delays a job holds, which every store must keep.</summary>
    public const int MaxRetryDelayCount = RetryBackoff.MaxDelayCount;

    /// <summary>The longest retry delay: 30 days, as long as dead letters are kept by default.</summary>
    public static readonly TimeSpan MaxRetryDelay = RetryBackoff.MaxDelay;

    /// <summary>The longest timeout: 30 days.</summary>
    public static readonly TimeSpan MaxTimeout = JobTimeout.Max;

    /// <summary>Creates the request.</summary>
    /// <param name="name">The job's stable name.</param>
    /// <param name="payload">The serialized job, a JSON document.</param>
    /// <param name="queue">The queue it goes to.</param>
    /// <param name="priority">Its priority within the queue.</param>
    /// <param name="scheduledAt">The time it should run at, or null.</param>
    /// <param name="delay">How long after the store's current time it should run, or null.</param>
    /// <param name="parentId">The id of the job whose execution creates it, or null.</param>
    /// <param name="traceParent">The W3C Trace Context <c>traceparent</c> it carries, or null for none.</param>
    /// <param name="traceState">
    /// The W3C Trace Context <c>tracestate</c> that goes with <paramref name="traceParent"/>, or null for none.
    /// </param>
    /// <param name="maxAttempts">How many attempts it gets in all, at least 1; 5 when not given.</param>
    /// <param name="retryDelays">
    /// The waits after its failed attempts, the last one repeating (see <see cref="RetryDelays"/>); null for 10 s, 1 min,
    /// 5 min and 30 min. The list is copied.
    /// </param>
    /// <param name="timeout">
    /// How long one attempt may run before its handler's token is signalled, greater than zero and at most
    /// <see cref="MaxTimeout"/>; null for 5 minutes.
    /// </param>
    /// <param name="uniqueKey">
    /// The key no other active job may hold (see <see cref="UniqueKey"/>), or null for none. Keys are compared
    /// ordinally, character for character.
    /// </param>
    /// <param name="duplicatePolicy">What happens when an active job holds <paramref name="uniqueKey"/>.</param>
    /// <param name="concurrencyKey">
    /// The key that limits how many jobs with it are processing at once (see <see cref="ConcurrencyKey"/>), or null for none.
    /// </param>
    /// <param name="rateLimitKey">
    /// The key whose rate limit bounds the job's starts (see <see cref="RateLimitKey"/>), or null for none.
    /// </param>
    /// <param name="isLongRunning">Whether the job counts against a worker's LongRunning limit.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="payload"/> or <paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name, queue, unique key, concurrency key or rate-limit key is blank, padded, longer than
    /// <see cref="MaxNameLength"/>, <see cref="MaxQueueLength"/>, <see cref="MaxUniqueKeyLength"/> or
    /// <see cref="MaxThrottleKeyLength"/>, or holds a control character or an unpaired surrogate; the payload is empty;
    /// both <paramref name="scheduledAt"/> and <paramref name="delay"/> are given; <paramref name="traceParent"/> is not a W3C traceparent; or
    /// <paramref name="traceState"/> is given without it, is longer than <see cref="MaxTraceStateLength"/> or holds a
    /// character outside printable ASCII; or <paramref name="retryDelays"/> is empty, has more than
    /// <see cref="MaxRetryDelayCount"/> delays, or one that is negative or longer than <see cref="MaxRetryDelay"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxAttempts"/> is less than 1, <paramref name="timeout"/> is not greater than zero or is longer
    /// than <see cref="MaxTimeout"/>, or <paramref name="duplicatePolicy"/> is not a defined value.
    /// </exception>
    public NewJob(
        string name,
        string payload,
        string queue,
        int priority = 0,
        DateTimeOffset? scheduledAt = null,
        TimeSpan? delay = null,
        JobId? parentId = null,
        string? traceParent = null,
        string? traceState = null,
        int maxAttempts = RetryBackoff.DefaultMaxAttempts,
        IReadOnlyList<TimeSpan>? retryDelays = null,
        TimeSpan? timeout = null,
        string? uniqueKey = null,
        DuplicatePolicy duplicatePolicy = DuplicatePolicy.Ignore,
        string? concurrencyKey = null,
        string? rateLimitKey = null,
        bool isLongRunning = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(queue);
        RequireIdentifier(name, MaxNameLength, nameof(name));
        RequireIdentifier(queue, MaxQueueLength, nameof(queue));
        ArgumentException.ThrowIfNullOrEmpty(payload);
        if (scheduledAt is not null && delay is not null)
        {
            throw new ArgumentException("A job is scheduled at a time or after a delay, not both.", nameof(delay));
        }

        RequireTraceContext(traceParent, traceState);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        var delays = retryDelays is null ? RetryBackoff.DefaultDelays : RetryBackoff.Copy(retryDelays);
        if (RetryBackoff.FindProblem(delays) is { } delayProblem)
        {
            throw new ArgumentException($"The retry delays are not valid. {delayProblem}", nameof(retryDelays));
        }

        if (timeout is { } given && JobTimeout.FindProblem(given) is { } timeoutProblem)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), given, timeoutProblem);
        }

        if (uniqueKey is not null)
        {
            RequireIdentifier(uniqueKey, MaxUniqueKeyLength, nameof(uniqueKey));
        }

        if (concurrencyKey is not null)
        {
            RequireIdentifier(concurrencyKey, MaxThrottleKeyLength, nameof(concurrencyKey));
        }

        if (rateLimitKey is not null)
        {
            RequireIdentifier(rateLimitKey, MaxThrottleKeyLength, nameof(rateLimitKey));
        }

        if (!Enum.IsDefined(duplicatePolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(duplicatePolicy), duplicatePolicy, "The duplicate policy is not a defined value.");
        }

        Name = name;
        Payload = payload;
        Queue = queue;
        Priority = priority;
        ScheduledAt = scheduledAt?.ToUniversalTime();
        Delay = delay;
        ParentId = parentId;
        TraceParent = traceParent;
        TraceState = traceState;
        MaxAttempts = maxAttempts;
        RetryDelays = delays;
        Timeout = timeout ?? JobTimeout.Default;
        UniqueKey = uniqueKey;
        DuplicatePolicy = duplicatePolicy;
        ConcurrencyKey = concurrencyKey;
        RateLimitKey = rateLimitKey;
        IsLongRunning = isLongRunning;
    }

    /// <summary>Gets the job's stable name.</summary>
    public string Name { get; }

    /// <summary>Gets the serialized job.</summary>
    public string Payload { get; }

    /// <summary>Gets the queue the job goes to.</summary>
    public string Queue { get; }

    /// <summary>Gets the job's priority within its queue.</summary>
    public int Priority { get; }

    /// <summary>Gets the time the job should run at, with a zero offset; null when it is not scheduled at a time.</summary>
    public DateTimeOffset? ScheduledAt { get; }

    /// <summary>Gets how long after the store's current time the job should run; null when it is not scheduled after a delay.</summary>
    public TimeSpan? Delay { get; }

    /// <summary>Gets the id of the job whose execution creates this one; null when it is created outside any execution.</summary>
    public JobId? ParentId { get; }

    /// <summary>Gets the W3C Trace Context <c>traceparent</c> the job carries; null when it carries none.</summary>
    public string? TraceParent { get; }

    /// <summary>Gets the W3C Trace Context <c>tracestate</c> that goes with <see cref="TraceParent"/>; null when there is none.</summary>
    public string? TraceState { get; }

    /// <summary>Gets how many attempts the job gets in all.</summary>
    public int MaxAttempts { get; }

    /// <summary>
    /// Gets the waits after the job's failed attempts: the first after attempt 1, the second after attempt 2, and the
    /// last one after every later attempt. Each wait is spread by up to a fifth either way when it is used.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; }

    /// <summary>
    /// Gets how long one attempt of the job may run, counted from its claim, before its handler's token is signalled.
    /// </summary>
    public TimeSpan Timeout { get; }

    /// <summary>
    /// Gets the job's unique key: while a job holding it is <see cref="JobState.Scheduled"/>,
    /// <see cref="JobState.Enqueued"/>, <see cref="JobState.Processing"/>, <see cref="JobState.Awaiting"/>,
    /// <see cref="JobState.Failed"/> or <see cref="JobState.Unroutable"/>, no other job with it is stored. Null when the
    /// job has none.
    /// </summary>
    public string? UniqueKey { get; }

    /// <summary>
    /// Gets what happens when an active job holds <see cref="UniqueKey"/>; it decides nothing for a job without one.
    /// </summary>
    public DuplicatePolicy DuplicatePolicy { get; }

    /// <summary>Checks what every store refuses in a call of <see cref="IJobStore.CreateJobsAsync"/> before it stores anything.</summary>
    /// <exception cref="ArgumentException">
    /// A job is null, has a time or a delay, or has the unique key of an earlier job of the list. The message names the
    /// indexes, never the key, which can carry application data.
    /// </exception>
    internal static void RequireBulkEnqueue(IReadOnlyList<NewJob> jobs, string parameterName)
    {
        Dictionary<string, int>? keys = null;
        for (var index = 0; index < jobs.Count; index++)
        {
            var job = jobs[index] ?? throw new ArgumentException($"The job at index {index} is null; nothing was stored.", parameterName);
            if (job.ScheduledAt is not null || job.Delay is not null)
            {
                throw new ArgumentException(
                    $"The job at index {index} has a time or a delay, but a bulk create only enqueues; nothing was stored.", parameterName);
            }

            if (job.UniqueKey is { } key)
            {
                keys ??= new(StringComparer.Ordinal);
                if (!keys.TryAdd(key, index))
                {
                    throw new ArgumentException(
                        $"The jobs at indexes {keys[key]} and {index} have the same unique key, so nothing was stored. One " +
                        "call can create only one job per unique key.",
                        parameterName);
                }
            }
        }
    }

    /// <summary>
    /// Gets the job's concurrency key, as filled at enqueue: no claim makes more <see cref="JobState.Processing"/> jobs
    /// with it, across all nodes, than the key's Max (1 when none is set). Compared ordinally; null when the job has none.
    /// </summary>
    public string? ConcurrencyKey { get; }

    /// <summary>
    /// Gets the job's rate-limit key: while a rate limit is set for it, no claim starts the job once the limit's starts
    /// with the key lie in the current window. Compared ordinally; null when the job has none.
    /// </summary>
    public string? RateLimitKey { get; }

    /// <summary>
    /// Gets whether the job is LongRunning: a claim that carries a <see cref="JobClaim.LongRunningLimit"/> skips it while
    /// that many LongRunning jobs are processing under the claiming node.
    /// </summary>
    public bool IsLongRunning { get; }

    /// <summary>
    /// Why a name or queue cannot be stored, or null when it can. It never quotes the value, so control characters in
    /// it cannot reach a log line or an exception message.
    /// </summary>
    internal static string? FindIdentifierProblem(string value, int maxLength)
    {
        if (StoreText.FindProblem(value, maxLength, allowBlank: false) is { } problem)
        {
            return problem;
        }

        if (!JobMetadataRules.IsValidIdentifier(value))
        {
            return "The text starts or ends with white space.";
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return $"The text holds a control character at position {i}.";
            }
        }

        return null;
    }

    private static void RequireTraceContext(string? traceParent, string? traceState)
    {
        if (traceParent is null)
        {
            if (traceState is not null)
            {
                throw new ArgumentException("A tracestate is stored only with a traceparent.", nameof(traceState));
            }

            return;
        }

        if (TraceContextText.FindTraceStateProblem(traceState) is { } problem)
        {
            throw new ArgumentException($"The tracestate is not valid. {problem}", nameof(traceState));
        }

        if (!TraceContextText.TryParse(traceParent, traceState, out _))
        {
            throw new ArgumentException("The traceparent is not a W3C Trace Context traceparent.", nameof(traceParent));
        }
    }

    private static void RequireIdentifier(string value, int maxLength, string parameterName)
    {
        if (FindIdentifierProblem(value, maxLength) is { } problem)
        {
            throw new ArgumentException($"The {parameterName} is not valid. {problem}", parameterName);
        }
    }
}
