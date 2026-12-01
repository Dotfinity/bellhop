namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.AppendJobLogAsync"/> did with the lines it was given.</summary>
public enum JobLogAppendOutcome
{
    /// <summary>Every line given is stored, and the log is not marked truncated.</summary>
    Appended = 0,

    /// <summary>
    /// The log is marked truncated: some or all of the lines given were dropped, the writer said it dropped lines, or the
    /// log already was marked and nothing was stored.
    /// </summary>
    Truncated = 1,

    /// <summary>Nothing changed: the job is unknown, not processing, or held under another lease token.</summary>
    NotHeld = 2,
}
