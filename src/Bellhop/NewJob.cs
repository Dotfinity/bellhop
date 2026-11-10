namespace Bellhop;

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

    /// <summary>The longest tracestate, in characters, that W3C Trace Context allows and every store must keep.</summary>
    public const int MaxTraceStateLength = TraceContextText.MaxTraceStateLength;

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
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="payload"/> or <paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name or queue is blank, padded, longer than <see cref="MaxNameLength"/> or <see cref="MaxQueueLength"/>, or
    /// holds a control character or an unpaired surrogate; the payload is empty; both <paramref name="scheduledAt"/>
    /// and <paramref name="delay"/> are given; <paramref name="traceParent"/> is not a W3C traceparent; or
    /// <paramref name="traceState"/> is given without it, is longer than <see cref="MaxTraceStateLength"/> or holds a
    /// character outside printable ASCII.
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
        string? traceState = null)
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

        Name = name;
        Payload = payload;
        Queue = queue;
        Priority = priority;
        ScheduledAt = scheduledAt?.ToUniversalTime();
        Delay = delay;
        ParentId = parentId;
        TraceParent = traceParent;
        TraceState = traceState;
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
