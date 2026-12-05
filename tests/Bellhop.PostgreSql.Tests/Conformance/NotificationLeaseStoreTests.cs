using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's notification lease and its lease-checked writes, in the tables migration 5 adds, judged by the
/// database's clock: it runs the conformance suite's <see cref="NotificationConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NotificationLeaseStoreTests(PostgresServer server) : NotificationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
