namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// The tests that load the machine heavily, such as a seed of a million jobs. They run one at a time, after every
/// parallel test of the assembly, so they neither slow timing-sensitive tests nor measure a machine busy with others.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Measurements
{
    public const string Name = "Measurements";
}
