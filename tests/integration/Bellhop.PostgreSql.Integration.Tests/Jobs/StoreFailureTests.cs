using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// The PostgreSQL store's writes when the database fails them part way or they run twice: a connection cut in the
/// middle of a trigger's transaction leaves nothing of it, a create that cannot get its key holder's lock in time fails
/// storing nothing, and a trigger or keyed create sent again changes nothing more.
/// </summary>
public sealed class StoreFailureTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecurringJobRecord Hourly(string name, DateTimeOffset nextRunAt) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        NextRunAt = nextRunAt,
    };

    private static NewOccurrence Occurrence(RecurringJobRecord job, DateTimeOffset at) =>
        new(job.Name, new NewJob("PlainJob", "{}", job.Name), job.OverlapPolicy, job.MaxQueuedOccurrences, at);

    private static async Task<DateTimeOffset> DueAsync(TestDatabase db)
    {
        var now = await db.NowAsync();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddMinutes(-1);
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-203")]
    public async Task ATriggerWhoseConnectionIsCutPartWay_LeavesNothingOfItsWrite_AndTheNextTriggerLands()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = await DueAsync(db);
        (await store.AddRecurringJobAsync(Hourly("nightly-cleanup", due), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var trigger = RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null);
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);

        // SHARE lets the trigger lock the earlier occurrences' jobs and store its occurrence, but not enqueue the occurrence's job.
        await using (var command = new NpgsqlCommand("LOCK TABLE bellhop.jobs IN SHARE MODE", session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var write = Task.Run(() => store.WriteRecurringJobAsync(trigger, "node-a", Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%INSERT INTO \"bellhop\".jobs%'") == 1,
            "the trigger waits to enqueue its occurrence's job");
        var writer = await db.ScalarAsync<int>(
            "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
        (await db.ScalarAsync<long>(FormattableString.Invariant(
            $"SELECT count(*) FROM pg_locks WHERE pid = {writer} AND locktype = 'relation' AND relation = 'bellhop.recurring_occurrences'::regclass AND mode = 'RowExclusiveLock' AND granted")))
            .Should().Be(1, "the trigger has stored its occurrence by now");

        await db.TerminateAsync(writer);

        await FluentActions.Awaiting(() => write).Should().ThrowAsync<NpgsqlException>();
        await holding.RollbackAsync(Ct);
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read, "its version and next run are as they were");
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await store.LastOutcomeAsync("nightly-cleanup", Ct)).Should().BeNull();

        var landed = await store.WriteRecurringJobAsync(trigger, "node-b", Ct);
        landed!.Occurrences.Should().ContainSingle().Which.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "the cut write held nothing back");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task ACreateThatCannotLockItsKeysHolderInTime_FailsWithTheLockTimeout_AndStoresNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, "order-42");
        var before = await store.GetJobAsync(holder, Ct);
        await using var impatient = new PostgreSqlJobStore(
            new NpgsqlConnectionStringBuilder(db.ConnectionString) { Options = "-c lock_timeout=200" }.ConnectionString,
            new PostgreSqlStoreOptions(),
            NullLoggerFactory.Instance);
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(holder)} FOR UPDATE", session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var failed = await FluentActions.Awaiting(() => impatient.CreateJobAsync(
                new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(3), uniqueKey: "order-42", duplicatePolicy: DuplicatePolicy.ReplaceSchedule), "client", Ct))
            .Should().ThrowAsync<PostgresException>();

        failed.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        await holding.RollbackAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1, "the failed create stored nothing");
        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(before, "and moved nothing");
        (await impatient.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct))
            .Should().BeEquivalentTo(new JobCreation(holder, JobCreationOutcome.Duplicate), "once the lock is gone the create decides as usual");
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "TECH-45")]
    public async Task TheSameTriggerSentTwice_LandsOnce_AndTheSecondChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = await DueAsync(db);
        (await store.AddRecurringJobAsync(Hourly("nightly-cleanup", due), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var trigger = RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: new MissedInstants(due, due, 1, 0, null, catchUpOccurrences: 1));

        var first = await store.WriteRecurringJobAsync(trigger, "node-a", Ct);
        var after = (await store.GetRecurringJobsAsync(Ct)).Single();
        var second = await store.WriteRecurringJobAsync(trigger, "node-a", Ct);

        first.Should().NotBeNull();
        second.Should().BeNull("the first moved the version on");
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(after);
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().ContainSingle();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle("the lost repeat records no miss");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    public async Task TheSameKeyedCreateSentTwice_StoresOneJob_AndTheRepeatAnswersIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var job = new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42");

        var first = await store.CreateJobAsync(job, "client", Ct);
        var repeat = await store.CreateJobAsync(job, "client", Ct);

        (first.Outcome, repeat.Outcome, repeat.JobId).Should().Be((JobCreationOutcome.Created, JobCreationOutcome.Duplicate, first.JobId));
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
        (await store.GetJobHistoryAsync(first.JobId, Ct)).Should().ContainSingle("the repeat recorded nothing");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateWhoseConnectionCannotBeOpened_Fails_AndAStoreOnTheServerStillSeesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var unreachable = new PostgreSqlJobStore(
            new NpgsqlConnectionStringBuilder(db.ConnectionString) { Port = 1, Timeout = 2 }.ConnectionString,
            new PostgreSqlStoreOptions(),
            NullLoggerFactory.Instance);

        await FluentActions.Awaiting(() => unreachable.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct))
            .Should().ThrowAsync<NpgsqlException>();

        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created);
    }
}
