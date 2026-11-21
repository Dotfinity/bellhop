namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The CPU and memory measurements, and the tests that load the server heavily. They run one at a time, after every
/// parallel test of the assembly, so they neither load the server while timing-sensitive tests run nor measure a server
/// busy with other tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Measurements
{
    public const string Name = "Measurements";
}
