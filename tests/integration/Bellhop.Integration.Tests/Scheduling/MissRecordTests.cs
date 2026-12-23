using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The writes other than a trigger that pass over instants an active job is overdue for: a pause, a removal, a schedule
/// change by an operator, at a node start or by a running release's code, and an orphaning. Each records the instants
/// as dropped by it, in its own write, logs it and raises the event; nothing else records a miss. The records are kept
/// as long as dead letters.
/// </summary>
public sealed class MissRecordTests
{
    private const string _job = "nightly-export";

    private static readonly DateTimeOffset _two = At(2026, 11, 10, 2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> OperatorWrites() => ["pause", "removal", "schedule change"];

    [Theory]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-227")]
    [MemberData(nameof(OperatorWrites))]
    public async Task AnOperatorsWrite_PassingOverAnInstantThatFellDueASecondAgo_RecordsItAsDroppedByThatWrite_LogsIt_AndRaisesTheEvent(string write)
    {
        var missed = new Schedulers.MissedEvents();
        await using var op = await RecurringOperator.StartAsync(At(2026, 11, 10, 1), b => Schedulers.RecordMisses(b, missed));
        await op.Manager.AddAsync<PlainJob>(_job, "0 2 * * *", ct: Ct);
        op.StoreClock.Now = _two.AddSeconds(1);

        await (write switch
        {
            "pause" => op.Manager.PauseAsync(_job, Ct),
            "removal" => op.Manager.RemoveAsync(_job, Ct),
            _ => (Task)op.Manager.AddOrUpdateAsync<PlainJob>(_job, "30 4 * * *", ct: Ct),
        });

        var reason = write switch
        {
            "pause" => RecurringMissDropReason.Paused,
            "removal" => RecurringMissDropReason.Removed,
            _ => RecurringMissDropReason.ScheduleChange,
        };
        var miss = (await op.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle(m => m.RecurringJobName == _job).Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy, miss.Occurrences.Count, miss.RecordedAt)
            .Should().Be((_two, _two, 1L, 1L, (RecurringMissDropReason?)reason, 0, _two.AddSeconds(1)));
        var log = op.Node.Logged("RecurringMissPassedOver").Should().ContainSingle().Subject;
        (log.Level, log.EventId.Id, log.Value("Write"), log.Value("DroppedBy")).Should().Be((LogLevel.Warning, 2131, write, reason));
        var raised = missed.All.Should().ContainSingle().Subject;
        (raised.RecurringJobName, raised.Miss, raised.Node).Should().Be((_job, miss, op.Node.Id));
        (await op.Store.AllOccurrencesAsync(_job, Ct)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-212")]
    [MemberData(nameof(OperatorWrites))]
    public async Task AnOperatorsWrite_PassingOverSeveralInstantsOfAOneSecondSchedule_RecordsEveryOne_ThoughEachIsWithinTheThreshold(string write)
    {
        // Only a trigger runs on-time instants; a write that passes over them runs none, so each is missed.
        await using var op = await RecurringOperator.StartAsync(_two.AddSeconds(-0.5));
        await op.Manager.AddAsync<PlainJob>(_job, "* * * * * *", ct: Ct);
        op.StoreClock.Now = _two.AddSeconds(5.5);

        await (write switch
        {
            "pause" => op.Manager.PauseAsync(_job, Ct),
            "removal" => op.Manager.RemoveAsync(_job, Ct),
            _ => (Task)op.Manager.AddOrUpdateAsync<PlainJob>(_job, "30 4 * * *", ct: Ct),
        });

        var miss = (await op.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle(m => m.RecurringJobName == _job).Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be((_two, _two.AddSeconds(5), 6L, 6L));
        op.Node.Logged("RecurringMissPassedOver").Should().ContainSingle().Which.Value("MissedCount").Should().Be(6L);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-214")]
    public async Task APauseAfterAnOutage_RecordsEveryInstantItPassesOver_AsOneRecord()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 11, 10, 1));
        await op.Manager.AddAsync<PlainJob>(_job, "0 * * * *", ct: Ct);
        op.StoreClock.Now = At(2026, 11, 10, 5, 10);

        await op.Manager.PauseAsync(_job, Ct);

        var miss = (await op.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be((_two, At(2026, 11, 10, 5), 4L, 4L));
    }

    public static TheoryData<string> WritesThatRecordNothing() =>
        ["pause before the instant", "edit keeping the schedule", "resume", "removal of a paused job", "pause of a paused job"];

    [Theory]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-215")]
    [MemberData(nameof(WritesThatRecordNothing))]
    public async Task AWriteThatPassesOverNoInstantOfAnActiveJob_RecordsNothing(string write)
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 11, 10, 1));
        await op.Manager.AddAsync<PlainJob>(_job, "0 2 * * *", ct: Ct);
        if (write is "resume" or "removal of a paused job" or "pause of a paused job")
        {
            await op.Manager.PauseAsync(_job, Ct);
        }

        op.StoreClock.Now = write == "pause before the instant" ? _two.AddTicks(-1) : At(2026, 11, 12, 5);
        await (write switch
        {
            "edit keeping the schedule" => (Task)op.Manager.AddOrUpdateAsync(_job, "0 2 * * *", new PlainJob("ops", 2), ct: Ct),
            "resume" => op.Manager.ResumeAsync(_job, Ct),
            "removal of a paused job" => op.Manager.RemoveAsync(_job, Ct),
            _ => op.Manager.PauseAsync(_job, Ct),
        });

        (await op.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        op.Node.Logged("RecurringMissPassedOver").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "NFR-51")]
    public async Task APauseOnANodeThatCannotEvaluateTheSchedule_RecordsTheOverdueNextRun_AndLogsWhy()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 11, 10, 1));
        await op.Memory.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = _job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "business days at 02:00", NextRunAt = _two,
        });
        op.StoreClock.Now = _two.AddHours(3);

        await op.Manager.PauseAsync(_job, Ct);

        (await op.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.MissedCount.Should().Be(1, "only the overdue NextRunAt is known");
        op.Node.Logged("RecurringMissPassedOver").Should().ContainSingle().Which.Exception.Should().BeOfType<FormatException>();
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "INV-201")]
    public async Task InstantsThatFallDueWhileAJobIsPaused_AreNotMissed_AndAResumeRunsItFromNow()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1));
        await scheduler.AddAsync(_job, "0 * * * *", _two);
        await scheduler.Store.EditDirectlyAsync(_job, j => j with { State = RecurringJobState.Paused });
        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));
        var manager = scheduler.Node.Host.Services.GetRequiredService<IRecurringJobManager>();

        await manager.ResumeAsync(_job, Ct);
        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 30));

        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        (await scheduler.MissesAsync(_job)).Should().BeEmpty();
        scheduler.MissedOf(_job).Should().BeEmpty();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Theory]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [InlineData(OrphanPolicy.Orphan)]
    [InlineData(OrphanPolicy.Delete)]
    public async Task AnOrphaningOrARemovalByTheScheduler_OfAnActiveJobWithAnOverdueInstant_RecordsIt(OrphanPolicy policy)
    {
        var release = new Release((_job, Cron.Daily(2), null, new RecurringJobOptions { OrphanPolicy = policy }));
        var storeClock = new ManualClock(At(2026, 11, 10, 1));
        var store = new InMemoryJobStore(storeClock);
        await store.AddDirectlyAsync(release[_job].Create(storeClock.Now));
        storeClock.Now = _two.AddSeconds(1);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));

        await new Release().Reconciler(factory).ReconcilePassAsync(store, Ct);

        var miss = (await ((IJobStore)store).GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.MissedCount, miss.DroppedBy).Should().Be(
            (_two, 1L, (RecurringMissDropReason?)(policy == OrphanPolicy.Orphan ? RecurringMissDropReason.Orphaned : RecurringMissDropReason.Removed)));
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RecurringMissPassedOver").Which.EventId.Id.Should().Be(2131);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-227")]
    public async Task AScheduleChangeAtANodesStart_OfAnActiveJobWithAnOverdueInstant_RecordsItAsDroppedByTheScheduleChange()
    {
        var before = new Release((_job, Cron.Daily(2), null, null));
        var after = new Release((_job, Cron.Daily(4), null, null));
        var storeClock = new ManualClock(At(2026, 11, 10, 1));
        var store = new InMemoryJobStore(storeClock);
        await store.AddDirectlyAsync(before[_job].Create(storeClock.Now));
        storeClock.Now = _two.AddMinutes(3);

        await after.Reconciler().ReconcileAtStartAsync(store, Ct);

        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 4));
        var miss = (await ((IJobStore)store).GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.MissedCount, miss.DroppedBy).Should().Be((_two, 1L, (RecurringMissDropReason?)RecurringMissDropReason.ScheduleChange));
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-241")]
    public async Task AnUpdateToARunningReleasesCode_ThatChangesTheScheduleOfAnOverdueJob_RecordsIt()
    {
        var running = new Release((_job, Cron.Daily(4), null, null));
        var storeClock = new ManualClock(At(2026, 11, 10, 1));
        var store = new InMemoryJobStore(storeClock);
        await store.AddDirectlyAsync(new Release((_job, Cron.Daily(2), null, null))[_job].Create(storeClock.Now) with { DefinitionHash = "a-release-no-node-runs" });
        storeClock.Now = _two.AddMinutes(3);

        await running.Reconciler().ReconcilePassAsync(store, Ct);

        (await store.RecurringAsync(_job))!.DefinitionHash.Should().Be(running.HashOf(_job));
        (await ((IJobStore)store).GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.DroppedBy.Should().Be(RecurringMissDropReason.ScheduleChange);
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-206")]
    public async Task ARestore_RecordsNothing_ForTheInstantsThatFellDueWhileTheJobWasOrphaned()
    {
        var release = new Release((_job, Cron.Daily(2), null, null));
        var storeClock = new ManualClock(At(2026, 11, 10, 1));
        var store = new InMemoryJobStore(storeClock);
        await store.AddDirectlyAsync(release[_job].Create(storeClock.Now) with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active });
        storeClock.Now = At(2026, 11, 12, 5);

        await release.Reconciler().ReconcilePassAsync(store, Ct);

        (await store.RecurringAsync(_job))!.State.Should().Be(RecurringJobState.Active);
        (await ((IJobStore)store).GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-104")]
    public async Task RetentionCleanup_KeepsARecordAsLongAsADeadLetter_AlsoAfterItsJobWasRemoved_AndThenRemovesIt()
    {
        var storeClock = new ManualClock(At(2026, 11, 10, 1));
        var memory = new InMemoryJobStore(storeClock);
        IJobStore store = memory;
        var read = await store.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = _job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "0 2 * * *", NextRunAt = _two,
        });
        storeClock.Now = _two.AddSeconds(1);
        await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, missed: new MissedInstants(_two, _two, 1, 1, RecurringMissDropReason.Removed)), "operator", Ct);
        await using var node = await JobNode.StartAsync(memory, worker: true, claims: false);

        storeClock.Now = _two.AddSeconds(1) + TimeSpan.FromDays(30);
        await RunCleanupAsync(node);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle(m => m.RecurringJobName == _job, "it is kept 30 days, as a dead letter is");

        storeClock.Now += TimeSpan.FromSeconds(1);
        await RunCleanupAsync(node);
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().NotContain(m => m.RecurringJobName == _job);
        var removed = node.Logged("RecurringMissesRemoved").Should().ContainSingle().Subject;
        (removed.Level, removed.EventId.Id, removed.Value("Removed")).Should().Be((LogLevel.Information, 2139, 1));
    }

    /// <summary>Runs retention cleanup until a whole run, misses included, began after this call did.</summary>
    private static Task RunCleanupAsync(JobNode node)
    {
        var before = node.Store.CleanupCalls;
        return Eventually.Async(() => node.Store.CleanupCalls >= before + 2, "the node ran retention cleanup", () => node.Clock.Advance(RetentionCleanupDuty.Interval));
    }
}
