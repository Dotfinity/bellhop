namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>
/// The measures. They run one at a time, after every parallel test of the assembly, so no measure shares the machine
/// or the servers with another measure or test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Measurements
{
    public const string Name = "Measurements";
}
