using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// A database left at schema version 2, with a job written there, migrated to the node samples of version 3: the table is
/// added empty with a binary collation on the node, the old job reads as it was, samples are written, read and removed
/// per namespace at once, and migrating again changes nothing.
/// </summary>
public sealed class NodeSampleMigrationTests(SqlServerServer server)
{
    private static readonly DateTimeOffset _takenAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-314")]
    public async Task ADatabaseAtVersionTwo_MigratesToThree_WithNoSamples_ItsJobReadsAsItWas_SamplesWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var version in new[] { 1, 2 })
        {
            await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(version).Render("bellhop")}\nCOMMIT TRANSACTION;");
        }

        await using var store = db.CreateStore();
        var old = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var atVersionTwo = await store.GetSchemaAsync(Ct);

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(3, 4, 5);

        (atVersionTwo.StoredVersion, atVersionTwo.MinimumVersion).Should().Be((2, 4), "every running node of this release writes samples to version 3's table, and its launch statements need version 4");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.AllNodeSamplesAsync(_takenAt.AddDays(-1), Ct)).Should().BeEmpty("the samples' table is added empty");
        var before = await db.SnapshotAsync();
        before.Should().Contain(l => l.StartsWith("column node_samples.node #2 nvarchar", StringComparison.Ordinal) && l.Contains("collation=Latin1_General_100_BIN2", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("index node_samples.node_samples_pkey CLUSTERED unique=1 primary-key=1", StringComparison.Ordinal) && l.Contains("keys=namespace,node,taken_at ", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("index node_samples.node_samples_taken_at NONCLUSTERED unique=0", StringComparison.Ordinal) && l.Contains("keys=namespace,taken_at ", StringComparison.Ordinal));

        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(3).Render("bellhop")}\nCOMMIT TRANSACTION;");
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(3).Render("bellhop")}\nCOMMIT TRANSACTION;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 3 applied again leaves the schema unchanged");

        await store.WriteNodeSampleAsync(Sample("node-1"), Ct);
        await store.ForNamespace("billing").WriteNodeSampleAsync(Sample("node-1"), Ct);
        (await store.AllNodeSamplesAsync(_takenAt, Ct)).Should().ContainSingle().Which.Node.Should().Be("node-1");
        (await store.ForNamespace("billing").RemoveNodeSamplesAsync(_takenAt.AddSeconds(1), 10, Ct))
            .Should().Be(1, "a namespace removes its own sample alone");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.node_samples")).Should().Be(1);
    }

    private static Migration Migration(int version) => EmbeddedMigrations.All.Single(m => m.Version == version);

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
}
