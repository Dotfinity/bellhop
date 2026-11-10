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
    /// <summary>Creates the request.</summary>
    /// <param name="name">The job's stable name.</param>
    /// <param name="payload">The serialized job, a JSON document.</param>
    /// <param name="queue">The queue it goes to.</param>
    /// <param name="priority">Its priority within the queue.</param>
    /// <param name="scheduledAt">The time it should run at, or null.</param>
    /// <param name="delay">How long after the store's current time it should run, or null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="payload"/> or <paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name or queue is blank or padded, the payload is empty, or both <paramref name="scheduledAt"/> and
    /// <paramref name="delay"/> are given.
    /// </exception>
    public NewJob(string name, string payload, string queue, int priority = 0, DateTimeOffset? scheduledAt = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(queue);
        RequireIdentifier(name, nameof(name));
        RequireIdentifier(queue, nameof(queue));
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

    private static void RequireIdentifier(string value, string parameterName)
    {
        if (!JobMetadataRules.IsValidIdentifier(value))
        {
            throw new ArgumentException(
                $"{JobMetadataRules.Quote(value)} is not valid: it must not be blank or start or end with whitespace.", parameterName);
        }
    }
}
