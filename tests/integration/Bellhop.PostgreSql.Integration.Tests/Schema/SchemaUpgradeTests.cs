using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database a release before left at schema version 2, with its jobs and recurring jobs, migrated to the unique keys
/// and occurrences of version 3, the validity windows of version 4, the notifications of version 5, the continuations of
/// version 6, the throttles of version 7 and the results of version 8: the old rows read as they were, with no key, maxima
/// of 1, no window, no continuation condition, no throttle key and no result, the new behaviour works on them,
/// migrating again changes nothing, and a node of this release reads the recurring jobs before it migrates.
/// </summary>
public sealed class SchemaUpgradeTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    [Trait("Req", "TECH-127")]
    public async Task ADatabaseAtVersionTwoWithRows_MigratesToTheExpectedVersion_KeepingEveryRowReadable_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionTwoAsync(db);
        await WriteVersionTwoRowsAsync(db);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var jobs = await PostgresJobs.AllAsync(db, store);
        jobs.Select(j => (j.Name, j.State, j.UniqueKey, j.CancellationRequested, j.ContinuationCondition)).Should().Equal(
            ("PlainJob", JobState.Enqueued, (string?)null, false, (ContinuationCondition?)null),
            ("PlainJob", JobState.Succeeded, (string?)null, false, (ContinuationCondition?)null));
        jobs.Should().OnlyContain(j => j.ConcurrencyKey == null && j.RateLimitKey == null && !j.IsLongRunning);
        var recurring = (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (recurring.Name, recurring.OverlapPolicy, recurring.MaxQueuedOccurrences, recurring.MaxRunAllOccurrences, recurring.Version)
            .Should().Be(("nightly-sync", OverlapPolicy.Queue, 1, 1, 7L));
        (recurring.ActiveFrom, recurring.ActiveUntil).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)null));
        (await store.AllOccurrencesAsync("nightly-sync", Ct)).Should().BeEmpty();
        (await store.LastOutcomeAsync("nightly-sync", Ct)).Should().BeNull();

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync(
            $"BEGIN;\n{EmbeddedMigrations.All[2].Render("bellhop")}\n{EmbeddedMigrations.All[3].Render("bellhop")}\n{EmbeddedMigrations.All[4].Render("bellhop")}\n{EmbeddedMigrations.All[5].Render("bellhop")}\n{EmbeddedMigrations.All[6].Render("bellhop")}\n{EmbeddedMigrations.All[7].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migrations 3 to 8 applied again leave the schema unchanged");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task OnAMigratedVersionTwoDatabase_TheOldJobsHoldNoKey_AndKeysAndOccurrencesWork()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionTwoAsync(db);
        await WriteVersionTwoRowsAsync(db);
        await using var store = db.CreateStore();
        await store.MigrateAsync(Ct);

        var keyed = await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct);
        var again = await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct);
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var occurrence = await store.CreateOccurrenceAsync(
            new NewOccurrence(read.Name, new NewJob("PlainJob", "{}", read.Name), read.OverlapPolicy, read.MaxQueuedOccurrences), "node-a", Ct);

        (keyed.Outcome, again.Outcome, again.JobId).Should().Be((JobCreationOutcome.Created, JobCreationOutcome.Duplicate, keyed.JobId));
        occurrence.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var oldSucceeded = (await PostgresJobs.AllAsync(db, store))[1];
        (await store.RequeueJobAsync(oldSucceeded.Id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued, "a job without a key never finds its key held");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task OnAVersionTwoSchema_TheRecurringJobsAreReadBeforeTheMigration_WithMaximaOfOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionTwoAsync(db);
        await WriteVersionTwoRowsAsync(db);
        await using var store = db.CreateStore();

        var recurring = (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;

        (recurring.Name, recurring.MaxQueuedOccurrences, recurring.MaxRunAllOccurrences).Should().Be(("nightly-sync", 1, 1));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(2, "reading changes nothing");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    public async Task ANodeOfThisRelease_StartingOnAVersionTwoDatabase_MigratesIt_AndRunsItsOldJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionTwoAsync(db);
        await WriteVersionTwoRowsAsync(db);
        await using var store = db.CreateStore();
        await using var reader = db.CreateStore();
        await using var node = await JobNode.StartAsync(store, worker: true, clock: await db.NowAsync());
        var old = new JobId((await db.ScalarAsync<long>("SELECT min(id) FROM bellhop.jobs")).ToString("D19", System.Globalization.CultureInfo.InvariantCulture));

        await Polling.UntilAsync(
            async () =>
            {
                node.Clock.Advance(node.PollInterval);
                return (await reader.GetJobAsync(old, Ct))!.State == JobState.Succeeded;
            },
            "the node ran the job the release before enqueued");

        (await reader.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
    }

    private static async Task MigrateToVersionTwoAsync(TestDatabase db)
    {
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= 2))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(2);
    }

    /// <summary>An enqueued and a succeeded job and a recurring job, written with the columns version 2 has, as its nodes wrote them.</summary>
    private static async Task WriteVersionTwoRowsAsync(TestDatabase db)
    {
        await db.ExecuteAsync(
            $$"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            VALUES ('PlainJob', 'default', 0, {{(int)JobState.Enqueued}}, '{"To":"old","Count":1}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0),
                   ('PlainJob', 'default', 0, {{(int)JobState.Succeeded}}, '{"To":"old","Count":2}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0);
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, now(), 'old-node', {{(int)JobTransitionReason.Created}} FROM bellhop.jobs;
            INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy,
                orphan_policy, allow_runtime_override, next_run_at, version)
            VALUES ('nightly-sync', {{(int)RecurringJobOrigin.Runtime}}, {{(int)RecurringJobState.Active}}, 'PlainJob', '0 * * * *', 0, 0,
                {{(int)OverlapPolicy.Queue}}, 0, false, now() + interval '1 day', 7);
            """);
    }
}
