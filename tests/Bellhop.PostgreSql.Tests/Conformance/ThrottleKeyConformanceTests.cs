using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store reads the throttle keys with their settings, holders and waiting jobs: it runs the conformance suite's <see cref="ThrottleKeyConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ThrottleKeyConformanceTests(PostgresServer server) : ThrottleKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
