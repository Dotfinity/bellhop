using Bellhop.Jobs;
using Bellhop.Sqlite.Schema;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// Migration 2, the table of dashboard API keys, applied to a file at version 1 by a node and by the script, its
/// check of the version before it, and the uniqueness its constraints hold without the store's write gate.
/// </summary>
public sealed class ApiKeyMigrationTests
{
    private const string _hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task FromVersionOne_AppliesMigrationTwoAndThoseAfter_KeepsTheJobsStoredBefore_AndGivesTheSchemaOfANewFile()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore().MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync("PRAGMA journal_mode = WAL");
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("bellhop"));
        var store = db.CreateStore();
        var before = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(2, 3, 4, 5);
        applied[0].Should().Be(new SchemaMigration(2, "adds the table of dashboard API keys"));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(before, Ct))!.State.Should().Be(JobState.Enqueued, "the migration only adds a table");
        (await SchemaAsync(db)).Should().Equal(await SchemaAsync(reference), "a file migrated from version 1 has the schema of one migrated from 0");
        (await store.AllApiKeysAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-127")]
    public async Task ScriptFromVersionOne_AppliedToAFileAtVersionOne_GivesTheSchemaMigrateAsyncGives()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore(o => o.TablePrefix = "orders_jobs").MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("orders_jobs"));

        await db.ExecuteAsync(BellhopSchema.GetScript(1, "orders_jobs"));

        (await db.SnapshotAsync("orders_jobs")).Should().Equal(await reference.SnapshotAsync("orders_jobs"))
            .And.Contain($"state version={EmbeddedMigrations.ExpectedVersion} maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-47")]
    public async Task MigrationTwo_OnTablesStillAtVersionZero_FailsOnItsCheckNamingTheVersions_AndChangesNothing()
    {
        await using var db = SqliteTestDatabase.Create();

        // Migration 1's tables without its stamp: a script started from the wrong version.
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Template.Replace("{prefix}", "bellhop", StringComparison.Ordinal));
        var before = await db.SnapshotAsync();

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(EmbeddedMigrations.All[1].Render("bellhop")))
            .Should().ThrowAsync<SqliteException>();

        refused.Which.Message.Should().Contain("CHECK constraint failed")
            .And.Contain("migration 2 applies only to version 1 or later: apply the migrations before it first");
        (await db.SnapshotAsync()).Should().Equal(before, "the check runs before the migration's first statement")
            .And.Contain("state version=0 maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task MigrationTwo_OnAFileWithNoBellhopTables_Fails_AndCreatesNothing()
    {
        await using var db = SqliteTestDatabase.Create();

        await FluentActions.Awaiting(() => db.ExecuteAsync(EmbeddedMigrations.All[1].Render("bellhop")))
            .Should().ThrowAsync<SqliteException>().WithMessage("*no such table: bellhop_store_state*");

        (await db.SnapshotAsync()).Should().BeEmpty();
    }

    // Direct inserts, outside the store and its write gate: the constraints alone hold each name and hash once.
    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-337")]
    public async Task TheKeysTable_HoldsANameAndAHashOncePerNamespace_ComparedByteForByte()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        await InsertAsync(db, "default", "deploy", _hash);

        await FluentActions.Awaiting(() => InsertAsync(db, "default", "deploy", _hash.Replace('0', '1')))
            .Should().ThrowAsync<SqliteException>().WithMessage("*UNIQUE constraint failed*name*");
        await FluentActions.Awaiting(() => InsertAsync(db, "default", "other", _hash))
            .Should().ThrowAsync<SqliteException>().WithMessage("*UNIQUE constraint failed*key_hash*");
        await InsertAsync(db, "default", "Deploy", _hash.ToUpperInvariant());
        await InsertAsync(db, "orders", "deploy", _hash);

        (await db.ReadAsync("SELECT namespace || ' ' || name FROM \"bellhop_api_keys\" ORDER BY namespace, name"))
            .Should().Equal("default Deploy", "default deploy", "orders deploy");
    }

    // The snapshot without the counters, which the job stored before the migration moved.
    private static async Task<IReadOnlyList<string>> SchemaAsync(SqliteTestDatabase db) =>
        [.. (await db.SnapshotAsync()).Where(l => !l.StartsWith("counter ", StringComparison.Ordinal))];

    private static Task InsertAsync(SqliteTestDatabase db, string namespaceName, string name, string hash) => db.ExecuteAsync(
        $"""
        INSERT INTO "bellhop_api_keys" (namespace, name, scope, key_hash, created_by, dashboard, created_at, expires_at, state)
        VALUES ('{namespaceName}', '{name}', {(int)ApiKeyScope.View}, '{hash}', 'ops', '/jobs', 0, NULL, {(int)ApiKeyState.Active})
        """);
}
