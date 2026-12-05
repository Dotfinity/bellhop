using Bellhop.Hosting;
using Bellhop.PostgreSql.Schema;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>Nodes creating and upgrading the store's schema on a real PostgreSQL server, with the embedded migrations.</summary>
public sealed class SchemaMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task EmptyDatabase_NodeStarts_CreatesTheSchemaUnderBellhop_AtTheExpectedVersion_WithNothingOutsideIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 1);

        (await cluster.TryStartAsync(0)).Should().BeNull();

        cluster.StateOf(0).Should().Be(NodeState.Running);
        var schema = await cluster.Nodes[0].Store.GetSchemaAsync(Ct);
        schema.StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        schema.ExpectedVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await db.SnapshotAsync()).Should().Contain(l => l.StartsWith("relation r ", StringComparison.Ordinal), "the tables are in \"bellhop\"");
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty("every Bellhop object is in its schema");
        cluster.Nodes[0].Logged("SchemaMigrated").Should().ContainSingle()
            .Which.Message.Should().StartWith($"Bellhop migrated the store's schema from version 0 to version {EmbeddedMigrations.ExpectedVersion}");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task ConfiguredSchema_NodeStarts_CreatesEveryObjectUnderThatName_AndNoneUnderBellhop()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await MigrateAsync(reference);
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 1, schema: "orders_jobs");

        (await cluster.TryStartAsync(0)).Should().BeNull();

        cluster.StateOf(0).Should().Be(NodeState.Running);
        (await db.ObjectsOutsideAsync("orders_jobs")).Should().BeEmpty("nothing is created under \"bellhop\" or anywhere else");
        SchemaSnapshot.Diff(await db.SnapshotAsync("orders_jobs"), await reference.SnapshotAsync()).Should().BeEmpty("the schema is the same, under another name");
        (await db.SnapshotAsync()).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-46")]
    [InlineData("user")]
    [InlineData("_private")]
    [InlineData("a23456789012345678901234567890123456789012345678901234567890123")]
    public async Task UnusualButValidSchemaName_ReservedWordUnderscoreOrLongest_Migrates(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore(name);

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(EmbeddedMigrations.All.Select(m => m.Version));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await db.ObjectsOutsideAsync(name)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task EmptyDatabase_ReportsVersionZero_WithoutCreatingAnything()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore();

        var schema = await store.GetSchemaAsync(Ct);

        schema.Should().Be(new StoreSchema(0, EmbeddedMigrations.ExpectedVersion, schema.MigrationScript, minimumVersion: 19));
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty();
        (await db.SnapshotAsync()).Should().BeEmpty("reading the version creates nothing");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task DatabaseAtEachOlderVersion_NodeApplies_OnlyTheMigrationsAfterIt_AndTheSchemaMatchesOneMigratedFromEmpty()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await MigrateAsync(reference);

        for (var stored = 0; stored < EmbeddedMigrations.ExpectedVersion; stored++)
        {
            await using var db = await server.CreateDatabaseAsync();
            foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= stored))
            {
                await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
            }

            await using var cluster = await PostgresCluster.CreateAsync(db, 1);

            (await cluster.TryStartAsync(0)).Should().BeNull();

            cluster.Nodes[0].Logged("SchemaMigrated").Should().ContainSingle().Which.Message.Should()
                .StartWith($"Bellhop migrated the store's schema from version {stored} to version {EmbeddedMigrations.ExpectedVersion}");
            SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty($"a schema migrated from version {stored} is the one migrated from empty");
        }
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    public async Task EveryMigrationAppliedAgain_LeavesTheSchemaAndTheStoreStateUnchanged()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await store.SetMaintenanceAsync(true, Ct);
        var before = await db.SnapshotAsync();

        foreach (var migration in EmbeddedMigrations.All)
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        (await store.MigrateAsync(Ct)).Should().BeEmpty("the schema is at the expected version");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty();
        (await store.GetProcessingControlsAsync(Ct)).MaintenanceOn.Should().BeTrue("applying a migration again keeps what the store holds");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    public Task Property_MigratingAnyNumberOfTimes_LeavesTheSchemaAsMigratingOnce() =>
        RandomCases.ForAllAsync(5, async random =>
        {
            await using var reference = await server.CreateDatabaseAsync();
            await MigrateAsync(reference);
            await using var db = await server.CreateDatabaseAsync();
            await using var store = db.CreateStore();

            var applied = new List<int>();
            for (var i = random.Next(1, 5); i > 0; i--)
            {
                applied.AddRange((await store.MigrateAsync(Ct)).Select(m => m.Version));
            }

            applied.Should().Equal(EmbeddedMigrations.All.Select(m => m.Version), "each migration is applied once");
            SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty();
        });

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    [Trait("Req", "REQ-22")]
    public async Task MigrationInterruptedPartWay_LeavesNothingBehind_AndTheNextStartReachesTheExpectedVersion()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await MigrateAsync(reference);
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 2);
        await using var blocker = await MigrationBlocker.StartAsync(db);

        var interrupted = cluster.TryStartAsync(0);
        await db.TerminateAsync(await blocker.WaitForBlockedSessionAsync());
        var failure = await interrupted;

        failure.Should().NotBeNull("the node's connection was cut while it migrated");
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        await blocker.DisposeAsync();
        (await db.SnapshotAsync()).Should().Equal(["schema owner-is-current-user=t"], "the migration's transaction was rolled back");
        (await cluster.Nodes[1].Store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(0);

        (await cluster.TryStartAsync(1)).Should().BeNull();

        cluster.StateOf(1).Should().Be(NodeState.Running);
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty("the schema is the one a clean migration gives");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public void Migrations_AreEmbeddedInTheAssembly_AndNoMigrationFileShipsBesideIt()
    {
        var resources = typeof(PostgreSqlStoreOptions).Assembly.GetManifestResourceNames();

        resources.Where(r => r.EndsWith(".sql", StringComparison.Ordinal)).Should().HaveCount(EmbeddedMigrations.All.Count);
        Directory.GetFiles(AppContext.BaseDirectory, "*.sql", SearchOption.AllDirectories)
            .Should().BeEmpty("the nodes these tests start migrate from the assembly alone");
    }

    private static async Task MigrateAsync(TestDatabase db)
    {
        await using var store = db.CreateStore();
        await store.MigrateAsync(Ct);
    }
}
