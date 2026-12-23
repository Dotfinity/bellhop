using System.Globalization;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Recurring;

/// <summary>
/// The PostgreSQL store's recurring write: one transaction whose first statement is the compare-and-set on the version
/// read, on the database clock's time limit, and for a trigger on the maintenance pause and on the NextRunAt read having
/// come by the database's clock; then the trigger's occurrences and the record of the instants it missed. Also the due
/// query, the records of misses and their retention, and triggers from several nodes at once.
/// </summary>
public sealed class RecurringWriteStoreTests(PostgresServer server)
{
    private const string _node = "node-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An Active runtime job of PlainJob, hourly, with overlap Skip, next due at <paramref name="nextRunAt"/>.</summary>
    private static RecurringJobRecord Hourly(string name, DateTimeOffset? nextRunAt) => new()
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

    /// <summary>The database's now, to the second, so times built from it round-trip exactly.</summary>
    private static async Task<DateTimeOffset> NowAsync(TestDatabase db)
    {
        var now = await db.NowAsync();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    private static async Task<RecurringJobRecord> AddAsync(PostgreSqlJobStore store, RecurringJobRecord job)
    {
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue();
        return (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == job.Name);
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    public async Task AWrite_LandsOnlyBeforeItsTime_ByTheDatabasesClock_AndReturnsTheNewVersion()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var read = await AddAsync(store, Hourly("nightly-sync", new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero)));
        var now = await store.GetUtcNowAsync(Ct);

        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, now), _node, Ct))
            .Should().BeNull("the database's clock has already reached the time the write had to land before");
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, now), _node, Ct)).Should().BeNull();
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read);

        var landed = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, now.AddHours(1)), _node, Ct);

        landed!.Written.Should().Be((await store.GetRecurringJobsAsync(Ct)).Single());
        (landed.Written!.State, landed.Written.Version > read.Version, landed.Occurrences.Count, landed.Miss).Should().Be(
            (RecurringJobState.Paused, true, 0, (RecurringMiss?)null));
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(landed.Written, null), _node, Ct))!.Written.Should().BeNull();
        (await store.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "TECH-45")]
    public async Task ATrigger_MovesTheNextRun_CreatesItsOccurrencesInOrder_AndRecordsItsMiss_InOneWrite()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = (await NowAsync(db)).AddHours(-2).AddMinutes(-10);
        var read = await AddAsync(store, Hourly("nightly-cleanup", first));
        var missed = new MissedInstants(first, first.AddHours(2), 3, 1, RecurringMissDropReason.MisfirePolicy, catchUpOccurrences: 2);
        var now = await FrozenNow.InstallAsync(db);
        await using var frozen = now.CreateStore();

        var result = await frozen.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, first.AddHours(3), first.AddHours(3), [Occurrence(read, first.AddHours(1)), Occurrence(read, first.AddHours(2))], missed),
            _node,
            Ct);

        result.Should().NotBeNull();
        result!.Written!.NextRunAt.Should().Be(first.AddHours(3));
        result.Written.Version.Should().BeGreaterThan(read.Version);
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(result.Written);
        result.Occurrences.Select(d => (d.Occurrence.ScheduledFor, d.Occurrence.State, d.Occurrence.SkipReason)).Should().Equal(
            (first.AddHours(1), RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (first.AddHours(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap));
        (await store.GetJobHistoryAsync(result.Occurrences[0].Job!.Id, Ct))!.Single().Node.Should().Be(_node);
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().Equal(result.Occurrences.Select(d => d.Occurrence));

        var miss = result.Miss!;
        (miss.RecurringJobName, miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy)
            .Should().Be(("nightly-cleanup", first, first.AddHours(2), 3L, 1L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy));
        miss.RecordedAt.Should().Be(now.At, "the miss is recorded at the database's now()");
        miss.Occurrences.Should().Equal(result.Occurrences.Select(d => d.Occurrence), "the record says how the write decided each catch-up occurrence");
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(miss);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "INV-207")]
    public async Task ATriggerThatMissedNothing_RecordsNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddSeconds(-2);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due));

        var result = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null), _node, Ct);

        (result!.Miss, result.Occurrences.Single().Occurrence.State).Should().Be(((RecurringMiss?)null, RecurringOccurrenceState.Started));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    public async Task TriggersPreparedFromOneRead_OnSeveralNodesAtOnce_LandOnce_SoEachInstantGetsOneOccurrence()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var setup = await db.CreateMigratedStoreAsync();
        var nodes = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 6; i++)
        {
            nodes.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            for (var round = 0; round < 10; round++)
            {
                var due = (await NowAsync(db)).AddMinutes(-1);
                var read = await AddAsync(setup, Hourly($"job-{round}", due));
                var trigger = RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null);
                using var barrier = new Barrier(nodes.Count);

                var results = await Task.WhenAll(nodes.Select((node, n) => Task.Run(
                    () => { barrier.SignalAndWait(Ct); return node.WriteRecurringJobAsync(trigger, $"node-{n}", Ct); }, Ct)));

                results.Count(r => r is not null).Should().Be(1, $"round {round}: of the writes prepared from one read, exactly one lands");
                (await setup.AllOccurrencesAsync(read.Name, Ct)).Should().ContainSingle($"round {round}").Which.ScheduledFor.Should().Be(due);
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{read.Name}'")).Should().Be(1, $"round {round}");
                (await setup.GetRecurringJobsAsync(Ct)).Single(j => j.Name == read.Name).NextRunAt.Should().Be(due.AddHours(1));
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "TECH-45")]
    public async Task WorkerNodesOnOneDatabase_TriggeringOnSchedule_CreateOneOccurrencePerDueInstant()
    {
        await using var db = await server.CreateDatabaseAsync();
        var stores = new List<PostgreSqlJobStore>();
        var nodes = new List<JobNode>();
        try
        {
            var now = await db.NowAsync();
            for (var i = 0; i < 3; i++)
            {
                var store = await db.CreateMigratedStoreAsync();
                stores.Add(store);
                nodes.Add(await JobNode.StartAsync(store, worker: true, claims: false, clock: now));
            }

            // Daily, so the instant stays the only one due however long the nodes take to start: with one every minute, a
            // minute passing before the first trigger made it a missed instant, rightly run as the next one's occurrence.
            var instant = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
            var daily = string.Create(CultureInfo.InvariantCulture, $"{instant.Minute} {instant.Hour} * * *");
            (await stores[0].AddRecurringJobAsync(Hourly("daily", instant) with { Schedule = daily, OverlapPolicy = OverlapPolicy.Allow }, Ct)).Should().BeTrue();

            await JobNode.RunTriggersAsync(nodes);

            var occurrences = await stores[0].AllOccurrencesAsync("daily", Ct);
            occurrences.Select(o => o.ScheduledFor).Should().Contain(instant).And.OnlyHaveUniqueItems("no instant gets a second occurrence, however many nodes trigger");
            occurrences.Should().OnlyContain(o => o.ScheduledFor <= now.AddMinutes(1), "only instants that came while the test ran are due");
            // The nodes' declared hourly job also gets an occurrence when the hour passes while the test runs.
            var allOccurrences = 0;
            foreach (var job in await stores[0].GetRecurringJobsAsync(Ct))
            {
                allOccurrences += (await stores[0].AllOccurrencesAsync(job.Name, Ct)).Count;
            }

            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(allOccurrences, "each occurrence enqueued one job");
            (await stores[0].GetRecurringJobsAsync(Ct)).Single(j => j.Name == "daily").NextRunAt.Should().BeAfter(instant);
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    public async Task ATrigger_WhileMaintenanceIsOn_ChangesNothing_AndOnceItIsOff_Lands()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due));
        var trigger = RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null);
        await store.SetMaintenanceAsync(true, Ct);

        (await store.WriteRecurringJobAsync(trigger, _node, Ct)).Should().BeNull();

        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read, "nextRunAt stays while maintenance is on");
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        await store.SetMaintenanceAsync(false, Ct);
        (await store.WriteRecurringJobAsync(trigger, _node, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "TECH-45")]
    public async Task ATrigger_WaitsForAMaintenanceChangeInProgress_AndDecidesOnWhatItLeft()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due));
        await using var other = await db.OpenAsync();
        await using var change = await other.BeginTransactionAsync(Ct);
        await using (var command = new Npgsql.NpgsqlCommand($"SELECT pg_advisory_xact_lock({AdvisoryLockKey.Controls("bellhop")})", other, change))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using (var command = new Npgsql.NpgsqlCommand("UPDATE bellhop.store_state SET maintenance_on = true", other, change))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var write = Task.Run(() => store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null), _node, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the trigger waits for the controls lock");
        await change.CommitAsync(Ct);

        (await write).Should().BeNull("the trigger decided on maintenance as the committed change left it");
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-242")]
    public async Task AWriteThatIsNotATrigger_LandsWhileMaintenanceIsOn_WithItsRecord()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due));
        await store.SetMaintenanceAsync(true, Ct);
        var missed = new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Paused);

        var result = await store.WriteRecurringJobAsync(
            new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, due.AddHours(1), missed), _node, Ct);

        (await store.GetRecurringJobsAsync(Ct)).Single().State.Should().Be(RecurringJobState.Paused);
        (result!.Miss!.DroppedBy, result.Miss.Occurrences).Should().BeEquivalentTo(((RecurringMissDropReason?)RecurringMissDropReason.Paused, Array.Empty<RecurringOccurrence>()));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(result.Miss);
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-105")]
    public async Task ATrigger_WhoseNextRunHasNotComeByTheDatabasesClock_ChangesNothing_WhateverTheNodeRead()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ahead = (await NowAsync(db)).AddMinutes(10);
        var read = await AddAsync(store, Hourly("nightly-cleanup", ahead));

        // A node whose clock runs ahead of the database judged the 10-minutes-later instant due.
        (await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, ahead.AddHours(1), ahead.AddHours(1), [Occurrence(read, ahead)], missed: null), _node, Ct)).Should().BeNull();

        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty("the instant is not due by the database's clock");
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read);
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "SCN-216")]
    [Trait("Req", "TECH-45")]
    public async Task AWriteThatLoses_RecordsNoMiss_CreatesNoOccurrence_AndSkipsNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var due = (await NowAsync(db)).AddMinutes(-5);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due) with { OverlapPolicy = OverlapPolicy.Queue });
        await occurrences.StartedAsync("nightly-cleanup", OverlapPolicy.Queue);
        (await occurrences.CreateAsync("nightly-cleanup", OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        var missed = new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Paused);
        (await store.ReplaceRecurringAsync(read, read with { NextRunAt = due.AddHours(1) }, Ct)).Should().BeTrue();

        var pause = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, due.AddHours(1), missed), _node, Ct);
        var trigger = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, due.AddHours(1), due.AddHours(1), [Occurrence(read, due)], missed: null), _node, Ct);

        (pause, trigger).Should().Be(((RecurringJobWriteResult?)null, (RecurringJobWriteResult?)null));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Select(o => o.State).Should().Equal(
            RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-213")]
    public async Task ARemovalWithOverdueInstants_RecordsThemAndSkipsTheWaitingOccurrences_InTheSameWrite_AndTheRecordOutlivesTheJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync("tenant-7-export", OverlapPolicy.Queue);
        await occurrences.CreateAsync("tenant-7-export", OverlapPolicy.Queue);
        var due = (await NowAsync(db)).AddMinutes(-1);
        (await store.ReplaceRecurringAsync((await occurrences.RecurringAsync("tenant-7-export"))!, PostgresOccurrences.Recurring("tenant-7-export", OverlapPolicy.Queue) with { NextRunAt = due }, Ct))
            .Should().BeTrue();
        var read = (await occurrences.RecurringAsync("tenant-7-export"))!;
        var missed = new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Removed);

        var result = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, due.AddHours(1), missed), _node, Ct);

        (result!.Written, result.Miss!.DroppedBy).Should().Be(((RecurringJobRecord?)null, (RecurringMissDropReason?)RecurringMissDropReason.Removed));
        (await store.AllOccurrencesAsync("tenant-7-export", Ct))[^1].SkipReason.Should().Be(RecurringOccurrenceSkipReason.Removed);
        (await occurrences.RecurringAsync("tenant-7-export")).Should().BeNull();
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.RecurringJobName.Should().Be("tenant-7-export");
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task Misses_ArePagedInTheOrderTheyWereRecorded_AcrossNames()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        foreach (var name in new[] { "b-report", "a-export", "c-sync" })
        {
            var read = await AddAsync(store, Hourly(name, due));
            (await store.WriteRecurringJobAsync(
                new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, missed: new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Paused)),
                _node,
                Ct)).Should().NotBeNull();
        }

        var first = await store.GetRecurringMissesAsync(0, 2, Ct);
        var rest = await store.GetRecurringMissesAsync(first[^1].Id, 2, Ct);

        first.Select(m => m.RecurringJobName).Should().Equal("b-report", "a-export");
        first.Select(m => m.Id).Should().BeInAscendingOrder();
        rest.Select(m => m.RecurringJobName).Should().Equal("c-sync");
        (await store.GetRecurringMissesAsync(rest[^1].Id, 2, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task Retention_RemovesARecordOnlyOnceItsRetentionHasPassedByTheDatabasesClock_OldestFirst_UpToTheMaximum()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        for (var i = 0; i < 4; i++)
        {
            var read = await AddAsync(store, Hourly($"job-{i}", due));
            (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, missed: new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Removed)), _node, Ct))
                .Should().NotBeNull();
        }

        await db.ExecuteAsync("UPDATE bellhop.recurring_misses SET recorded_at = recorded_at - interval '29 days' WHERE name = 'job-3'");
        await db.ExecuteAsync("UPDATE bellhop.recurring_misses SET recorded_at = recorded_at - make_interval(days => 31, mins => 4 - right(name, 1)::int) WHERE name <> 'job-3'");

        (await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 2, Ct)).Should().Be(2);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Select(m => m.RecurringJobName).Should().Equal(["job-2", "job-3"], "the oldest go first");
        (await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 10, Ct)).Should().Be(1);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Select(m => m.RecurringJobName).Should().Equal(["job-3"], "a record within its retention is kept, and outlives its removed job");
        (await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 10, Ct)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task RetentionOnSeveralNodesAtOnce_RemovesEachRecordOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        for (var i = 0; i < 20; i++)
        {
            var read = await AddAsync(store, Hourly($"job-{i}", due));
            await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, missed: new MissedInstants(due, due, 1, 1, RecurringMissDropReason.Removed)), _node, Ct);
        }

        await db.ExecuteAsync("UPDATE bellhop.recurring_misses SET recorded_at = recorded_at - interval '31 days'");
        using var barrier = new Barrier(2);

        var removed = await Task.WhenAll(new[] { store, other }.Select(s => Task.Run(
            async () =>
            {
                barrier.SignalAndWait(Ct);
                var total = 0;
                int batch;
                while ((batch = await s.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 3, Ct)) > 0)
                {
                    total += batch;
                }

                return total;
            },
            Ct)));

        removed.Sum().Should().Be(20, "every record is removed once, by one of the nodes");
        (await store.GetRecurringMissesAsync(0, 100, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "INV-105")]
    public async Task DueJobs_AreTheActiveOnesWhoseNextRunHasComeByTheDatabasesClock_EarliestFirst_UpToTheMaximum()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var now = await NowAsync(db);
        await AddAsync(store, Hourly("later", now.AddMinutes(-1)));
        await AddAsync(store, Hourly("sooner", now.AddMinutes(-5)));
        await AddAsync(store, Hourly("not-yet", now.AddMinutes(10)));
        await AddAsync(store, Hourly("never", null));
        await AddAsync(store, Hourly("paused", now.AddHours(-1)) with { State = RecurringJobState.Paused });
        await AddAsync(store, Hourly("orphaned", now.AddHours(-1)) with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active });

        var due = await store.GetDueRecurringJobsAsync(10, Ct);

        due.Select(j => j.Name).Should().Equal("sooner", "later");
        due.Should().BeEquivalentTo((await store.GetRecurringJobsAsync(Ct)).Where(j => j.Name is "sooner" or "later"), "the due read gives the jobs as stored");
        (await store.GetDueRecurringJobsAsync(1, Ct)).Select(j => j.Name).Should().Equal("sooner");
        await db.ExecuteAsync("UPDATE bellhop.recurring_jobs SET next_run_at = next_run_at - interval '11 minutes' WHERE name = 'not-yet'");
        (await store.GetDueRecurringJobsAsync(10, Ct)).Select(j => j.Name).Should().Equal("sooner", "later", "not-yet");
    }

    [Fact]
    [Trait("Req", "INV-105")]
    [Trait("Req", "TECH-45")]
    public async Task Inspection_TheDueQueryIsAnsweredFromTheNextRunIndex()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var connection = await db.OpenAsync();
        await using (var off = new Npgsql.NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Ct);
        }

        var sql = new StoreSql("bellhop").GetDueRecurringJobs
            .Replace("@max_count", "10", StringComparison.Ordinal).Replace("@namespace", "'default'", StringComparison.Ordinal);
        await using var explain = new Npgsql.NpgsqlCommand($"EXPLAIN {sql}", connection);
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }
        }

        string.Join("\n", plan).Should().Contain("recurring_jobs_next_run", "the active jobs' NextRunAt is indexed");
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-203")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteThatWaitsForTheNamesLockPastItsTime_LosesOnceItGetsTheLock_ChangingNothing(bool trigger)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var due = (await NowAsync(db)).AddMinutes(-1);
        var read = await AddAsync(store, Hourly("nightly-cleanup", due));
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);
        await using (var command = new Npgsql.NpgsqlCommand(
            FormattableString.Invariant($"SELECT pg_advisory_xact_lock({AdvisoryLockKey.Occurrences("bellhop", "nightly-cleanup")})"), session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var landsBefore = (await db.NowAsync()).AddSeconds(1.5);
        var write = trigger
            ? RecurringJobWrite.Trigger(read, due.AddHours(1), landsBefore, [Occurrence(read, due)], missed: null)
            : new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, landsBefore);
        var writing = Task.Run(() => store.WriteRecurringJobAsync(write, _node, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the write waits for the name's occurrence lock");
        await Polling.UntilAsync(async () => await db.NowAsync() > landsBefore.AddSeconds(1), "the write's time has passed by the database's clock");
        writing.IsCompleted.Should().BeFalse();
        await holding.CommitAsync(Ct);

        (await writing).Should().BeNull("the decision held only until its time, which passed while the write waited");
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read);
        (await store.AllOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "TECH-31")]
    public async Task TheCalls_CheckTheirArguments_AndTheirToken()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var read = await AddAsync(store, Hourly("nightly-cleanup", (await NowAsync(db)).AddHours(1)));
        var write = new RecurringJobWrite(read, read with { State = RecurringJobState.Paused });
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(null!, _node, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { Schedule = " " }), _node, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, _node, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetDueRecurringJobsAsync(0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetDueRecurringJobsAsync(1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(-1, 1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(0, 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(0, 1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.Zero, 1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), 1, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read, "no refused call changed anything");
    }
}
