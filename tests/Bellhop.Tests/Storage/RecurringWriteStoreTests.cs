using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.Scheduling;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's recurring write: one compare-and-set on the job as read, on the time from which the writer's
/// decision would change, and for a trigger on the maintenance pause, which moves the next run, creates a trigger's
/// occurrences and records the instants it missed, all in one step; and the records it keeps of misses.
/// </summary>
public sealed class RecurringWriteStoreTests
{
    private const string Node = "node-a";

    private static readonly DateTimeOffset Three = new(2026, 11, 10, 3, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-219")]
    public async Task ATrigger_MovesTheNextRun_CreatesItsOccurrencesInOrder_AndRecordsItsMiss_InOneWrite()
    {
        var clock = new ManualClock(Three.AddHours(2).AddMinutes(10));
        IJobStore store = new InMemoryJobStore(clock);
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        var missed = new MissedInstants(Three, Three.AddHours(2), 3, 1, RecurringMissDropReason.MisfirePolicy, catchUpOccurrences: 2);

        var result = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, Three.AddHours(3), Three.AddHours(3), [Occurrence(read, Three.AddHours(1)), Occurrence(read, Three.AddHours(2))], missed),
            Node,
            Ct);

        result.Should().NotBeNull();
        result!.Written!.NextRunAt.Should().Be(Three.AddHours(3));
        result.Written.Version.Should().BeGreaterThan(read.Version);
        (await store.RecurringAsync("nightly-cleanup")).Should().Be(result.Written);
        result.Occurrences.Select(d => (d.Occurrence.ScheduledFor, d.Occurrence.State, d.Occurrence.SkipReason)).Should().Equal(
            (Three.AddHours(1), RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (Three.AddHours(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap));
        (await store.GetJobHistoryAsync(result.Occurrences[0].Job!.Id, Ct))!.Single().Node.Should().Be(Node);

        var miss = result.Miss!;
        (miss.Id, miss.RecurringJobName, miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy, miss.RecordedAt)
            .Should().Be((1L, "nightly-cleanup", Three, Three.AddHours(2), 3L, 1L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy, clock.Now));
        miss.Occurrences.Should().Equal(result.Occurrences.Select(d => d.Occurrence), "the record says how the write decided each catch-up occurrence");
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.Should().Be(miss);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "INV-207")]
    public async Task ATriggerThatMissedNothing_RecordsNothing()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(Three.AddSeconds(2)));
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));

        var result = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, Three.AddHours(1), Three.AddHours(1), [Occurrence(read, Three)], missed: null), Node, Ct);

        (result!.Miss, result.Occurrences.Single().Occurrence.State).Should().Be(((RecurringMiss?)null, RecurringOccurrenceState.Started));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "TECH-45")]
    public async Task TriggersPreparedFromOneRead_OnManyThreadsAtOnce_LandOnce_SoTheInstantGetsOneOccurrence()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(Three));
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        var trigger = RecurringJobWrite.Trigger(read, Three.AddHours(1), Three.AddHours(1), [Occurrence(read, Three)], missed: null);
        using var barrier = new Barrier(8);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(
            () =>
            {
                barrier.SignalAndWait(Ct);
                return store.WriteRecurringJobAsync(trigger, $"node-{i}", Ct);
            },
            Ct)));

        results.Count(r => r is not null).Should().Be(1, "of the writes prepared from one read, exactly one lands");
        (await store.GetOccurrencesAsync("nightly-cleanup", Ct)).Should().ContainSingle().Which.ScheduledFor.Should().Be(Three);
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    public async Task ATrigger_WhileMaintenanceIsOn_ChangesNothing_AndOnceItIsOff_Lands()
    {
        var memory = new InMemoryJobStore(new ManualClock(Three));
        IJobStore store = memory;
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        var trigger = RecurringJobWrite.Trigger(read, Three.AddHours(1), Three.AddHours(1), [Occurrence(read, Three)], missed: null);
        await store.SetMaintenanceAsync(true, Ct);

        (await store.WriteRecurringJobAsync(trigger, Node, Ct)).Should().BeNull();

        (await store.RecurringAsync("nightly-cleanup")).Should().Be(read, "nextRunAt stays while maintenance is on");
        (await store.GetOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty();
        await store.SetMaintenanceAsync(false, Ct);
        (await store.WriteRecurringJobAsync(trigger, Node, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-242")]
    public async Task AWriteThatIsNotATrigger_LandsWhileMaintenanceIsOn_WithItsRecord()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(Three.AddMinutes(1)));
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        await store.SetMaintenanceAsync(true, Ct);
        var missed = new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Paused);

        var result = await store.WriteRecurringJobAsync(
            new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, Three.AddHours(1), missed), Node, Ct);

        (await store.RecurringAsync("nightly-cleanup"))!.State.Should().Be(RecurringJobState.Paused);
        (result!.Miss!.DroppedBy, result.Miss.Occurrences).Should().BeEquivalentTo(((RecurringMissDropReason?)RecurringMissDropReason.Paused, Array.Empty<RecurringOccurrence>()));
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task AWrite_LandsOnlyBeforeItsTime_ByTheStoresClockAtTheWrite(int ticksFromLandsBefore, bool lands)
    {
        var clock = new ManualClock(Three.AddMinutes(-1));
        IJobStore store = new InMemoryJobStore(clock);
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        clock.Now = Three.AddTicks(ticksFromLandsBefore);

        var result = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, Three), Node, Ct);

        (result is not null).Should().Be(lands, "the pause read before 03:00 and judged no instant overdue, which holds only until 03:00");
        (await store.RecurringAsync("nightly-cleanup"))!.State.Should().Be(lands ? RecurringJobState.Paused : RecurringJobState.Active);
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-216")]
    public async Task ATrigger_WhoseInstantHasNotComeByTheStoresClockAtTheWrite_ChangesNothing()
    {
        var clock = new ManualClock(Three.AddSeconds(1));
        IJobStore store = new InMemoryJobStore(clock);
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        clock.Now = Three.AddSeconds(-5);

        (await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, Three.AddHours(1), Three.AddHours(1), [Occurrence(read, Three)], missed: null), Node, Ct)).Should().BeNull();

        (await store.GetOccurrencesAsync("nightly-cleanup", Ct)).Should().BeEmpty("the store's clock went back, so 03:00 is not due yet");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "SCN-216")]
    public async Task AWriteThatLoses_RecordsNoMiss_CreatesNoOccurrence_AndSkipsNothing()
    {
        var occurrences = new OccurrenceStore();
        var store = occurrences.Store;
        occurrences.Clock.Now = Three.AddMinutes(5);
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three) with { OverlapPolicy = OverlapPolicy.Queue });
        await occurrences.StartedAsync("nightly-cleanup", OverlapPolicy.Queue);
        (await occurrences.CreateAsync("nightly-cleanup", OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        var missed = new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Paused);
        await store.EditDirectlyAsync("nightly-cleanup", j => j with { NextRunAt = Three.AddHours(1) });

        var pause = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, Three.AddHours(1), missed), Node, Ct);
        var trigger = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(read, Three.AddHours(1), Three.AddHours(1), [Occurrence(read, Three)], missed: null), Node, Ct);

        (pause, trigger).Should().Be(((RecurringJobWriteResult?)null, (RecurringJobWriteResult?)null));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        (await store.GetOccurrencesAsync("nightly-cleanup", Ct)).Select(o => o.State).Should().Equal(
            RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-213")]
    public async Task ARemovalWithOverdueInstants_RecordsThemAndSkipsTheWaitingOccurrences_InTheSameWrite_AndTheRecordOutlivesTheJob()
    {
        var occurrences = new OccurrenceStore();
        var store = occurrences.Store;
        await occurrences.StartedAsync("tenant-7-export", OverlapPolicy.Queue);
        await occurrences.CreateAsync("tenant-7-export", OverlapPolicy.Queue);
        var read = (await occurrences.RecurringAsync("tenant-7-export"))!;
        occurrences.Clock.Now = read.NextRunAt!.Value.AddSeconds(1);
        var missed = new MissedInstants(read.NextRunAt!.Value, read.NextRunAt!.Value, 1, 1, RecurringMissDropReason.Removed);

        var result = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, read.NextRunAt!.Value.AddHours(1), missed), Node, Ct);

        (result!.Written, result.Miss!.DroppedBy).Should().Be(((RecurringJobRecord?)null, (RecurringMissDropReason?)RecurringMissDropReason.Removed));
        (await store.GetOccurrencesAsync("tenant-7-export", Ct))[^1].SkipReason.Should().Be(RecurringOccurrenceSkipReason.Removed);
        (await store.RecurringAsync("tenant-7-export")).Should().BeNull();
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.RecurringJobName.Should().Be("tenant-7-export");
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task Misses_ArePagedInTheOrderTheyWereRecorded_AcrossNames()
    {
        var clock = new ManualClock(Three.AddMinutes(1));
        IJobStore store = new InMemoryJobStore(clock);
        foreach (var name in new[] { "b-report", "a-export", "c-sync" })
        {
            var read = await store.AddDirectlyAsync(Hourly(name, Three));
            await store.WriteRecurringJobAsync(
                new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, missed: new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Paused)),
                Node,
                Ct);
        }

        var first = await store.GetRecurringMissesAsync(0, 2, Ct);
        var rest = await store.GetRecurringMissesAsync(first[^1].Id, 2, Ct);

        first.Select(m => (m.Id, m.RecurringJobName)).Should().Equal((1L, "b-report"), (2L, "a-export"));
        rest.Select(m => (m.Id, m.RecurringJobName)).Should().Equal((3L, "c-sync"));
        (await store.GetRecurringMissesAsync(3, 2, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task Retention_RemovesARecord_OnlyOnceItsRetentionHasPassedSinceItWasRecorded()
    {
        var retention = TimeSpan.FromDays(30);
        var clock = new ManualClock(Three.AddMinutes(1));
        IJobStore store = new InMemoryJobStore(clock);
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        var recordedAt = clock.Now;
        await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, missed: new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Removed)), Node, Ct);

        clock.Now = recordedAt + retention;
        (await store.RemoveExpiredRecurringMissesAsync(retention, 10, Ct)).Should().Be(0, "a record exactly its retention old is kept");
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle("it outlives the removed job");

        clock.Now = recordedAt + retention + TimeSpan.FromTicks(1);
        (await store.RemoveExpiredRecurringMissesAsync(retention, 10, Ct)).Should().Be(1);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        (await store.RemoveExpiredRecurringMissesAsync(retention, 10, Ct)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    public async Task Retention_RemovesAtMostTheMaximum_OldestFirst()
    {
        var clock = new ManualClock(Three.AddMinutes(1));
        IJobStore store = new InMemoryJobStore(clock);
        for (var i = 0; i < 3; i++)
        {
            var read = await store.AddDirectlyAsync(Hourly($"job-{i}", Three));
            await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, missed: new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Removed)), Node, Ct);
            clock.Now += TimeSpan.FromMinutes(1);
        }

        clock.Now += TimeSpan.FromDays(31);

        (await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 2, Ct)).Should().Be(2);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Select(m => m.RecurringJobName).Should().Equal("job-2");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-201")]
    public async Task DueJobs_AreTheActiveOnesWhoseNextRunHasCome_ByTheStoresClock_EarliestFirst_UpToTheMaximum()
    {
        var clock = new ManualClock(Three);
        IJobStore store = new InMemoryJobStore(clock);
        await store.AddDirectlyAsync(Hourly("later", Three));
        await store.AddDirectlyAsync(Hourly("sooner", Three.AddMinutes(-5)));
        await store.AddDirectlyAsync(Hourly("not-yet", Three.AddTicks(1)));
        await store.AddDirectlyAsync(Hourly("paused", Three.AddHours(-1)) with { State = RecurringJobState.Paused });
        await store.AddDirectlyAsync(Hourly("orphaned", Three.AddHours(-1)) with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active });

        (await store.GetDueRecurringJobsAsync(10, Ct)).Select(j => j.Name).Should().Equal("sooner", "later");
        (await store.GetDueRecurringJobsAsync(1, Ct)).Select(j => j.Name).Should().Equal("sooner");
        clock.Now = Three.AddTicks(-1);
        (await store.GetDueRecurringJobsAsync(10, Ct)).Select(j => j.Name).Should().Equal("sooner");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-242")]
    public async Task TheNewCalls_CheckTheirArguments_AndTheirToken()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(Three));
        var read = await store.AddDirectlyAsync(Hourly("nightly-cleanup", Three));
        var write = new RecurringJobWrite(read, read with { State = RecurringJobState.Paused });
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(null!, Node, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { Schedule = " " }), Node, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(write, Node, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetDueRecurringJobsAsync(0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetDueRecurringJobsAsync(1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(-1, 1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(0, 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetRecurringMissesAsync(0, 1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.Zero, 1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), 1, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await store.RecurringAsync("nightly-cleanup")).Should().Be(read, "no refused call changed anything");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-242")]
    public void AWriteRequest_RefusesWhatNoWriteCanMean()
    {
        var active = Hourly("nightly-cleanup", Three);
        var once = new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.Paused);

        FluentActions.Invoking(() => new RecurringJobWrite(null!, null)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new RecurringJobWrite(active, active with { Name = "other" })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new RecurringJobWrite(active with { State = RecurringJobState.Paused }, null, missed: once))
            .Should().Throw<ArgumentException>("only an active job misses instants");
        FluentActions.Invoking(() => new RecurringJobWrite(active, null, missed: new MissedInstants(Three, Three.AddHours(1), 2, 1, RecurringMissDropReason.Removed)))
            .Should().Throw<ArgumentException>("a write that is not a trigger drops every instant it misses");
        FluentActions.Invoking(() => new RecurringJobWrite(active, null, missed: new MissedInstants(Three, Three, 1, 1, RecurringMissDropReason.MisfirePolicy)))
            .Should().Throw<ArgumentException>("only a trigger has a misfire policy to drop instants");
        FluentActions.Invoking(() => RecurringJobWrite.Trigger(active with { State = RecurringJobState.Paused }, null, null, [], null))
            .Should().Throw<ArgumentException>("a trigger writes an active job");
        FluentActions.Invoking(() => RecurringJobWrite.Trigger(active, null, null, [Occurrence(active with { Name = "other" }, Three)], null))
            .Should().Throw<ArgumentException>("a trigger creates occurrences of its own job");
        FluentActions.Invoking(() => RecurringJobWrite.Trigger(active, null, null, [], once))
            .Should().Throw<ArgumentException>("a trigger drops instants only by its misfire policy");
        FluentActions.Invoking(() => RecurringJobWrite.Trigger(active, null, null, [], new MissedInstants(Three, Three, 1, 0, null, catchUpOccurrences: 1)))
            .Should().Throw<ArgumentException>("a catch-up occurrence the trigger does not create");

        FluentActions.Invoking(() => new MissedInstants(Three, Three, 0, 0, null)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three.AddHours(-1), 2, 0, null)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three.AddHours(1), 1, 0, null)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three, 1, 2, RecurringMissDropReason.Paused)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three, 1, 1, null)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three, 1, 0, RecurringMissDropReason.Paused)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new MissedInstants(Three, Three, 1, 1, (RecurringMissDropReason)9)).Should().Throw<ArgumentException>();
    }

    /// <summary>An Active runtime job of PlainJob, hourly, with overlap Skip, next due at <paramref name="nextRunAt"/>.</summary>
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
}
