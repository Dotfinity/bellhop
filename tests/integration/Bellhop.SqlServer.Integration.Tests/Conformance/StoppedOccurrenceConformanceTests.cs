using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store skips a recurring job's waiting occurrences in the write that pauses, orphans or removes it,
/// and in no other: it runs the conformance suite's <see cref="StoppedOccurrenceConformance"/>, each test on a database
/// of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class StoppedOccurrenceConformanceTests(SqlServerServer server) : StoppedOccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
