using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 17, with a job its nodes wrote, migrated to the node samples of
/// version 18: the table is added empty, the old job reads as it was, samples are written, read and removed per namespace
/// at once, and migrating again changes nothing.
/// </summary>
public sealed class NodeSampleMigrationTests(PostgresServer server)
{
    private static readonly DateTimeOffset _takenAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-314")]
    public async Task ADatabaseAtVersionSeventeen_MigratesToEighteen_WithNoSamples_ItsJobReadsAsItWas_SamplesWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, 17);
        var old = Id(await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default"));
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(17);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.AllNodeSamplesAsync(_takenAt.AddDays(-1), Ct)).Should().BeEmpty("the samples' table is added empty");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        var migration = EmbeddedMigrations.All.Single(m => m.Version == 18);
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 18 applied again leaves the schema unchanged");

        await store.WriteNodeSampleAsync(Sample("node-1"), Ct);
        await store.ForNamespace("billing").WriteNodeSampleAsync(Sample("node-1"), Ct);
        (await store.AllNodeSamplesAsync(_takenAt, Ct)).Should().ContainSingle().Which.Node.Should().Be("node-1");
        (await store.ForNamespace("billing").RemoveNodeSamplesAsync(_takenAt.AddSeconds(1), 10, Ct))
            .Should().Be(1, "a namespace removes its own sample alone");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.node_samples")).Should().Be(1);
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

    private static JobId Id(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));
}
