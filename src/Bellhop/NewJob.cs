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

    /// <summary>Creates the request.</summary>
    /// <param name="name">The job's stable name.</param>
    /// <param name="payload">The serialized job, a JSON document.</param>
    /// <param name="queue">The queue it goes to.</param>
    /// <param name="priority">Its priority within the queue.</param>
    /// <param name="scheduledAt">The time it should run at, or null.</param>
    /// <param name="delay">How long after the store's current time it should run, or null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="payload"/> or <paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name or queue is blank, padded, longer than <see cref="MaxNameLength"/> or <see cref="MaxQueueLength"/>, or
    /// holds a control character or an unpaired surrogate; the payload is empty; or both <paramref name="scheduledAt"/>
    /// and <paramref name="delay"/> are given.
    /// </exception>
    public NewJob(string name, string payload, string queue, int priority = 0, DateTimeOffset? scheduledAt = null, TimeSpan? delay = null)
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

        Name = name;
        Payload = payload;
        Queue = queue;
        Priority = priority;
        ScheduledAt = scheduledAt?.ToUniversalTime();
        Delay = delay;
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

    private static void RequireIdentifier(string value, int maxLength, string parameterName)
    {
        if (FindIdentifierProblem(value, maxLength) is { } problem)
        {
            throw new ArgumentException($"The {parameterName} is not valid. {problem}", parameterName);
        }
    }
}
