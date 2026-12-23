using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Unique keys on the PostgreSQL store: a unique partial index over the key of the active jobs decides, so a job whose
/// key an active job holds is never stored, a finished or deleted holder frees the key, ReplaceSchedule moves only a
/// scheduled holder's time, and creates of one key from several nodes at once leave exactly one holder.
/// </summary>
public sealed class UniqueKeyStoreTests(PostgresServer server)
{
    private const string _key = "order-42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> ActiveStates => PostgresJobs.ActiveStates;

    public static TheoryData<JobState> ActiveStatesButScheduled => PostgresJobs.ActiveStatesButScheduled;

    public static TheoryData<JobState> FinishedStates => PostgresJobs.FinishedStates;

    private static NewJob Keyed(DuplicatePolicy policy = DuplicatePolicy.Ignore, DateTimeOffset? scheduledAt = null, TimeSpan? delay = null, string key = _key) =>
        new("PlainJob", "{\"To\":\"p2\",\"Count\":2}", "default", scheduledAt: scheduledAt, delay: delay, uniqueKey: key, duplicatePolicy: policy);

    [Theory]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(ActiveStates))]
    public async Task Create_WithAKeyAnActiveJobHolds_StoresNothing_AndNamesTheHolder(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, state, _key);
        var before = await store.GetJobAsync(holder, Ct);
        var history = (await store.GetJobHistoryAsync(holder, Ct))!.Count;

        var creations = new[]
        {
            await store.CreateJobAsync(Keyed(), "client", Ct),
            await store.CreateJobAsync(new NewJob("SendWelcomeEmail", "{}", "mail", uniqueKey: _key), "client", Ct),
            await store.CreateJobAsync(Keyed(delay: TimeSpan.FromHours(2)), "client", Ct),
        };
        var refused = (await FluentActions.Awaiting(() => store.CreateJobAsync(Keyed(DuplicatePolicy.Error), "client", Ct))
            .Should().ThrowAsync<DuplicateJobException>()).Which;

        creations.Select(c => (c.JobId, c.Outcome, c.WasDuplicate)).Should().AllBeEquivalentTo(
            (holder, JobCreationOutcome.Duplicate, true), "a {0} job holds its key, whatever the other job's name or queue", state);
        refused.ExistingJobId.Should().Be(holder);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1, "nothing was stored");
        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(before, "the holder is left as it was");
        (await store.GetJobHistoryAsync(holder, Ct))!.Should().HaveCount(history);
        (await PostgresJobs.ActiveHoldersAsync(db, _key)).Should().Be(1);
    }

    [Theory]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-152")]
    [MemberData(nameof(FinishedStates))]
    public async Task Create_WithAKeyOnlyAFinishedJobHeld_StoresANewJobHoldingIt(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var finished = await PostgresJobs.InStateAsync(db, store, state, _key);

        var creation = await store.CreateJobAsync(Keyed(DuplicatePolicy.Error), "client", Ct);

        (creation.Outcome, creation.WasDuplicate).Should().Be((JobCreationOutcome.Created, false), $"a {state} job no longer holds its key");
        creation.JobId.Should().NotBe(finished);
        var created = (await store.GetJobAsync(creation.JobId, Ct))!;
        (created.State, created.UniqueKey, created.Payload).Should().Be((JobState.Enqueued, _key, "{\"To\":\"p2\",\"Count\":2}"));
        (await store.GetJobAsync(finished, Ct))!.UniqueKey.Should().Be(_key, "a finished job keeps its key, which it no longer holds");
        (await store.CreateJobAsync(Keyed(), "client", Ct)).Should().BeEquivalentTo(
            new JobCreation(creation.JobId, JobCreationOutcome.Duplicate), "the new job holds the key now");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-144")]
    public async Task Create_AfterTheHolderWasDeleted_StoresANewJobHoldingTheKey()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Enqueued, _key);
        (await store.DeleteJobAsync(holder, "operator", Ct)).Should().NotBeNull();

        var creation = await store.CreateJobAsync(Keyed(), "client", Ct);

        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        (await store.GetJobAsync(creation.JobId, Ct))!.UniqueKey.Should().Be(_key);
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    public async Task Keys_AreComparedOrdinally_SoKeysThatDifferOnlyInCaseOrWidthAreTwoKeys()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var keys = new[] { "Order-42", "order-42", "ORDER-42", "straße", "strasse", "ｏrder-42", "order-42 x" };

        var creations = new List<JobCreation>();
        foreach (var key in keys)
        {
            creations.Add(await store.CreateJobAsync(Keyed(key: key), "client", Ct));
        }

        creations.Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        creations.Select(c => c.JobId).Should().OnlyHaveUniqueItems();
        for (var i = 0; i < keys.Length; i++)
        {
            (await store.GetJobAsync(creations[i].JobId, Ct))!.UniqueKey.Should().Be(keys[i]);
            (await store.CreateJobAsync(Keyed(key: keys[i]), "client", Ct)).JobId.Should().Be(creations[i].JobId, "each key is held by its own job");
        }
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task TheLongestKey_IsStoredAndHeld()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var key = new string('k', NewJob.MaxUniqueKeyLength - 1) + "é";

        var first = await store.CreateJobAsync(Keyed(key: key), "client", Ct);
        var second = await store.CreateJobAsync(Keyed(key: key), "client", Ct);

        (first.Outcome, second.Outcome, second.JobId).Should().Be((JobCreationOutcome.Created, JobCreationOutcome.Duplicate, first.JobId));
        (await store.GetJobAsync(first.JobId, Ct))!.UniqueKey.Should().Be(key);
    }

    [Theory]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "REQ-121")]
    [InlineData(2)]
    [InlineData(48)]
    public async Task ReplaceSchedule_WithATime_MovesTheScheduledHoldersTime_AndNothingElse(int hours)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var before = (await store.GetJobAsync(holder, Ct))!;
        var history = (await store.GetJobHistoryAsync(holder, Ct))!;
        var at = (await db.NowAsync()).AddHours(hours);

        var creation = await store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, scheduledAt: at), "client", Ct);

        (creation.JobId, creation.Outcome, creation.WasDuplicate).Should().Be((holder, JobCreationOutcome.Rescheduled, true));
        var after = (await store.GetJobAsync(holder, Ct))!;
        (after.State, after.ScheduledAt, after.Payload).Should().Be((JobState.Scheduled, (DateTimeOffset?)at, PostgresJobs.Payload), "only the time moves");
        after.Should().BeEquivalentTo(before, o => o.Excluding(j => j.ScheduledAt));
        (await store.GetJobHistoryAsync(holder, Ct)).Should().BeEquivalentTo(history, "the job stays Scheduled, so no transition is recorded");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-105")]
    public async Task ReplaceSchedule_WithADelay_MovesTheHoldersTimeToTheDatabasesNowPlusTheDelay()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var now = await FrozenNow.InstallAsync(db);
        await using var frozen = now.CreateStore();

        var creation = await frozen.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, delay: TimeSpan.FromMinutes(30)), "client", Ct);

        creation.Outcome.Should().Be(JobCreationOutcome.Rescheduled);
        (await store.GetJobAsync(holder, Ct))!.ScheduledAt.Should().Be(now.At.AddMinutes(30));
    }

    [Theory]
    [Trait("Req", "INV-135")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "TECH-44")]
    [MemberData(nameof(ActiveStatesButScheduled))]
    public async Task ReplaceSchedule_WithAHolderThatIsNotScheduled_IsADuplicate_AndChangesNothing(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, state, _key);
        var before = await store.GetJobAsync(holder, Ct);
        var now = await db.NowAsync();

        var creations = new[]
        {
            await store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, scheduledAt: now.AddHours(3)), "client", Ct),
            await store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, delay: TimeSpan.FromHours(3)), "client", Ct),
            await store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, scheduledAt: now.AddHours(-3)), "client", Ct),
        };

        creations.Select(c => (c.JobId, c.Outcome)).Should().AllBeEquivalentTo((holder, JobCreationOutcome.Duplicate));
        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(before, "its scheduledAt and retryAt included, nothing changes");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "TECH-44")]
    public async Task ReplaceSchedule_WithoutATime_IsADuplicate_EvenForAScheduledHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var before = await store.GetJobAsync(holder, Ct);

        var creation = await store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule), "client", Ct);

        (creation.JobId, creation.Outcome).Should().Be((holder, JobCreationOutcome.Duplicate), "an enqueue has no time to move the holder to");
        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "TECH-44")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayPastTheRepresentableTimes_IsRejected_AndTheHolderAndTheTableAreLeftAsTheyWere(bool positive)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var before = await store.GetJobAsync(holder, Ct);
        var delay = positive ? TimeSpan.MaxValue : TimeSpan.MinValue;

        await FluentActions.Awaiting(() => store.CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, delay: delay), "client", Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*not a representable time*");
        await FluentActions.Awaiting(() => store.CreateJobAsync(Keyed(key: "free-key", delay: delay), "client", Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>("a free key changes nothing about the time");

        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(before);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task ClientCallUnderError_WithAHeldKey_ThrowsNamingTheHolder_AndStoresNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        var holder = (await node.Client.EnqueueAsync(new PlainJob("p1", 1), new EnqueueOptions { UniqueKey = _key }, Ct)).JobId;

        var thrown = (await FluentActions.Awaiting(() => node.Client.EnqueueAsync(
                new PlainJob("p2", 2), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.Error }, Ct))
            .Should().ThrowAsync<DuplicateJobException>()).Which;

        (thrown.JobName, thrown.UniqueKey, thrown.ExistingJobId).Should().Be(("PlainJob", _key, holder));
        (await node.Client.EnqueueAsync(new PlainJob("p3", 3), new EnqueueOptions { UniqueKey = _key }, Ct))
            .Should().Be(new EnqueueResult(holder, WasDuplicate: true), "Ignore is the default policy");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
        node.Logged("JobCreationFailed").Should().BeEmpty("the store did not fail; the call was refused");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-120")]
    public async Task JobWithoutAUniqueKey_IsCreatedEachTime_WhateverItsPolicy()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var creations = new List<JobCreation>();
        foreach (var policy in Enum.GetValues<DuplicatePolicy>())
        {
            creations.Add(await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", duplicatePolicy: policy), "client", Ct));
            creations.Add(await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(1), duplicatePolicy: policy), "client", Ct));
        }

        creations.Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created && !c.WasDuplicate);
        creations.Select(c => c.JobId).Should().OnlyHaveUniqueItems();
        (await store.GetJobAsync(creations[0].JobId, Ct))!.UniqueKey.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-150")]
    public async Task CreatesOfOneKeyFromSeveralNodesAtOnce_StoreExactlyOneJob_AndEveryOtherCallAnswersIt()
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
                var creations = await Task.WhenAll(stores.Select((store, n) => Task.Run(
                    () =>
                    {
                        barrier.SignalAndWait(Ct);
                        var job = round % 3 == 0 ? Keyed(key: key, delay: TimeSpan.FromHours(1)) : Keyed(key: key);
                        return store.CreateJobAsync(job, $"node-{n}", Ct);
                    },
                    Ct)));

                var created = creations.Should().ContainSingle(c => c.Outcome == JobCreationOutcome.Created, $"round {round}").Subject;
                creations.Where(c => c != created).Should().OnlyContain(
                    c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == created.JobId, $"round {round}: every other call finds the one job");
                (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(1, $"round {round}");
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE unique_key = '{key}'")).Should().Be(1, $"round {round}");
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
    [Trait("Req", "INV-100")]
    public async Task CreatesOfOneKeyRacingItsHoldersEnd_LeaveAtMostOneActiveHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var ending = await db.CreateMigratedStoreAsync();
        await using var creating = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 20; round++)
        {
            var key = $"order-{round}";
            var holder = await PostgresJobs.InStateAsync(db, ending, JobState.Enqueued, key);
            using var barrier = new Barrier(3);

            var cancel = Task.Run(() => { barrier.SignalAndWait(Ct); return ending.CancelJobAsync(holder, "operator", Ct); }, Ct);
            var first = Task.Run(() => { barrier.SignalAndWait(Ct); return creating.CreateJobAsync(Keyed(key: key), "node-a", Ct); }, Ct);
            var second = Task.Run(() => { barrier.SignalAndWait(Ct); return ending.CreateJobAsync(Keyed(key: key), "node-b", Ct); }, Ct);
            await Task.WhenAll(cancel, first, second);

            var creations = new[] { await first, await second };
            var created = creations.Where(c => c.Outcome == JobCreationOutcome.Created).ToList();
            created.Should().HaveCountLessThanOrEqualTo(1, $"round {round}: the cancel frees the key for one create at most");
            (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(created.Count, $"round {round}: a create that ran before the cancel found the holder");
            creations.Where(c => c.Outcome != JobCreationOutcome.Created).Should().OnlyContain(
                c => c.Outcome == JobCreationOutcome.Duplicate && (c.JobId == holder || (created.Count == 1 && c.JobId == created[0].JobId)),
                $"round {round}: a duplicate names the holder it found, the cancelled one or the new one");
        }
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    public async Task ACreateThatLosesTheIndexToAHolderItCouldNotSee_RunsAgain_AndAnswersThatHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var session = await db.OpenAsync();
        await using var inserting = await session.BeginTransactionAsync(Ct);
        var holder = await PostgresJobs.InsertActiveHolderAsync(session, inserting, _key);

        var create = Task.Run(() => store.CreateJobAsync(Keyed(), "client", Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the create waits on the unique index for the session's uncommitted holder");
        await inserting.CommitAsync(Ct);
        var creation = await create;

        (PostgresJobs.Number(creation.JobId), creation.Outcome).Should().Be((holder.ToString(System.Globalization.CultureInfo.InvariantCulture), JobCreationOutcome.Duplicate));
        (await PostgresJobs.ActiveHoldersAsync(db, _key)).Should().Be(1);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1, "the create stored nothing");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    public async Task Inspection_TheSchemaHasAUniquePartialIndexOverTheKeyOfTheActiveJobs()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var definition = await db.ScalarAsync<string>(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'bellhop' AND tablename = 'jobs' AND indexname = 'jobs_unique_key'");
        var unique = await db.ScalarAsync<bool>(
            "SELECT i.indisunique AND i.indpred IS NOT NULL AND i.indnkeyatts = 2 FROM pg_index AS i WHERE i.indexrelid = 'bellhop.jobs_unique_key'::regclass");
        var column = await db.ScalarAsync<string>(
            """
            SELECT a.attname FROM pg_index AS i JOIN pg_attribute AS a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
            WHERE i.indexrelid = 'bellhop.jobs_unique_key'::regclass
            """);

        definition.Should().StartWith("CREATE UNIQUE INDEX jobs_unique_key ON bellhop.jobs USING btree (unique_key, namespace) WHERE", "a key is held per namespace, and the key leads so a lookup by key alone is a probe");
        definition.Should().Contain("unique_key IS NOT NULL").And.Contain("ARRAY[0, 1, 2, 4, 7, 8]", "the active states: Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable");
        (unique, column).Should().Be((true, "unique_key"));
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task TheIndex_RefusesASecondActiveHolderWrittenBySql_SoNoWriteCanBypassIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Enqueued, _key);
        var finished = await PostgresJobs.InStateAsync(db, store, JobState.Succeeded);
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET unique_key = '{_key}' WHERE id = {PostgresJobs.Number(finished)}");

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(
                $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued} WHERE id = {PostgresJobs.Number(finished)}"))
            .Should().ThrowAsync<PostgresException>();

        (refused.Which.SqlState, refused.Which.ConstraintName).Should().Be((PostgresErrorCodes.UniqueViolation, "jobs_unique_key"));
        (await PostgresJobs.ActiveHoldersAsync(db, _key)).Should().Be(1);
        (await store.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Enqueued);
    }
}
