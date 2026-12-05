using Bellhop.Jobs;
using Bellhop.Sqlite.Schema;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// Migration 4, the table of dashboard launches, applied to a file at version 3 by a node and by the script, and its check
/// of the version before it.
/// </summary>
public sealed class LaunchMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task FromVersionThree_AppliesOnlyMigrationFour_KeepsTheJobsStoredBefore_AndGivesTheSchemaOfANewFile()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore().MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync("PRAGMA journal_mode = WAL");
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("bellhop") + EmbeddedMigrations.All[1].Render("bellhop") + EmbeddedMigrations.All[2].Render("bellhop"));
        var store = db.CreateStore();
        var before = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(4, 5);
        applied[0].Should().Be(new SchemaMigration(4, "adds the table of dashboard launches"));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(before, Ct))!.State.Should().Be(JobState.Enqueued, "the migration only adds a table");
        (await SchemaAsync(db)).Should().Equal(await SchemaAsync(reference), "a file migrated from version 3 has the schema of one migrated from 0");
        (await store.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
        var launch = new NewLaunch { Kind = LaunchKind.RunNow, JobName = "PlainJob", JobId = before, LaunchedBy = "operator", LaunchedAt = DateTimeOffset.UnixEpoch };
        var id = await store.RecordLaunchAsync(launch, keep: 10, Ct);
        (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle().Which.Id.Should().Be(id, "a launch naming the job stored before is recorded at once");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-127")]
    public async Task ScriptFromVersionThree_AppliedToAFileAtVersionThree_GivesTheSchemaMigrateAsyncGives()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore(o => o.TablePrefix = "orders_jobs").MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync(
            EmbeddedMigrations.All[0].Render("orders_jobs") + EmbeddedMigrations.All[1].Render("orders_jobs") + EmbeddedMigrations.All[2].Render("orders_jobs"));

        await db.ExecuteAsync(BellhopSchema.GetScript("sqlite", 3, "orders_jobs"));

        (await db.SnapshotAsync("orders_jobs")).Should().Equal(await reference.SnapshotAsync("orders_jobs"))
            .And.Contain($"state version={EmbeddedMigrations.ExpectedVersion} maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-47")]
    public async Task MigrationFour_OnTablesStillAtVersionTwo_FailsOnItsCheckNamingTheVersions_AndChangesNothing()
    {
        await using var db = SqliteTestDatabase.Create();

        // Version 2 without migration 3: a script started from the wrong version.
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("bellhop") + EmbeddedMigrations.All[1].Render("bellhop"));
        var before = await db.SnapshotAsync();

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(EmbeddedMigrations.All[3].Render("bellhop")))
            .Should().ThrowAsync<SqliteException>();

        refused.Which.Message.Should().Contain("CHECK constraint failed")
            .And.Contain("migration 4 applies only to version 3 or later: apply the migrations before it first");
        (await db.SnapshotAsync()).Should().Equal(before, "the check runs before the migration's first statement")
            .And.Contain("state version=2 maintenance=0");
    }

    // The snapshot without the counters, which the job stored before the migration moved.
    private static async Task<IReadOnlyList<string>> SchemaAsync(SqliteTestDatabase db) =>
        [.. (await db.SnapshotAsync()).Where(l => !l.StartsWith("counter ", StringComparison.Ordinal))];
}
