namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The tests that load the machine heavily, as a seed of a million jobs on a server of their own does. They run one at a
/// time, after every parallel test of the assembly, so they neither slow the timing-sensitive tests nor share the CPU
/// with them.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Measurements
{
    public const string Name = "Measurements";
}
