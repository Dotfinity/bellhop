using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 18, with a job its nodes wrote, migrated to the dashboard
/// launches of version 19: the table is added empty, the old job reads as it was, launches are recorded and listed per
/// namespace at once, naming the old job, and migrating again changes nothing.
/// </summary>
public sealed class LaunchMigrationTests(PostgresServer server)
{
    private static readonly DateTimeOffset _launchedAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-323")]
    public async Task ADatabaseAtVersionEighteen_MigratesToNineteen_WithNoLaunches_ItsJobReadsAsItWas_LaunchesWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, 18);
        var old = Id(await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default"));
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(18);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.GetLaunchesAsync(10, Ct)).Should().BeEmpty("the launches' table is added empty");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        var migration = EmbeddedMigrations.All.Single(m => m.Version == 19);
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 19 applied again leaves the schema unchanged");

        var id = await store.RecordLaunchAsync(Launch(old), keep: 10, Ct);
        (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Id = id, Kind = LaunchKind.RunNow, JobName = "PlainJob", JobId = old, LaunchedBy = "operator", LaunchedAt = _launchedAt },
            "a launch naming the job of the release before is recorded and read back");
        (await store.ForNamespace("billing").GetLaunchesAsync(10, Ct)).Should().BeEmpty("another namespace lists none of the default's launches");
        (await store.ForNamespace("billing").RecordLaunchAsync(Launch(old), keep: 1, Ct)).Should().BeGreaterThan(id);
        (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle("another namespace's record keeping one leaves the default's");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.launches")).Should().Be(2);
    }

    private static NewLaunch Launch(JobId job) => new()
    {
        Kind = LaunchKind.RunNow,
        JobName = "PlainJob",
        JobId = job,
        LaunchedBy = "operator",
        LaunchedAt = _launchedAt,
    };

    private static JobId Id(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));
}
