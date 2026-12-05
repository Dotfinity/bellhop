using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database a release before left at schema version 10, with jobs and a waiting occurrence written as its nodes wrote
/// them, migrated to the tags and correlation ids of version 12: the old jobs read with no tag and no correlation id and
/// are filed under nothing, the waiting occurrence starts a job without either, a handler of this release can still tag
/// an old job, and migrating again changes nothing.
/// </summary>
public sealed class TagMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    public async Task ADatabaseAtVersionTen_MigratesToTwelve_ItsJobsReadWithNoTagsOrCorrelationId_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        var (enqueued, succeeded) = await WriteVersionTenAsync(db);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        foreach (var (id, state) in new[] { (enqueued, JobState.Enqueued), (succeeded, JobState.Succeeded) })
        {
            var job = (await store.GetJobAsync(id, Ct))!;
            (job.State, job.CorrelationId).Should().Be((state, (string?)null), "job {0} reads as it was, with no correlation id", id);
            job.Tags.Should().BeEmpty();
        }

        (await store.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().HaveCount(2, "the jobs list reads the old rows");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_index")).Should().Be(0, "the old jobs are filed under nothing");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[11].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 12 applied again leaves the schema unchanged");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public async Task OnAMigratedVersionTenDatabase_AnOldJobTakesAHandlersTag_AndAnOldWaitingOccurrenceStartsAJobWithoutTagsOrCorrelationId()
    {
        await using var db = await server.CreateDatabaseAsync();
        var (enqueued, _) = await WriteVersionTenAsync(db);
        await using var store = db.CreateStore();
        await store.MigrateAsync(Ct);

        var claim = (await store.ClaimJobByIdAsync(enqueued, "runner", TimeSpan.FromHours(1), Ct)).Claimed!;
        (await store.AddJobTagAsync(enqueued, claim.LeaseToken, "late:1", Ct)).Should().BeTrue();
        var started = await store.StartWaitingOccurrencesAsync(10, "trigger", Ct);

        (await store.GetJobAsync(enqueued, Ct))!.Tags.Should().Equal("late:1");
        (await store.QueryAsync(IJobIndex.TagIndex, "late:1", new JobIndexPage(10), Ct)).Should().Equal(enqueued);
        var job = started.Should().ContainSingle("the waiting occurrence of the release before starts").Which.Job!;
        (job.Name, job.Tags.Count, job.CorrelationId).Should().Be(("PlainJob", 0, (string?)null));
        (await store.GetJobAsync(job.Id, Ct))!.Tags.Should().BeEmpty();
    }

    /// <summary>
    /// Migrates to version 10 and writes, with the columns version 10 has, an enqueued and a succeeded job, a recurring
    /// job of the Queue policy and a waiting occurrence of it; the jobs' ids.
    /// </summary>
    private static async Task<(JobId Enqueued, JobId Succeeded)> WriteVersionTenAsync(TestDatabase db)
    {
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= 10))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await db.ExecuteAsync(
            $$"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            VALUES ('PlainJob', 'default', 0, {{(int)JobState.Enqueued}}, '{"To":"old","Count":1}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0),
                   ('PlainJob', 'default', 0, {{(int)JobState.Succeeded}}, '{"To":"old","Count":2}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0);
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, now(), 'old-node', {{(int)JobTransitionReason.Created}} FROM bellhop.jobs;
            INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy,
                orphan_policy, allow_runtime_override, next_run_at, version, max_queued_occurrences)
            VALUES ('nightly-sync', {{(int)RecurringJobOrigin.Runtime}}, {{(int)RecurringJobState.Active}}, 'PlainJob', '0 * * * *', 0, 0,
                {{(int)OverlapPolicy.Queue}}, 0, false, now() + interval '1 day', 7, 3);
            INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for, job_name, payload, queue, priority, max_attempts,
                retry_delay_ticks, timeout_ticks)
            VALUES ('nightly-sync', {{(int)RecurringOccurrenceState.Waiting}}, now(), 'PlainJob', '{"To":"waiting","Count":3}', 'nightly-sync', 0, 5,
                ARRAY[10000000]::bigint[], 3000000000);
            """);
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(10);
        var min = await db.ScalarAsync<long>("SELECT min(id) FROM bellhop.jobs");
        return (Id(min), Id(min + 1));
    }

    private static JobId Id(long id) => new(id.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
}
