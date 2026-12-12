using Bellhop.Jobs;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// A database left at schema version 3, with a job written there, migrated to the dashboard launches of version 4: the
/// table is added empty, keyed by namespace and id, the old job reads as it was, launches are recorded and listed per
/// namespace at once, and migrating again changes nothing.
/// </summary>
public sealed class LaunchMigrationTests(SqlServerServer server)
{
    private static readonly DateTimeOffset _launchedAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-323")]
    public async Task ADatabaseAtVersionThree_MigratesToFour_WithNoLaunches_ItsJobReadsAsItWas_LaunchesWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var version in new[] { 1, 2, 3 })
        {
            await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(version).Render("bellhop")}\nCOMMIT TRANSACTION;");
        }

        await using var store = db.CreateStore();
        var old = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var atVersionThree = await store.GetSchemaAsync(Ct);

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(4, 5);

        (atVersionThree.StoredVersion, atVersionThree.MinimumVersion).Should().Be((3, 4), "this release's launch statements need version 4");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.GetLaunchesAsync(10, Ct)).Should().BeEmpty("the launches' table is added empty");
        var before = await db.SnapshotAsync();
        before.Should().Contain(l => l.StartsWith("index launches.launches_pkey CLUSTERED unique=1 primary-key=1", StringComparison.Ordinal) && l.Contains("keys=namespace,id ", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith($"column launches.launched_by #7 nvarchar({NewLaunch.MaxLaunchedByLength * 2},", StringComparison.Ordinal) && l.Contains("nullable=0", StringComparison.Ordinal));

        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(4).Render("bellhop")}\nCOMMIT TRANSACTION;");
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(4).Render("bellhop")}\nCOMMIT TRANSACTION;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 4 applied again leaves the schema unchanged");

        var id = await store.RecordLaunchAsync(Launch(old), keep: 10, Ct);
        (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Id = id, Kind = LaunchKind.RunNow, JobName = "PlainJob", JobId = old, LaunchedBy = "operator", LaunchedAt = _launchedAt },
            "a launch naming the job stored before is recorded and read back");
        (await store.ForNamespace("billing").GetLaunchesAsync(10, Ct)).Should().BeEmpty("another namespace lists none of the default's launches");
        (await store.ForNamespace("billing").RecordLaunchAsync(Launch(old), keep: 1, Ct)).Should().BeGreaterThan(id);
        (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle("another namespace's record keeping one leaves the default's");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.launches")).Should().Be(2);
    }

    private static Migration Migration(int version) => EmbeddedMigrations.All.Single(m => m.Version == version);

    private static NewLaunch Launch(JobId job) => new()
    {
        Kind = LaunchKind.RunNow,
        JobName = "PlainJob",
        JobId = job,
        LaunchedBy = "operator",
        LaunchedAt = _launchedAt,
    };
}
