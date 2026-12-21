using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store decides each occurrence of a recurring job against the earlier ones of its name, and starts the
/// waiting ones in turn: it runs the conformance suite's <see cref="OccurrenceConformance"/>, each test on a database
/// of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class OccurrenceConformanceTests(SqlServerServer server) : OccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
