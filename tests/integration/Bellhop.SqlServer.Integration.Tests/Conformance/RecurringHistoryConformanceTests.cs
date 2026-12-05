using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store reads a recurring job's latest occurrences, newest first, with their jobs' state and latest
/// attempt: it runs the conformance suite's <see cref="RecurringHistoryConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class RecurringHistoryConformanceTests(SqlServerServer server) : RecurringHistoryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
