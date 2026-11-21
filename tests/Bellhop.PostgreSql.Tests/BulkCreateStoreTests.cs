using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's bulk create, one statement per call. The checks are every store's, see
/// <see cref="BulkCreateStoreChecks"/>, with the jobs counted from the table; here the statement is also failed part
/// way, made to lose the key index to a holder it could not see, and raced by other calls of the same key.
/// </summary>
public sealed class BulkCreateStoreTests(PostgresServer server)
{
    private const string Key = "order-42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Func<Task<long>> CountOf(TestDatabase db) => () => db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs");

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-44")]
    public async Task EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrderAsync(store, CountOf(db));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "INV-111")]
    public async Task EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfter()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfterAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AnEmptyCall_AnswersNoCreations_AndStoresNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.AnEmptyCall_AnswersNoCreations_AndStoresNothingAsync(store, CountOf(db));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public async Task ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothingAsync(store, CountOf(db));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "TECH-44")]
    public async Task AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothingAsync(store, CountOf(db));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "TECH-44")]
    public async Task AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStored()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStoredAsync(store, CountOf(db));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task ACallWithACancelledToken_IsCancelled_AndStoresNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.ACallWithACancelledToken_IsCancelled_AndStoresNothingAsync(store, CountOf(db));
    }

    [Theory]
    [Trait("Req", "INV-102")]
    [InlineData(1)]
    [InlineData(5_000)]
    [InlineData(70_000)]
    public async Task ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsId(int count)
    {
        // 70,000 jobs would pass PostgreSQL's 65,535 parameters if each job had a parameter of its own.
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await BulkCreateStoreChecks.ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsIdAsync(store, CountOf(db), count);
    }

    [Theory]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task AFaultAfterSomeOfTheCallsRowsWereWritten_FailsTheCall_AndLeavesNoneOfThem(int failAt)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.CreateJobAsync(BulkCreateStoreChecks.Job(100), "client", Ct);
        await RowFault.InstallAsync(db);
        await RowFault.FailAtAsync(db, failAt);
        var jobs = Enumerable.Range(0, 8).Select(i => BulkCreateStoreChecks.Job(i, key: $"order-{i}")).ToList();

        var failed = await FluentActions.Awaiting(() => store.CreateJobsAsync(jobs, "client", Ct)).Should().ThrowAsync<PostgresException>();

        failed.Which.SqlState.Should().Be(RowFault.SqlState);
        (await RowFault.RowsReachedAsync(db)).Should().Be(failAt, $"the statement wrote {failAt - 1} of its rows before the fault");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1, "nothing of the call is kept");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(1, "nor any of its transitions");
        await RowFault.FailAtAsync(db, null);
        (await store.CreateJobsAsync(jobs, "client", Ct)).Should().OnlyContain(
            c => c.Outcome == JobCreationOutcome.Created, "the failed call took none of its keys");
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "REQ-150")]
    public async Task ABulkCreateThatLosesTheIndexToAHolderItCouldNotSee_RunsAgain_AndStoresTheRestOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await RowFault.InstallAsync(db);
        await using var session = await db.OpenAsync();
        await using var inserting = await session.BeginTransactionAsync(Ct);
        var holder = await PostgresJobs.InsertActiveHolderAsync(session, inserting, Key);
        var jobs = Enumerable.Range(0, 5).Select(i => BulkCreateStoreChecks.Job(i)).Append(BulkCreateStoreChecks.Job(5, key: Key)).ToList();

        var create = Task.Run(() => store.CreateJobsAsync(jobs, "client", Ct), Ct);
        await WaitsOnTheKeyIndexAsync(db, rowsReached: 1 + jobs.Count);
        await inserting.CommitAsync(Ct);
        var creations = await create;

        creations[^1].Should().BeEquivalentTo(new JobCreation(new JobId(holder.ToString("D19", CultureInfo.InvariantCulture)), JobCreationOutcome.Duplicate));
        creations.SkipLast(1).Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(6, "the holder and the five jobs, once: the lost run kept nothing");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(5);
        (await PostgresJobs.ActiveHoldersAsync(db, Key)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    public async Task ABulkCreateWhoseConnectionIsCutAfterItWroteItsRows_FailsTheCall_AndLeavesNoneOfThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await RowFault.InstallAsync(db);
        await using var session = await db.OpenAsync();
        await using var inserting = await session.BeginTransactionAsync(Ct);
        await PostgresJobs.InsertActiveHolderAsync(session, inserting, Key);
        var jobs = Enumerable.Range(0, 5).Select(i => BulkCreateStoreChecks.Job(i)).Append(BulkCreateStoreChecks.Job(5, key: Key)).ToList();

        var create = Task.Run(() => store.CreateJobsAsync(jobs, "client", Ct), Ct);
        var writer = await WaitsOnTheKeyIndexAsync(db, rowsReached: 1 + jobs.Count);
        await db.TerminateAsync(writer);

        await FluentActions.Awaiting(() => create).Should().ThrowAsync<NpgsqlException>();
        await inserting.RollbackAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "the cut statement kept none of the rows it wrote");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
        (await store.CreateJobsAsync(jobs, "client", Ct)).Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created, "the store recovers its pool");
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    public async Task ConcurrentBulkCallsSharingAKey_LeaveExactlyOneHolder_AndEveryCallsAnswerAgreesWithIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        var stores = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 6; i++)
        {
            stores.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            for (var round = 0; round < 15; round++)
            {
                var key = $"order-{round}";
                using var barrier = new Barrier(stores.Count);
                var calls = await Task.WhenAll(stores.Select((store, n) => Task.Run(
                    async () =>
                    {
                        // Odd nodes refuse a duplicate, even ones take the holder's id.
                        var policy = n % 2 == 1 ? DuplicatePolicy.Error : DuplicatePolicy.Ignore;
                        NewJob[] jobs =
                        [
                            new("PlainJob", Owned(round, n, 0), "default"),
                            new("PlainJob", Owned(round, n, 1), "default", uniqueKey: key, duplicatePolicy: policy),
                            new("PlainJob", Owned(round, n, 2), "default"),
                        ];
                        barrier.SignalAndWait(Ct);
                        try
                        {
                            return (Node: n, Creations: await store.CreateJobsAsync(jobs, $"node-{n}", Ct), Refused: (DuplicateJobException?)null);
                        }
                        catch (DuplicateJobException refused)
                        {
                            return (Node: n, Creations: (IReadOnlyList<JobCreation>?)null, Refused: refused);
                        }
                    },
                    Ct)));

                var winner = calls.Should().ContainSingle(c => c.Creations != null && c.Creations[1].Outcome == JobCreationOutcome.Created, $"round {round}").Subject;
                var holder = winner.Creations![1].JobId;
                (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(1, $"round {round}");
                foreach (var (node, creations, refused) in calls)
                {
                    var kept = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE payload LIKE '%round-{round}-node-{node}-%'");
                    if (refused is not null)
                    {
                        (node % 2).Should().Be(1, $"round {round}: only a call under Error is refused");
                        refused.ExistingJobId.Should().Be(holder, $"round {round}: the refusal names the one holder");
                        kept.Should().Be(0, $"round {round}: a refused call stores none of its jobs");
                    }
                    else if (creations![1].Outcome == JobCreationOutcome.Duplicate)
                    {
                        (node % 2).Should().Be(0, $"round {round}: a call under Error is refused, not answered");
                        creations[1].JobId.Should().Be(holder, $"round {round}: a duplicate answers the one holder");
                        kept.Should().Be(2, $"round {round}: the rest of the call is stored");
                    }
                    else
                    {
                        kept.Should().Be(3, $"round {round}: the winner stores its whole call");
                    }
                }
            }
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "TECH-44")]
    public async Task ConcurrentBulkCallsSharingKeysInOppositeOrders_AllSucceed_AndLeaveOneHolderPerKey()
    {
        await using var db = await server.CreateDatabaseAsync();
        var stores = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 6; i++)
        {
            stores.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            for (var round = 0; round < 20; round++)
            {
                string[] keys = [$"a-{round}", $"b-{round}", $"c-{round}", $"d-{round}"];
                using var barrier = new Barrier(stores.Count);
                var calls = await Task.WhenAll(stores.Select((store, n) => Task.Run(
                    async () =>
                    {
                        // Half the calls name the keys in one order, half in the other, the order that deadlocks two
                        // writers that lock as they go.
                        var ordered = n % 2 == 0 ? keys : [.. keys.Reverse()];
                        var jobs = ordered.Select((key, index) => new NewJob("PlainJob", Owned(round, n, index), "default", uniqueKey: key)).ToList();
                        barrier.SignalAndWait(Ct);
                        return (Keys: ordered, Creations: await store.CreateJobsAsync(jobs, $"node-{n}", Ct));
                    },
                    Ct)));

                foreach (var key in keys)
                {
                    (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(1, $"round {round}: one holder of {key}");
                    var answers = calls.Select(c => c.Creations[Array.IndexOf(c.Keys, key)]).ToList();
                    answers.Should().ContainSingle(c => c.Outcome == JobCreationOutcome.Created, $"round {round}: one call created {key}");
                    answers.Select(c => c.JobId).Distinct().Should().ContainSingle($"round {round}: every call names the one holder of {key}");
                }
            }
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-102")]
    public async Task AnIdTheTableAlreadyHas_FailsTheCallAtOnce_AsTheStoresFailure_NotAsAKeyThatKeptChanging()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.CreateJobsAsync([.. Enumerable.Range(0, 20).Select(n => new NewJob("PlainJob", Owned(0, 0, n), "default"))], "client", Ct);

        // The identity sequence set back by hand, so every id the next calls draw is one a job already has.
        await db.ExecuteAsync("SELECT setval(pg_get_serial_sequence('bellhop.jobs', 'id'), 1, false)");

        var thrown = (await FluentActions.Awaiting(() => store.CreateJobsAsync([new NewJob("PlainJob", Owned(1, 0, 0), "default")], "client", Ct))
            .Should().ThrowAsync<PostgresException>()).Which;

        (thrown.SqlState, thrown.ConstraintName).Should().Be((PostgresErrorCodes.UniqueViolation, "jobs_pkey"));
        (await db.ScalarAsync<long>("SELECT last_value FROM bellhop.jobs_id_seq")).Should().Be(1, "the statement ran once, drawing one id");
        (await CountOf(db)()).Should().Be(20);
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-102")]
    public async Task ARoleWithThePrivilegesTheProductionPageLists_EnqueuesInBulk_AndRunsTheJobs()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var role = $"bulkrole_{Guid.NewGuid():N}"[..24];
        await db.ExecuteAsync(
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            GRANT CONNECT ON DATABASE {db.Name} TO {role};
            GRANT USAGE ON SCHEMA bellhop TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA bellhop TO {role};
            GRANT USAGE ON ALL SEQUENCES IN SCHEMA bellhop TO {role};
            """);
        try
        {
            await using var store = new PostgreSqlJobStore(
                StatementStatistics.ConnectionStringOf(db, role), new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);
            var creations = await store.CreateJobsAsync(
                [new NewJob("PlainJob", Owned(0, 0, 0), "default"), new NewJob("PlainJob", Owned(0, 0, 1), "default", uniqueKey: Key)], "client", Ct);
            (await store.CreateJobAsync(new NewJob("PlainJob", Owned(0, 0, 2), "default"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created);

            foreach (var _ in Enumerable.Range(0, 3))
            {
                var claimed = (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["PlainJob"], TimeSpan.FromMinutes(1)), Ct))!;
                (await store.MarkJobSucceededAsync(claimed.Job.Id, claimed.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
            }

            (await store.GetJobAsync(creations[1].JobId, Ct))!.State.Should().Be(JobState.Succeeded);
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }

    private static string Owned(int round, int node, int index) =>
        FormattableString.Invariant($"{{\"To\":\"round-{round}-node-{node}-{index}\",\"Count\":{index}}}");

    /// <summary>
    /// Waits until a statement has passed every row to the jobs table and waits on the key index for the session's
    /// uncommitted holder; the waiting session's pid.
    /// </summary>
    private static async Task<int> WaitsOnTheKeyIndexAsync(TestDatabase db, long rowsReached)
    {
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'transactionid'") == 1,
            "the bulk create waits on the key index for the uncommitted holder");
        (await RowFault.RowsReachedAsync(db)).Should().Be(rowsReached, "the statement wrote every row of the call before it waited, the holder's row included");
        return await db.ScalarAsync<int>("SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
    }
}
