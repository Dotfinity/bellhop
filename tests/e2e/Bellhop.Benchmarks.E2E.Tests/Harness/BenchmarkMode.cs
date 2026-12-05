namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>How much the measures run, from <c>BELLHOP_BENCHMARK</c>.</summary>
public enum BenchmarkMode
{
    /// <summary>Unset: every measure skips, so a plain test run never needs the servers.</summary>
    Off,

    /// <summary>A few seconds per measure with a handful of samples, to prove the harness works; not a result.</summary>
#pragma warning disable CA1720 // Named after its value in BELLHOP_BENCHMARK, short.
    Short,
#pragma warning restore CA1720

    /// <summary>The real measurement.</summary>
    Full,
}
