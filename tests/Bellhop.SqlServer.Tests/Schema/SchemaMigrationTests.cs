using Bellhop.Hosting;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// Nodes creating the store's schema on a real SQL Server, with the embedded migrations, from a database with no Bellhop
/// schema (version 0). <see cref="ApiKeyMigrationTests"/> covers migration 2 from version 1,
/// <see cref="NodeSampleMigrationTests"/> migration 3 from version 2, and <see cref="LaunchMigrationTests"/> migration 4
/// from version 3.
/// </summary>
public sealed class SchemaMigrationTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Expected => EmbeddedMigrations.ExpectedVersion;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "REQ-22")]
    public async Task EmptyDatabase_NodeStarts_CreatesTheSchemaUnderBellhop_AtTheExpectedVersion_WithNothingOutsideIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 1);

        (await cluster.TryStartAsync(0)).Should().BeNull();

        cluster.StateOf(0).Should().Be(NodeState.Running);
        var schema = await cluster.Nodes[0].Store.GetSchemaAsync(Ct);
        (schema.StoredVersion, schema.ExpectedVersion).Should().Be((Expected, Expected));
        var snapshot = await db.SnapshotAsync();
        snapshot.Should().Contain(l => l.StartsWith("object USER_TABLE .jobs", StringComparison.Ordinal), "the tables are in \"bellhop\"")
            .And.Contain(l => l.StartsWith("column jobs.id #1 bigint", StringComparison.Ordinal) && l.Contains("identity=1", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("index jobs.jobs_unique_key NONCLUSTERED unique=1", StringComparison.Ordinal) && l.Contains("keys=unique_key,namespace", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("sequence lease_tokens bigint", StringComparison.Ordinal))
            .And.Contain($"state version={Expected} maintenance=0");
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty("every Bellhop object is in its schema");
        cluster.Nodes[0].Logged("SchemaMigrated").Should().ContainSingle()
            .Which.Message.Should().StartWith($"Bellhop migrated the store's schema from version 0 to version {Expected}");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task ConfiguredSchema_NodeStarts_CreatesEveryObjectUnderThatName_AndNoneUnderBellhop()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await MigrateAsync(reference);
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 1, schema: "orders_jobs");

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
    [InlineData("a2345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678")]
    public async Task UnusualButValidSchemaName_ReservedWordUnderscoreOrLongest_Migrates(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore(name);

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(EmbeddedMigrations.All.Select(m => m.Version));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(Expected);
        (await db.ObjectsOutsideAsync(name)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task EmptyDatabase_ReportsVersionZero_WithoutCreatingAnything()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore();

        var schema = await store.GetSchemaAsync(Ct);

        schema.Should().Be(new StoreSchema(0, Expected, schema.MigrationScript, minimumVersion: 4));
        schema.MigrationScript.Should().Be("BellhopSchema.GetScript(\"sqlserver\", fromVersion: 0, schema: \"bellhop\") in the Bellhop.SqlServer package");
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty();
        (await db.SnapshotAsync()).Should().BeEmpty("reading the version creates nothing");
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
            await db.ExecuteAsync($"BEGIN TRANSACTION;\n{migration.Render("bellhop")}\nCOMMIT TRANSACTION;");
        }

        (await store.MigrateAsync(Ct)).Should().BeEmpty("the schema is at the expected version");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty();
        before.Should().Contain($"state version={Expected} maintenance=1");
        (await store.GetProcessingControlsAsync(Ct)).MaintenanceOn.Should().BeTrue("applying a migration again keeps what the store holds");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    public Task Property_MigratingAnyNumberOfTimes_LeavesTheSchemaAsMigratingOnce() =>
        RandomCases.ForAllAsync(3, async random =>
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
        await using var cluster = await SqlServerCluster.CreateAsync(db, 2);
        await using var blocker = await MigrationBlocker.StartAsync(db);

        var interrupted = cluster.TryStartAsync(0);
        await db.KillAsync(await blocker.WaitForBlockedSessionAsync());
        var failure = await interrupted;

        failure.Should().NotBeNull("the node's connection was cut while it migrated");
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        await blocker.DisposeAsync();
        (await db.SnapshotAsync()).Should().Equal(["schema owner-is-current-user=1"], "the migration's transaction was rolled back");
        (await cluster.Nodes[1].Store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(0);

        (await cluster.TryStartAsync(1)).Should().BeNull();

        cluster.StateOf(1).Should().Be(NodeState.Running);
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty("the schema is the one a clean migration gives");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task StoredVersionNewerThanExpected_IsReported_MigratingAppliesNothing_AndANodeRefusesToStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateAsync(db);
        await db.ExecuteAsync($"UPDATE bellhop.store_state SET schema_version = {Expected + 1}");
        await using var store = db.CreateStore();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 1);
        var before = await db.SnapshotAsync();

        var schema = await store.GetSchemaAsync(Ct);
        var applied = await store.MigrateAsync(Ct);
        var failure = await cluster.TryStartAsync(0);

        (schema.StoredVersion, schema.ExpectedVersion).Should().Be((Expected + 1, Expected));
        applied.Should().BeEmpty("no migration is after the stored version");
        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .StartWith($"The store's schema is version {Expected + 1}, newer than version {Expected}");
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        cluster.Nodes[0].Store.MigrateCalls.Should().Be(0);
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("nothing was changed");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public void Migrations_AreEmbeddedInTheAssembly_AndNoMigrationFileShipsBesideIt()
    {
        var resources = typeof(SqlServerStoreOptions).Assembly.GetManifestResourceNames();

        resources.Where(r => r.EndsWith(".sql", StringComparison.Ordinal)).Should().HaveCount(EmbeddedMigrations.All.Count);
        Directory.GetFiles(AppContext.BaseDirectory, "*.sql", SearchOption.AllDirectories)
            .Should().BeEmpty("the nodes these tests start migrate from the assembly alone");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-46")]
    public void Migrations_AreNumberedFromOneWithoutGaps_AndTheLastIsTheExpectedVersion()
    {
        EmbeddedMigrations.All.Select(m => m.Version).Should().Equal(Enumerable.Range(1, EmbeddedMigrations.All.Count));
        EmbeddedMigrations.ExpectedVersion.Should().Be(EmbeddedMigrations.All.Count);
        EmbeddedMigrations.All.Should().OnlyContain(m => !string.IsNullOrWhiteSpace(m.Description) && m.Template.Contains("{schema}", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-46")]
    public void EveryMigrationFile_IsEmbedded_AsTheMigrationOfItsNumber()
    {
        var directory = Path.Combine(RepositoryRoot(), "src", "Bellhop.SqlServer", "Migrations");
        var files = Directory.GetFiles(directory, "*.sql").Order(StringComparer.Ordinal).ToList();

        files.Select(f => int.Parse(Path.GetFileName(f)[..4], System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(EmbeddedMigrations.All.Select(m => m.Version), "each file is a migration, numbered by its name");
        files.Select(f => File.ReadAllText(f).ReplaceLineEndings("\n"))
            .Should().Equal(EmbeddedMigrations.All.Select(m => m.Template), "the node runs the file as it is in the repository");
    }

    private static async Task MigrateAsync(TestDatabase db)
    {
        await using var store = db.CreateStore();
        await store.MigrateAsync(Ct);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root, which holds Bellhop.slnx, was not found above the test's directory.");
    }
}
