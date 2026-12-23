using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 14, with a job its nodes wrote, migrated to the captured logs
/// and progress of version 15: the old job reads with no progress and an empty, unmarked log, a run of this release
/// can log and report on it, and migrating again changes nothing. A job's log lines go with the job, whoever deletes it.
/// </summary>
public sealed class JobLogMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public async Task ADatabaseAtVersionFourteen_MigratesToFifteen_ItsJobReadsWithNoProgressAndAnEmptyLog_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, 14);
        var old = Id(await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default"));
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(14);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(15, 16, 17, 18, 19, 20);

        var job = (await store.GetJobAsync(old, Ct))!;
        (job.State, job.Progress).Should().Be((JobState.Enqueued, (JobProgress?)null), "the old job reads as it was, with no progress");
        (await store.GetJobLogAsync(old, Ct)).Should().BeEquivalentTo(new JobLog { Lines = [], Truncated = false, Size = 0 }, "and with an empty, unmarked log");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        var migration = EmbeddedMigrations.All.Single(m => m.Version == 15);
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 15 applied again leaves the schema unchanged");

        var run = (await store.ClaimJobByIdAsync(old, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        await CapturedLog.AppendAsync(store, old, run.LeaseToken, "an old job's line");
        (await store.SetJobProgressAsync(old, run.LeaseToken, 0.5, "an old job's progress", Ct)).Should().BeTrue();
        (await CapturedLog.MessagesAsync(store, old)).Should().Equal("an old job's line");
        (await store.GetJobAsync(old, Ct))!.Progress!.Message.Should().Be("an old job's progress");
    }

    [Fact]
    [Trait("Req", "INV-119")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-165")]
    public async Task DeletingAJob_ByTheStoreOrByAStatementOfTheReleaseBefore_TakesItsLogLinesWithIt_LeavingNoOrphanRow()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var deleted = await FinishedWithLinesAsync(store);
        var deletedBySql = await FinishedWithLinesAsync(store);
        var bystander = await FinishedWithLinesAsync(store);
        (await LineCountAsync(db, deleted)).Should().Be(3);

        (await store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        // The release before deletes the job's row alone; the foreign key's cascade takes the lines.
        await db.ExecuteAsync($"DELETE FROM bellhop.jobs WHERE id = {PostgresJobs.Number(deletedBySql)}");

        (await LineCountAsync(db, deleted)).Should().Be(0, "the store's delete leaves no line of the job");
        (await LineCountAsync(db, deletedBySql)).Should().Be(0, "a delete of the job's row alone cascades to its lines");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_log_lines AS l WHERE NOT EXISTS (SELECT 1 FROM bellhop.jobs AS j WHERE j.id = l.job_id)"))
            .Should().Be(0, "no line outlives its job");
        (await CapturedLog.MessagesAsync(store, bystander)).Should().Equal("one", "two", "three");
    }

    /// <summary>A job that ran to Succeeded and logged three lines.</summary>
    private static async Task<JobId> FinishedWithLinesAsync(PostgreSqlJobStore store)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", PostgresJobs.Payload, "default"), "client", Ct)).JobId;
        var run = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        await CapturedLog.AppendAsync(store, id, run.LeaseToken, "one", "two", "three");
        (await store.EndRunAsync(id, run.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        return id;
    }

    private static Task<long> LineCountAsync(TestDatabase db, JobId id) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_log_lines WHERE job_id = {PostgresJobs.Number(id)}");

    private static JobId Id(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));
}
