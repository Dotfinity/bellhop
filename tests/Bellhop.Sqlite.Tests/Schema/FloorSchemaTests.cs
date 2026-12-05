namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The cleanups and dashboard reads of this release on a file migrated to version 4 alone, the oldest schema the store
/// accepts, which lacks every index of migration 5: a node of this release runs them there until the migration is
/// applied, so no statement may name one of them with INDEXED BY. Results are checked, not plans.
/// </summary>
public sealed class FloorSchemaTests
{
    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-42")]
    public async Task EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAccepts()
    {
        await using var store = await SqliteConformanceStore.CreateAtVersionAsync(4);

        await FloorSchemaChecks.EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAcceptsAsync(store);
    }
}
