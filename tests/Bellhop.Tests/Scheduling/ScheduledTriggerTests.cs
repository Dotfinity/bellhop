using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The scheduled trigger on worker nodes over one in-memory store whose clock the test sets: when it writes, what one
/// write does, what keeps it from writing, how several nodes, a failing store, a restart and a clock that jumps leave it.
/// </summary>
public sealed class ScheduledTriggerTests
{
    private const string Job = "nightly-cleanup";

    private static readonly DateTimeOffset Three = At(2026, 11, 10, 3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "REQ-221")]
    public async Task ATriggerAtItsInstant_MovesTheNextRunToTheNextOccurrenceAfterNow_AndCreatesTheOccurrence_InOneWrite()
    {
        await using var scheduler = await Schedulers.StartAsync(Three.AddMinutes(-1));
        var read = await scheduler.AddAsync(Job, "0 3 * * *", Three);

        await scheduler.PollAtAsync(Three.AddSeconds(1));

        var stored = (await scheduler.RecurringAsync(Job))!;
        stored.NextRunAt.Should().Be(Three.AddDays(1));
        var occurrence = (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle().Subject;
        (occurrence.ScheduledFor, occurrence.State).Should().Be((Three, RecurringOccurrenceState.Started));
        var landed = scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == Job && w.Landed).Should().ContainSingle().Subject;
        (landed.Write.IsTrigger, landed.Write.Read.Version, landed.Write.Occurrences.Count).Should().Be((true, read.Version, 1));
        scheduler.Logged("RecurringOccurrenceStarted", Job).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-105")]
    public async Task NothingIsWritten_UntilTheStoresClockReachesTheNextRun_WhateverTheNodesClockSays()
    {
        await using var scheduler = await Schedulers.StartAsync(Three.AddMinutes(-1));
        await scheduler.AddAsync(Job, "0 3 * * *", Three);
        scheduler.Node.Clock.Advance(TimeSpan.FromDays(3));

        await scheduler.PollAtAsync(Three.AddTicks(-1));

        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == Job).Should().BeEmpty();
        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three);
    }

    [Theory]
    [Trait("Req", "INV-201")]
    [Trait("Req", "SCN-202")]
    [Trait("Req", "REQ-214")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Orphaned)]
    public async Task APausedOrOrphanedJob_GetsNoOccurrenceOnSchedule_HoweverManyInstantsPass(RecurringJobState state)
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 2));
        await scheduler.AddAsync(Job, "0 3 * * *", Three);
        await scheduler.Store.EditDirectlyAsync(Job, j => j with { State = state, StateBeforeOrphan = state == RecurringJobState.Orphaned ? j.State : null });

        foreach (var poll in new[] { Three, Three.AddSeconds(30), Three.AddDays(1), Three.AddDays(7) })
        {
            await scheduler.PollAtAsync(poll);
        }

        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == Job).Should().BeEmpty("the trigger never even writes");
        (await scheduler.MissesAsync(Job)).Should().BeEmpty("instants that fall due while it is stopped are not missed");
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    public async Task WhileMaintenanceIsOn_NothingIsTriggered_AndWhenItEnds_TheInstantsMissedMeanwhileGoThroughTheMisfirePolicy()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 2, 30));
        await scheduler.AddAsync(Job, "0 * * * *", Three, MisfirePolicy.RunOnce);
        scheduler.StoreClock.Now = At(2026, 11, 10, 2, 59);
        await scheduler.Store.SetMaintenanceAsync(true, Ct);

        foreach (var poll in new[] { Three.AddSeconds(1), At(2026, 11, 10, 4, 0, 30), At(2026, 11, 10, 5, 5) })
        {
            await scheduler.PollAtAsync(poll);
        }

        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three, "no trigger advances nextRunAt while maintenance is on");
        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == Job).Should().BeEmpty();

        scheduler.StoreClock.Now = At(2026, 11, 10, 5, 10);
        await scheduler.Store.SetMaintenanceAsync(false, Ct);
        await scheduler.RunTriggersAsync();

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((Three, At(2026, 11, 10, 5), 3L), "unlike a pause, nothing is dropped");
        scheduler.Logged("RecurringMissCaughtUp", Job).Should().ContainSingle();
        scheduler.MissedOf(Job).Should().ContainSingle();
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "INV-207")]
    public async Task WhenMaintenanceEndsWithinMisfireThresholdOfTheNewestInstant_ThatInstantIsOnTime()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 2, 30));
        await scheduler.AddAsync(Job, "0 * * * *", Three, MisfirePolicy.Skip);
        await scheduler.Store.SetMaintenanceAsync(true, Ct);
        await scheduler.PollAtAsync(At(2026, 11, 10, 4, 30));

        scheduler.StoreClock.Now = At(2026, 11, 10, 5, 0, 40);
        await scheduler.Store.SetMaintenanceAsync(false, Ct);
        await scheduler.RunTriggersAsync();

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal([At(2026, 11, 10, 5)], "05:00 is 40 s late, which is on time");
        (await scheduler.MissesAsync(Job)).Should().ContainSingle().Which.LastMissed.Should().Be(At(2026, 11, 10, 4));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "NFR-51")]
    [Trait("Req", "REQ-234")]
    public async Task AStoreThatFailsTheWrite_LeavesTheNextRunAndTheOccurrencesUnchanged_IsLogged_AndTheFirstPollAfterItIsBackTriggers()
    {
        await using var scheduler = await Schedulers.StartAsync(Three.AddMinutes(-1));
        await scheduler.AddAsync(Job, "0 * * * *", Three, MisfirePolicy.RunOnce);
        var store = scheduler.Node.Store;
        store.RecurringWriteFailure = new TimeoutException("the store did not answer");

        await scheduler.PollAtAsync(Three.AddSeconds(1));
        await scheduler.PollAtAsync(Three.AddSeconds(30));

        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three);
        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        var failed = scheduler.Node.Logged("RecurringTriggerFailed").Should().ContainSingle("then one a minute while it lasts").Subject;
        (failed.Level, failed.EventId.Id).Should().Be((LogLevel.Warning, 2132));
        failed.Exception!.ToString().Should().Contain($"could not trigger the recurring job \"{Job}\": the store did not answer");
        scheduler.Node.Logged("RecurringTriggerStillFailing").Should().NotBeEmpty().And.AllSatisfy(e => e.EventId.Id.Should().Be(2133));

        store.RecurringWriteFailure = null;
        await scheduler.PollAtAsync(Three.AddMinutes(5));

        var occurrence = (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle().Subject;
        occurrence.ScheduledFor.Should().Be(Three);
        (await scheduler.MissesAsync(Job)).Should().ContainSingle("judged when the store was back, 03:00 was five minutes late");
        scheduler.Node.Logged("RecurringTriggerRecovered").Should().ContainSingle().Which.EventId.Id.Should().Be(2134);
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-216")]
    public async Task AWriteWhoseAnswerWasLost_StillLanded_SoNoLaterPollCreatesASecondOccurrence()
    {
        await using var scheduler = await Schedulers.StartAsync(Three.AddMinutes(-1));
        await scheduler.AddAsync(Job, "0 * * * *", Three);
        scheduler.Node.Store.RecurringWriteAnswerLost = new TimeoutException("the answer was lost");

        await scheduler.PollAtAsync(Three.AddSeconds(1));
        scheduler.Node.Store.RecurringWriteAnswerLost = null;
        await scheduler.PollAtAsync(Three.AddSeconds(30));

        (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle("the write that landed moved nextRunAt and created the occurrence together");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three.AddHours(1));
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    public async Task SeveralNodesPollingAtOnce_OverManyInstantsAndEveryPolicy_CreateAtMostOneOccurrencePerInstant_AndOnlyTheWinnerReports()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 0, 30), nodes: 3);
        var policies = new[] { MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll };
        foreach (var policy in policies)
        {
            await scheduler.AddAsync($"hourly-{policy}", "0 * * * *", At(2026, 11, 10, 1), policy, OverlapPolicy.Allow, maxRunAll: policy == MisfirePolicy.RunAll ? 3 : 1);
        }

        var random = new Random(7);
        var now = At(2026, 11, 10, 1);
        for (var step = 0; step < 12; step++)
        {
            // Mostly on time; now and then late or after an outage of a few hours.
            now = now.AddHours(random.Next(3) == 0 ? random.Next(1, 4) : 1);
            await scheduler.PollAtAsync(now.AddSeconds(random.Next(3) == 0 ? random.Next(61, 900) : random.Next(0, 3)));
        }

        foreach (var policy in policies)
        {
            var name = $"hourly-{policy}";
            var occurrences = await scheduler.OccurrencesAsync(name);
            occurrences.Should().NotBeEmpty();
            occurrences.Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems($"{policy}: no instant gets a second occurrence");
            var started = scheduler.Logged("RecurringOccurrenceStarted", name);
            started.Should().HaveCount(occurrences.Count, $"{policy}: only the node whose write landed reports each occurrence");
            var misses = await scheduler.MissesAsync(name);
            scheduler.MissedOf(name).Select(e => e.Miss).Should().Equal(misses, $"{policy}: one event per record, from the node that wrote it");
            misses.SelectMany(m => Enumerable.Range(0, (int)m.MissedCount).Select(i => m.FirstMissed.AddHours(i)))
                .Should().OnlyHaveUniqueItems($"{policy}: no instant is recorded twice");
        }
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-216")]
    public async Task ANodeThatStopsAfterItsTriggerLanded_LeavesBothWritten_AndTheNodeThatTakesOverCreatesNoSecondOccurrence()
    {
        var storeClock = new ManualClock(Three.AddMinutes(-1));
        var memory = new InMemoryJobStore(storeClock);
        IJobStore store = memory;
        await store.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = Job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "0 * * * *", NextRunAt = Three,
        });
        await using (var first = await JobNode.StartAsync(memory, worker: true, claims: false))
        {
            storeClock.Now = Three.AddSeconds(1);
            await first.RunTriggersAsync();
        }

        (await store.GetOccurrencesAsync(Job, Ct)).Should().ContainSingle();
        (await store.RecurringAsync(Job))!.NextRunAt.Should().Be(Three.AddHours(1));

        await using var second = await JobNode.StartAsync(memory, worker: true, claims: false);
        storeClock.Now = Three.AddSeconds(30);
        await second.RunTriggersAsync();
        (await store.GetOccurrencesAsync(Job, Ct)).Should().ContainSingle("the 03:00 instant was triggered before the restart");

        storeClock.Now = Three.AddHours(1).AddSeconds(2);
        await second.RunTriggersAsync();
        (await store.GetOccurrencesAsync(Job, Ct)).Select(o => o.ScheduledFor).Should().Equal(Three, Three.AddHours(1));
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-216")]
    public async Task ANodeWithoutTheWorker_NeverTriggers()
    {
        var storeClock = new ManualClock(Three.AddMinutes(-1));
        var memory = new InMemoryJobStore(storeClock);
        await using var client = await JobNode.StartAsync(memory);
        await ((IJobStore)memory).AddDirectlyAsync(new RecurringJobRecord
        {
            Name = Job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "0 * * * *", NextRunAt = Three,
        });

        storeClock.Now = Three.AddHours(5);
        for (var i = 0; i < 20; i++)
        {
            client.Clock.Advance(client.PollInterval);
            await Task.Delay(1, Ct);
        }

        client.Store.DueReads.Should().Be(0);
        client.Host.Services.GetService<RecurringTriggerDuty>().Should().BeNull("only the worker registers the trigger");
        (await ((IJobStore)memory).GetOccurrencesAsync(Job, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-234")]
    public async Task AStoreClockThatJumpsBack_TriggersNothingTwice_AndOneThatJumpsForward_IsJudgedAsLate()
    {
        await using var scheduler = await Schedulers.StartAsync(Three.AddMinutes(-1));
        await scheduler.AddAsync(Job, "0 * * * *", Three, MisfirePolicy.RunOnce);
        await scheduler.PollAtAsync(Three.AddSeconds(1));

        await scheduler.PollAtAsync(Three.AddHours(-2));
        await scheduler.PollAtAsync(Three.AddSeconds(5));

        (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle("the clock went back and came again, but 03:00 was triggered");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three.AddHours(1));

        await scheduler.PollAtAsync(Three.AddDays(2).AddMinutes(10));

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(Three, Three.AddDays(2));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((Three.AddHours(1), Three.AddDays(2), 48L));
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Three.AddDays(2).AddHours(1));
    }

    [Theory]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [InlineData(0)]
    [InlineData(-7200)]
    [InlineData(86400)]
    public async Task APassWhoseWriteLanded_NamesTheJobsNextRun_AsTheNodesClockWillShowIt(int nodeAheadSeconds)
    {
        var storeNow = Three.AddSeconds(10);
        var store = new InMemoryJobStore(new ManualClock(storeNow));
        await store.AddDirectlyAsync(Runtime(Job, "0 * * * *", Three));
        var node = new FakeTimeProvider(storeNow.AddSeconds(nodeAheadSeconds));

        var pass = await new Release().Writers(store, time: node).Trigger.TriggerDueAsync(store, Ct);

        (await store.RecurringAsync(Job))!.NextRunAt.Should().Be(Three.AddHours(1));
        pass.Should().Be(
            new TriggerPass(RunAgain: false, NextDueAt: node.GetUtcNow() + (Three.AddHours(1) - storeNow)),
            "04:00 is 59 min 50 s after the store's time, whatever the node's clock reads");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public async Task APassThatWroteSeveralJobs_NamesTheEarliestNextRun()
    {
        var storeNow = Three.AddSeconds(10);
        var store = new InMemoryJobStore(new ManualClock(storeNow));
        await store.AddDirectlyAsync(Runtime("hourly", "0 * * * *", Three));
        await store.AddDirectlyAsync(Runtime("every-five-minutes", "*/5 * * * *", Three));
        await store.AddDirectlyAsync(Runtime("daily", "0 3 * * *", Three));
        var node = new FakeTimeProvider(storeNow);

        var pass = await new Release().Writers(store, time: node).Trigger.TriggerDueAsync(store, Ct);

        pass.Should().Be(new TriggerPass(RunAgain: false, NextDueAt: Three.AddMinutes(5)));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    public async Task APassThatReadsAJobDueByAStoreClockThatThenWentBack_WritesNothing_AndNamesItsNextRun()
    {
        var store = new InMemoryJobStore(new ManualClock(Three.AddSeconds(1)));
        await store.AddDirectlyAsync(Runtime(Job, "0 * * * *", Three));
        var behind = new ClockBehindStore(store, TimeSpan.FromSeconds(3));
        var node = new FakeTimeProvider(Three.AddSeconds(1));

        var pass = await new Release().Writers(behind, time: node).Trigger.TriggerDueAsync(behind, Ct);

        pass.Should().Be(new TriggerPass(RunAgain: false, NextDueAt: Three.AddSeconds(3)), "the store's clock read 02:59:58, 2 s before 03:00");
        (await store.RecurringAsync(Job))!.NextRunAt.Should().Be(Three);
        (await store.GetOccurrencesAsync(Job, Ct)).Should().BeEmpty();
    }

    public static TheoryData<string, bool> PassesThatNameNoNextRun() => new()
    {
        { "no job due", false },
        { "maintenance on", false },
        { "a lost write", true },
        { "a write that left instants due", true },
    };

    [Theory]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-210")]
    [Trait("Req", "INV-203")]
    [MemberData(nameof(PassesThatNameNoNextRun))]
    public async Task APassThatTriggeredNoJobToTheEnd_NamesNoNextRun(string pass, bool runAgain)
    {
        // A partial write needs more on-time instants due than one write takes: 1201 of a 1-second schedule.
        var storeNow = pass == "a write that left instants due" ? Three.AddSeconds(1200) : Three.AddSeconds(10);
        var memory = new InMemoryJobStore(new ManualClock(storeNow));
        var store = new ObservedStore(memory);
        await memory.AddDirectlyAsync(pass switch
        {
            "no job due" => Runtime(Job, "0 * * * *", Three.AddHours(1)),
            "a write that left instants due" => Runtime(Job, "* * * * * *", Three),
            _ => Runtime(Job, "0 * * * *", Three),
        });
        if (pass == "maintenance on")
        {
            await memory.SetMaintenanceAsync(true, Ct);
        }

        if (pass == "a lost write")
        {
            store.BeforeRecurringWrite = name => memory.EditDirectlyAsync(name, j => j with { MaxQueuedOccurrences = 2 });
        }

        var trigger = new Release().Writers(store, bellhop: new BellhopOptions { MisfireThreshold = TimeSpan.FromMinutes(30) }, time: new FakeTimeProvider(storeNow)).Trigger;

        (await trigger.TriggerDueAsync(store, Ct)).Should().Be(new TriggerPass(runAgain, NextDueAt: null));
    }

    private static RecurringJobRecord Runtime(string name, string schedule, DateTimeOffset nextRunAt) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = schedule,
        NextRunAt = nextRunAt,
    };
}
