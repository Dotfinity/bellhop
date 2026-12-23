using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Sqlite.Schema;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// Migration 3, the table of node metrics samples, applied to a file at version 2 by a node and by the script, its check
/// of the version before it, and the one sample per node and time its primary key holds without the store's write gate.
/// </summary>
public sealed class NodeSampleMigrationTests
{
    private static readonly DateTimeOffset _takenAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task FromVersionTwo_AppliesMigrationThreeAndThoseAfter_KeepsTheJobsStoredBefore_AndGivesTheSchemaOfANewFile()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore().MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync("PRAGMA journal_mode = WAL");
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("bellhop") + EmbeddedMigrations.All[1].Render("bellhop"));
        var store = db.CreateStore();
        var before = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(3, 4, 5);
        applied[0].Should().Be(new SchemaMigration(3, "adds the table of node metrics samples"));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(before, Ct))!.State.Should().Be(JobState.Enqueued, "the migration only adds a table");
        (await SchemaAsync(db)).Should().Equal(await SchemaAsync(reference), "a file migrated from version 2 has the schema of one migrated from 0");
        (await store.AllNodeSamplesAsync(_takenAt.AddDays(-1), Ct)).Should().BeEmpty();
        await store.WriteNodeSampleAsync(Sample("node-1"), Ct);
        (await store.AllNodeSamplesAsync(_takenAt, Ct)).Should().ContainSingle().Which.Node.Should().Be("node-1");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-127")]
    public async Task ScriptFromVersionTwo_AppliedToAFileAtVersionTwo_GivesTheSchemaMigrateAsyncGives()
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore(o => o.TablePrefix = "orders_jobs").MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("orders_jobs") + EmbeddedMigrations.All[1].Render("orders_jobs"));

        await db.ExecuteAsync(BellhopSchema.GetScript(2, "orders_jobs"));

        (await db.SnapshotAsync("orders_jobs")).Should().Equal(await reference.SnapshotAsync("orders_jobs"))
            .And.Contain($"state version={EmbeddedMigrations.ExpectedVersion} maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task MigrationThree_OnTablesStillAtVersionOne_FailsOnItsCheckNamingTheVersions_AndChangesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync(EmbeddedMigrations.All[0].Render("bellhop"));
        var before = await db.SnapshotAsync();

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(EmbeddedMigrations.All[2].Render("bellhop")))
            .Should().ThrowAsync<SqliteException>();

        refused.Which.Message.Should().Contain("CHECK constraint failed")
            .And.Contain("migration 3 applies only to version 2 or later: apply the migrations before it first");
        (await db.SnapshotAsync()).Should().Equal(before, "the check runs before the migration's first statement")
            .And.Contain("state version=1 maintenance=0");
    }

    // Direct inserts, outside the store and its write gate: the primary key alone holds a node and time once.
    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-314")]
    public async Task TheSamplesTable_HoldsANodeAndTimeOncePerNamespace_ComparedByteForByte()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        await InsertAsync(db, "default", "node-1", 100);

        await FluentActions.Awaiting(() => InsertAsync(db, "default", "node-1", 100))
            .Should().ThrowAsync<SqliteException>().WithMessage("*UNIQUE constraint failed*node_samples*");
        await InsertAsync(db, "default", "Node-1", 100);
        await InsertAsync(db, "default", "node-1", 101);
        await InsertAsync(db, "orders", "node-1", 100);

        (await db.ReadAsync("SELECT namespace || ' ' || node || ' ' || taken_at FROM \"bellhop_node_samples\" ORDER BY namespace, node, taken_at"))
            .Should().Equal("default Node-1 100", "default node-1 100", "default node-1 101", "orders node-1 100");
    }

    private static NodeSample Sample(string node) => new()
    {
        Node = node,
        TakenAt = _takenAt,
        Cpu = 0.5,
        WorkingSet = 100_000_000,
        GcHeap = 20_000_000,
        ThreadPoolQueue = 0,
        InFlight = 2,
        Concurrency = 4,
        WorkerUtilisation = 0.5,
    };

    // The snapshot without the counters, which the job stored before the migration moved.
    private static async Task<IReadOnlyList<string>> SchemaAsync(SqliteTestDatabase db) =>
        [.. (await db.SnapshotAsync()).Where(l => !l.StartsWith("counter ", StringComparison.Ordinal))];

    private static Task InsertAsync(SqliteTestDatabase db, string namespaceName, string node, long takenAt) => db.ExecuteAsync(
        $"""
        INSERT INTO "bellhop_node_samples" (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation)
        VALUES ('{namespaceName}', '{node}', {takenAt}, 0.5, 1, 1, 0, 0, NULL, NULL)
        """);
}
