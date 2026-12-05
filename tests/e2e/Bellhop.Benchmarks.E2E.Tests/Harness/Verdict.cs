namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>What a measure's run says about its requirement.</summary>
public enum Verdict
{
    /// <summary>Every job ran and the statistic met its bound.</summary>
    Pass,

    /// <summary>Every job ran and the statistic missed its bound.</summary>
    Fail,

    /// <summary>Fewer jobs ran than were enqueued, so the run is no result, neither pass nor fail.</summary>
    Incomplete,
}
