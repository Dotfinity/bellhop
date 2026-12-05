namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The record of a measure that threw before it had a result: a probe that timed out, a node that would not stop, a
/// cancelled run. It is always incomplete, so a run that ended this way can never pass for a result.
/// </summary>
public sealed record AbortedMeasure
{
    public required string MeasureId { get; init; }

    public required string Requirement { get; init; }

    public required string Title { get; init; }

    public required string Mode { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset EndedAt { get; init; }

    /// <summary>The exception that ended the run, its type and message and those of its inner exceptions.</summary>
    public required string Error { get; init; }

    public required MachineInfo Machine { get; init; }

    /// <summary>The server, or null when the run threw before it reached one.</summary>
    public required ServerInfo? Server { get; init; }

    public Verdict Verdict { get; } = Verdict.Incomplete;

    /// <summary>
    /// The exception's type and message, then each inner exception's, outermost first; no stack trace, which says
    /// nothing a reader of the result needs and is in the test output anyway.
    /// </summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            parts.Add($"{current.GetType().Name}: {current.Message}");
        }

        return string.Join(" Inner: ", parts);
    }
}
