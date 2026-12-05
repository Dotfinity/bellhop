using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The store creating its tables in a SQLite file with the embedded migrations, from a file with no Bellhop tables
/// (version 0). <see cref="ApiKeyMigrationTests"/> covers migration 2 from version 1,
/// <see cref="NodeSampleMigrationTests"/> migration 3 from version 2, and <see cref="LaunchMigrationTests"/> migration 4
/// from version 3.
/// </summary>
public sealed class SchemaMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task NewFile_ReportsVersionZero_NamingTheScriptCall_WithoutCreatingAnyTable()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(o => o.TablePrefix = "orders_jobs");

        var schema = await store.GetSchemaAsync(Ct);

        schema.Should().Be(new StoreSchema(
            0,
            5,
            "BellhopSchema.GetScript(\"sqlite\", fromVersion: 0, tablePrefix: \"orders_jobs\") in the Bellhop.Sqlite package",
            minimumVersion: 4));
        (await db.SnapshotAsync()).Should().BeEmpty("reading the version creates nothing");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task FromVersionZero_NewFile_AppliesEveryMigrationInOrder_AndTheSchemaReadsTheLatestVersion()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
        applied.Should().OnlyContain(m => !string.IsNullOrWhiteSpace(m.Description));
        var schema = await store.GetSchemaAsync(Ct);
        (schema.StoredVersion, schema.ExpectedVersion, schema.MinimumVersion).Should().Be((5, 5, 4));
        schema.MigrationScript.Should().Contain("fromVersion: 5, tablePrefix: \"bellhop\"");
        (await db.SnapshotAsync()).Should().Contain("state version=5 maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task DefaultPrefix_EveryTableAndIndexNameStartsWithBellhop()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();

        await store.MigrateAsync(Ct);

        var names = await db.ObjectNamesAsync();
        names.Should().OnlyContain(n => n.StartsWith("bellhop_", StringComparison.Ordinal));
        names.Should().Contain(
            [
                "bellhop_store_state", "bellhop_counters", "bellhop_jobs", "bellhop_job_transitions", "bellhop_job_index",
                "bellhop_job_log_lines", "bellhop_batches", "bellhop_queues", "bellhop_throttles", "bellhop_nodes",
                "bellhop_recurring_jobs", "bellhop_recurring_occurrences", "bellhop_notification_lease",
                "bellhop_notification_deliveries", "bellhop_jobs_unique_key", "bellhop_api_keys", "bellhop_node_samples",
                "bellhop_launches", "bellhop_launches_namespace",
            ]);
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task CustomPrefix_CreatesTheSameSchemaUnderThatPrefix_AndNothingUnderBellhop()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore().MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();

        await db.CreateStore(o => o.TablePrefix = "orders_jobs").MigrateAsync(Ct);

        (await db.ObjectNamesAsync()).Should().OnlyContain(n => n.StartsWith("orders_jobs_", StringComparison.Ordinal));
        (await db.SnapshotAsync("orders_jobs")).Select(l => l.Replace("orders_jobs_", "bellhop_", StringComparison.Ordinal))
            .Should().Equal(await reference.SnapshotAsync(), "the schema is the same, under another prefix");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task TwoPrefixesInOneFile_EachMigratesItsOwnTables_AndLeavesTheOthersAlone()
    {
        await using var db = SqliteTestDatabase.Create();
        var first = db.CreateStore();
        await first.MigrateAsync(Ct);
        var before = await db.SnapshotAsync();

        var applied = await db.CreateStore(o => o.TablePrefix = "orders").MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal([1, 2, 3, 4, 5], "the version is read from the prefix's own tables");
        (await db.SnapshotAsync()).Where(l => !l.Contains(" orders_", StringComparison.Ordinal))
            .Should().Equal(before, "the bellhop tables are untouched");
        (await first.GetSchemaAsync(Ct)).StoredVersion.Should().Be(5);
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task MigratedFile_MigratingAgain_AppliesNothing_AndLeavesTheSchemaUnchanged()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var once = await db.SnapshotAsync();

        var again = await store.MigrateAsync(Ct);
        var fromAnotherStore = await db.CreateStore().MigrateAsync(Ct);

        again.Should().BeEmpty();
        fromAnotherStore.Should().BeEmpty();
        (await db.SnapshotAsync()).Should().Equal(once);
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task Migrating_TurnsOnWriteAheadLogging_WhichStaysSetInTheFile()
    {
        await using var db = SqliteTestDatabase.Create();

        await db.CreateStore().MigrateAsync(Ct);

        (await db.ReadAsync("PRAGMA journal_mode")).Should().Equal("wal");
    }

    // SQLite keeps a file opened without locking (a file: URI with nolock=1) out of write-ahead logging, which needs its
    // locks: asked for it, SQLite answers with the journal mode that stays in force, without an error.
    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-42")]
    public async Task WriteAheadLoggingRefusedBySqlite_Migrating_ThrowsInvalidOperationException_NamingTheMode_AndAppliesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        var path = db.FilePath.Replace('\\', '/');
        var store = db.CreateStore(connectionString: $"Data Source=file:{path}?nolock=1");

        var refused = await FluentActions.Awaiting(() => store.MigrateAsync(Ct)).Should().ThrowExactlyAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain("journal mode stayed \"delete\"").And.Contain("Nothing was migrated")
            .And.NotContain(path).And.NotContain(Path.GetFileName(db.Directory), "the message names no part of the connection string");
        (await db.SnapshotAsync()).Should().BeEmpty("no migration was applied");
        (await db.ReadAsync("PRAGMA journal_mode")).Should().Equal("delete");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task MigrationWithACancelledToken_Throws_AndCreatesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => db.CreateStore().MigrateAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        File.Exists(db.FilePath).Should().BeFalse();
    }
}
