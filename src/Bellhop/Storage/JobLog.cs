namespace Bellhop.Storage;

/// <summary>A job's captured log as it was when it was read, from every attempt of the job.</summary>
public sealed class JobLog
{
    /// <summary>Gets the stored lines in the order they were written: always an unbroken run from the first written.</summary>
    public required IReadOnlyList<JobLogLine> Lines { get; init; }

    /// <summary>
    /// Gets whether the log is marked truncated: lines written after the last stored one were dropped, because the log
    /// reached its limit or its writer dropped them, and no later line is stored.
    /// </summary>
    public required bool Truncated { get; init; }

    /// <summary>Gets the sum of the stored lines' <see cref="JobLogLine.Size"/>.</summary>
    public required long Size { get; init; }
}
