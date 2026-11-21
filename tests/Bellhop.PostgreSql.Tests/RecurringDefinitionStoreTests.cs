namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps a recurring job's validity window and its configuration origin with its definition, in
/// the columns migration 4 adds. The checks are the in-memory store's, see <see cref="RecurringDefinitionStoreChecks"/>.
/// </summary>
public sealed class RecurringDefinitionStoreTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "TECH-31")]
    public async Task TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryRead()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await RecurringDefinitionStoreChecks.TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryReadAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public async Task TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await RecurringDefinitionStoreChecks.TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsItAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public async Task ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStored()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await RecurringDefinitionStoreChecks.ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStoredAsync(store);
    }
}
