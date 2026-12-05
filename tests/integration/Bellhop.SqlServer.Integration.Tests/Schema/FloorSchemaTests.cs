namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// The cleanups and dashboard reads of this release on a database migrated to version 4 alone, the oldest schema the
/// store accepts, which lacks every index of migration 5: a rolling deploy runs them there until the migration is
/// applied, so no statement may hint or name one of them. Results are checked, not plans.
/// </summary>
public sealed class FloorSchemaTests(SqlServerServer server)
{
    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-40")]
    public async Task EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAccepts()
    {
        await using var store = await SqlServerConformanceStore.CreateAtVersionAsync(server, 4);

        await FloorSchemaChecks.EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAcceptsAsync(store);
    }
}
