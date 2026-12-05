using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store records dashboard launches, each under an id above every earlier one of its namespace, and keeps
/// the newest a record asks for however many nodes record at once: it runs the conformance suite's
/// <see cref="LaunchConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class LaunchConformanceTests(SqlServerServer server) : LaunchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
