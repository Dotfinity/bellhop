namespace Bellhop.Storage;

/// <summary>Lines for <see cref="IJobStore.AppendJobLogAsync"/> to add to a job's captured log.</summary>
public sealed class JobLogAppend
{
    /// <summary>Gets the lines, in the order they were written; possibly none.</summary>
    public required IReadOnlyList<JobLogLine> Lines { get; init; }

    /// <summary>Gets whether the writer itself dropped lines written after these ones, so the log is to be marked truncated.</summary>
    public bool Truncated { get; init; }

    /// <summary>Gets the most bytes, counted by <see cref="JobLogLine.Size"/>, that the job's whole log may hold; at least 1.</summary>
    public required long Limit { get; init; }

    /// <exception cref="ArgumentNullException"><paramref name="append"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The limit is less than 1.</exception>
    /// <exception cref="ArgumentException">The lines are null, or one is null or not a line every store can keep.</exception>
    internal static void Validate(JobLogAppend append, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(append, parameterName);
        if (append.Limit < 1)
        {
            throw new ArgumentOutOfRangeException(parameterName, append.Limit, "A job's log limit is at least 1 byte.");
        }

        if (append.Lines is null)
        {
            throw new ArgumentException("The lines are null.", parameterName);
        }

        for (var i = 0; i < append.Lines.Count; i++)
        {
            var problem = append.Lines[i] is { } line ? line.FindProblem() : "The line is null.";
            if (problem is not null)
            {
                throw new ArgumentException($"Line {i} is not valid, so no line was stored. {problem}", parameterName);
            }
        }
    }
}
