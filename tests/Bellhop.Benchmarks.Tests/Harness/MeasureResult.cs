namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>One measure's run: what it measured, against what bound, on which machine and server, and its verdict.</summary>
public sealed record MeasureResult
{
    /// <summary>Names the measure and its variant, its requirement first; also the result files' name.</summary>
    public required string MeasureId { get; init; }

    public required string Requirement { get; init; }

    public required string Title { get; init; }

    public required string Mode { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset EndedAt { get; init; }

    /// <summary>The statistic the verdict is judged on, such as "p50 enqueue latency".</summary>
    public required string Statistic { get; init; }

    /// <summary>The statistic's value; null when nothing was measured or <see cref="NoValueReason"/> says why not.</summary>
    public required double? Value { get; init; }

    /// <summary>
    /// Why the run gives no value though it measured, such as a store clock that disagrees with this machine's; null
    /// otherwise.
    /// </summary>
    public string? NoValueReason { get; init; }

    public required string Unit { get; init; }

    public required Bound Bound { get; init; }

    /// <summary>The samples' distribution, in <see cref="DistributionUnit"/>; null when nothing was sampled.</summary>
    public required Distribution? Distribution { get; init; }

    public required string? DistributionUnit { get; init; }

    public required JobTally Jobs { get; init; }

    /// <summary>The leading samples discarded as warm-up.</summary>
    public required int WarmUp { get; init; }

    /// <summary>The samples the statistic is computed over.</summary>
    public required int Samples { get; init; }

    public required RunOptions Options { get; init; }

    /// <summary>What only this measure records, by name; values are numbers or text.</summary>
    public required IReadOnlyDictionary<string, object> Details { get; init; }

    public required MachineInfo Machine { get; init; }

    public required ServerInfo Server { get; init; }

    public Verdict Verdict => Verdicts.Judge(Jobs, Value, Bound);
}
