namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// The cleanups and dashboard reads of this release on a database migrated to version 19 alone, the oldest schema the
/// store accepts, which lacks every index of migration 20: a rolling deploy runs them there until the migration is
/// applied. Results are checked, not plans.
/// </summary>
public sealed class FloorSchemaTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-37")]
    public async Task EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAccepts()
    {
        await using var store = await PostgresConformanceStore.CreateAtVersionAsync(server, 19);

        await FloorSchemaChecks.EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAcceptsAsync(store);
    }
}
