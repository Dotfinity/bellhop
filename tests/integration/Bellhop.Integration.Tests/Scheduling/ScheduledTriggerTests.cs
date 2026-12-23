using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Nodes;
using Bellhop.Storage.Conformance.Checks;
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
    private const string _job = "nightly-cleanup";

    private static readonly DateTimeOffset _three = At(2026, 11, 10, 3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "REQ-221")]
    public async Task ATriggerAtItsInstant_MovesTheNextRunToTheNextOccurrenceAfterNow_AndCreatesTheOccurrence_InOneWrite()
    {
        await using var scheduler = await Schedulers.StartAsync(_three.AddMinutes(-1));
        var read = await scheduler.AddAsync(_job, "0 3 * * *", _three);

        await scheduler.PollAtAsync(_three.AddSeconds(1));

        var stored = (await scheduler.RecurringAsync(_job))!;
        stored.NextRunAt.Should().Be(_three.AddDays(1));
        var occurrence = (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle().Subject;
        (occurrence.ScheduledFor, occurrence.State).Should().Be((_three, RecurringOccurrenceState.Started));
        var landed = scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == _job && w.Landed).Should().ContainSingle().Subject;
        (landed.Write.IsTrigger, landed.Write.Read.Version, landed.Write.Occurrences.Count).Should().Be((true, read.Version, 1));
        scheduler.Logged("RecurringOccurrenceStarted", _job).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-105")]
    public async Task NothingIsWritten_UntilTheStoresClockReachesTheNextRun_WhateverTheNodesClockSays()
    {
        await using var scheduler = await Schedulers.StartAsync(_three.AddMinutes(-1));
        await scheduler.AddAsync(_job, "0 3 * * *", _three);
        scheduler.Node.Clock.Advance(TimeSpan.FromDays(3));

        await scheduler.PollAtAsync(_three.AddTicks(-1));

        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == _job).Should().BeEmpty();
        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three);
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
        await scheduler.AddAsync(_job, "0 3 * * *", _three);
        await scheduler.Store.EditDirectlyAsync(_job, j => j with { State = state, StateBeforeOrphan = state == RecurringJobState.Orphaned ? j.State : null });

        foreach (var poll in new[] { _three, _three.AddSeconds(30), _three.AddDays(1), _three.AddDays(7) })
        {
            await scheduler.PollAtAsync(poll);
        }

        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == _job).Should().BeEmpty("the trigger never even writes");
        (await scheduler.MissesAsync(_job)).Should().BeEmpty("instants that fall due while it is stopped are not missed");
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    public async Task WhileMaintenanceIsOn_NothingIsTriggered_AndWhenItEnds_TheInstantsMissedMeanwhileGoThroughTheMisfirePolicy()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 2, 30));
        await scheduler.AddAsync(_job, "0 * * * *", _three, MisfirePolicy.RunOnce);
        scheduler.StoreClock.Now = At(2026, 11, 10, 2, 59);
        await scheduler.Store.SetMaintenanceAsync(true, Ct);

        foreach (var poll in new[] { _three.AddSeconds(1), At(2026, 11, 10, 4, 0, 30), At(2026, 11, 10, 5, 5) })
        {
            await scheduler.PollAtAsync(poll);
        }

        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three, "no trigger advances nextRunAt while maintenance is on");
        scheduler.Node.Store.RecurringWrites.Where(w => w.Write.Read.Name == _job).Should().BeEmpty();

        scheduler.StoreClock.Now = At(2026, 11, 10, 5, 10);
        await scheduler.Store.SetMaintenanceAsync(false, Ct);
        await scheduler.RunTriggersAsync();

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((_three, At(2026, 11, 10, 5), 3L), "unlike a pause, nothing is dropped");
        scheduler.Logged("RecurringMissCaughtUp", _job).Should().ContainSingle();
        scheduler.MissedOf(_job).Should().ContainSingle();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "INV-210")]
    [Trait("Req", "INV-207")]
    public async Task WhenMaintenanceEndsWithinMisfireThresholdOfTheNewestInstant_ThatInstantIsOnTime()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 2, 30));
        await scheduler.AddAsync(_job, "0 * * * *", _three, MisfirePolicy.Skip);
        await scheduler.Store.SetMaintenanceAsync(true, Ct);
        await scheduler.PollAtAsync(At(2026, 11, 10, 4, 30));

        scheduler.StoreClock.Now = At(2026, 11, 10, 5, 0, 40);
        await scheduler.Store.SetMaintenanceAsync(false, Ct);
        await scheduler.RunTriggersAsync();

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal([At(2026, 11, 10, 5)], "05:00 is 40 s late, which is on time");
        (await scheduler.MissesAsync(_job)).Should().ContainSingle().Which.LastMissed.Should().Be(At(2026, 11, 10, 4));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "NFR-51")]
    [Trait("Req", "REQ-234")]
    public async Task AStoreThatFailsTheWrite_LeavesTheNextRunAndTheOccurrencesUnchanged_IsLogged_AndTheFirstPollAfterItIsBackTriggers()
    {
        await using var scheduler = await Schedulers.StartAsync(_three.AddMinutes(-1));
        await scheduler.AddAsync(_job, "0 * * * *", _three, MisfirePolicy.RunOnce);
        var store = scheduler.Node.Store;
        store.RecurringWriteFailure = new TimeoutException("the store did not answer");

        await scheduler.PollAtAsync(_three.AddSeconds(1));
        await scheduler.PollAtAsync(_three.AddSeconds(30));

        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three);
        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        var failed = scheduler.Node.Logged("RecurringTriggerFailed").Should().ContainSingle("then one a minute while it lasts").Subject;
        (failed.Level, failed.EventId.Id).Should().Be((LogLevel.Warning, 2132));
        failed.Exception!.ToString().Should().Contain($"could not trigger the recurring job \"{_job}\": the store did not answer");
        scheduler.Node.Logged("RecurringTriggerStillFailing").Should().NotBeEmpty().And.AllSatisfy(e => e.EventId.Id.Should().Be(2133));

        store.RecurringWriteFailure = null;
        await scheduler.PollAtAsync(_three.AddMinutes(5));

        var occurrence = (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle().Subject;
        occurrence.ScheduledFor.Should().Be(_three);
        (await scheduler.MissesAsync(_job)).Should().ContainSingle("judged when the store was back, 03:00 was five minutes late");
        scheduler.Node.Logged("RecurringTriggerRecovered").Should().ContainSingle().Which.EventId.Id.Should().Be(2134);
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-216")]
    public async Task AWriteWhoseAnswerWasLost_StillLanded_SoNoLaterPollCreatesASecondOccurrence()
    {
        await using var scheduler = await Schedulers.StartAsync(_three.AddMinutes(-1));
        await scheduler.AddAsync(_job, "0 * * * *", _three);
        scheduler.Node.Store.RecurringWriteAnswerLost = new TimeoutException("the answer was lost");

        await scheduler.PollAtAsync(_three.AddSeconds(1));
        scheduler.Node.Store.RecurringWriteAnswerLost = null;
        await scheduler.PollAtAsync(_three.AddSeconds(30));

        (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle("the write that landed moved nextRunAt and created the occurrence together");
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddHours(1));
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
        var storeClock = new ManualClock(_three.AddMinutes(-1));
        var memory = new InMemoryJobStore(storeClock);
        IJobStore store = memory;
        await store.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = _job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "0 * * * *", NextRunAt = _three,
        });
        await using (var first = await JobNode.StartAsync(memory, worker: true, claims: false))
        {
            storeClock.Now = _three.AddSeconds(1);
            await first.RunTriggersAsync();
        }

        (await store.AllOccurrencesAsync(_job, Ct)).Should().ContainSingle();
        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddHours(1));

        await using var second = await JobNode.StartAsync(memory, worker: true, claims: false);
        storeClock.Now = _three.AddSeconds(30);
        await second.RunTriggersAsync();
        (await store.AllOccurrencesAsync(_job, Ct)).Should().ContainSingle("the 03:00 instant was triggered before the restart");

        storeClock.Now = _three.AddHours(1).AddSeconds(2);
        await second.RunTriggersAsync();
        (await store.AllOccurrencesAsync(_job, Ct)).Select(o => o.ScheduledFor).Should().Equal(_three, _three.AddHours(1));
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-216")]
    public async Task ANodeWithoutTheWorker_NeverTriggers()
    {
        var storeClock = new ManualClock(_three.AddMinutes(-1));
        var memory = new InMemoryJobStore(storeClock);
        await using var client = await JobNode.StartAsync(memory);
        await ((IJobStore)memory).AddDirectlyAsync(new RecurringJobRecord
        {
            Name = _job, Origin = RecurringJobOrigin.Runtime, State = RecurringJobState.Active, JobName = "PlainJob", Schedule = "0 * * * *", NextRunAt = _three,
        });

        storeClock.Now = _three.AddHours(5);
        for (var i = 0; i < 20; i++)
        {
            client.Clock.Advance(client.PollInterval);
            await Task.Delay(1, Ct);
        }

        client.Store.DueReads.Should().Be(0);
        client.Host.Services.GetService<RecurringTriggerDuty>().Should().BeNull("only the worker registers the trigger");
        (await ((IJobStore)memory).AllOccurrencesAsync(_job, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-203")]
    [Trait("Req", "REQ-234")]
    public async Task AStoreClockThatJumpsBack_TriggersNothingTwice_AndOneThatJumpsForward_IsJudgedAsLate()
    {
        await using var scheduler = await Schedulers.StartAsync(_three.AddMinutes(-1));
        await scheduler.AddAsync(_job, "0 * * * *", _three, MisfirePolicy.RunOnce);
        await scheduler.PollAtAsync(_three.AddSeconds(1));

        await scheduler.PollAtAsync(_three.AddHours(-2));
        await scheduler.PollAtAsync(_three.AddSeconds(5));

        (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle("the clock went back and came again, but 03:00 was triggered");
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddHours(1));

        await scheduler.PollAtAsync(_three.AddDays(2).AddMinutes(10));

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(_three, _three.AddDays(2));
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((_three.AddHours(1), _three.AddDays(2), 48L));
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddDays(2).AddHours(1));
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-234")]
    public async Task AWriteThatLandsAfterTheOldestOnTimeInstantTurnedLate_IsRefused_AndTheRetryCountsThatInstantAsMissed()
    {
        // MisfireThreshold 40 s; at 03:00:35 the instants 03:00:00 to 03:00:30 are all on time, and the next is a minute
        // off, so the judgement holds until 03:00:00 turns late, a tick after 03:00:40.
        var storeClock = new ManualClock(_three.AddSeconds(35));
        var memory = new InMemoryJobStore(storeClock);
        await memory.AddDirectlyAsync(Runtime(_job, "0-30 * * * * *", _three));
        var store = new ObservedStore(memory);
        var slow = true;
        store.BeforeRecurringWrite = _ =>
        {
            if (slow)
            {
                slow = false;
                storeClock.Now = _three.AddSeconds(41);
            }

            return Task.CompletedTask;
        };
        var trigger = new Release().Writers(
            store, bellhop: new BellhopOptions { MisfireThreshold = TimeSpan.FromSeconds(40) }, time: new FakeTimeProvider(_three.AddSeconds(35))).Trigger;

        (await trigger.TriggerDueAsync(store, Ct)).RunAgain.Should().BeTrue("the write lost, so the job is read again");
        var refused = store.RecurringWrites.Should().ContainSingle().Subject;
        (refused.Landed, refused.Write.LandsBefore).Should().Be((false, (DateTimeOffset?)_three.AddSeconds(40).AddTicks(1)));
        (await store.AllOccurrencesAsync(_job, Ct)).Should().BeEmpty();

        await trigger.TriggerDueAsync(store, Ct);

        var occurrences = await store.AllOccurrencesAsync(_job, Ct);
        occurrences.Select(o => o.ScheduledFor).Should().Equal(
            Enumerable.Range(1, 30).Select(s => _three.AddSeconds(s)), "03:00:00 is 41 s late at the retry, and 03:00:01 still on time");
        var miss = (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be((_three, _three, 1L, 0L));
        miss.Occurrences.Should().Equal(occurrences[0]);
        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddMinutes(1));
    }

    [Theory]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [InlineData(0)]
    [InlineData(-7200)]
    [InlineData(86400)]
    public async Task APassWhoseWriteLanded_NamesTheJobsNextRun_AsTheNodesClockWillShowIt(int nodeAheadSeconds)
    {
        var storeNow = _three.AddSeconds(10);
        var store = new InMemoryJobStore(new ManualClock(storeNow));
        await store.AddDirectlyAsync(Runtime(_job, "0 * * * *", _three));
        var node = new FakeTimeProvider(storeNow.AddSeconds(nodeAheadSeconds));

        var pass = await new Release().Writers(store, time: node).Trigger.TriggerDueAsync(store, Ct);

        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_three.AddHours(1));
        pass.Should().Be(
            new TriggerPass(RunAgain: false, NextDueAt: node.GetUtcNow() + (_three.AddHours(1) - storeNow)),
            "04:00 is 59 min 50 s after the store's time, whatever the node's clock reads");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public async Task APassThatWroteSeveralJobs_NamesTheEarliestNextRun()
    {
        var storeNow = _three.AddSeconds(10);
        var store = new InMemoryJobStore(new ManualClock(storeNow));
        await store.AddDirectlyAsync(Runtime("hourly", "0 * * * *", _three));
        await store.AddDirectlyAsync(Runtime("every-five-minutes", "*/5 * * * *", _three));
        await store.AddDirectlyAsync(Runtime("daily", "0 3 * * *", _three));
        var node = new FakeTimeProvider(storeNow);

        var pass = await new Release().Writers(store, time: node).Trigger.TriggerDueAsync(store, Ct);

        pass.Should().Be(new TriggerPass(RunAgain: false, NextDueAt: _three.AddMinutes(5)));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    public async Task APassThatReadsAJobDueByAStoreClockThatThenWentBack_WritesNothing_AndNamesItsNextRun()
    {
        var store = new InMemoryJobStore(new ManualClock(_three.AddSeconds(1)));
        await store.AddDirectlyAsync(Runtime(_job, "0 * * * *", _three));
        var behind = new ClockBehindStore(store, TimeSpan.FromSeconds(3));
        var node = new FakeTimeProvider(_three.AddSeconds(1));

        var pass = await new Release().Writers(behind, time: node).Trigger.TriggerDueAsync(behind, Ct);

        pass.Should().Be(new TriggerPass(RunAgain: false, NextDueAt: _three.AddSeconds(3)), "the store's clock read 02:59:58, 2 s before 03:00");
        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_three);
        (await store.AllOccurrencesAsync(_job, Ct)).Should().BeEmpty();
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
        var storeNow = pass == "a write that left instants due" ? _three.AddSeconds(1200) : _three.AddSeconds(10);
        var memory = new InMemoryJobStore(new ManualClock(storeNow));
        var store = new ObservedStore(memory);
        await memory.AddDirectlyAsync(pass switch
        {
            "no job due" => Runtime(_job, "0 * * * *", _three.AddHours(1)),
            "a write that left instants due" => Runtime(_job, "* * * * * *", _three),
            _ => Runtime(_job, "0 * * * *", _three),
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

    [Theory]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "INV-210")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APassThatWritesNoJob_StillNamesTheNextRunOfAFastJobAnEarlierPassWrote(bool maintenance)
    {
        var (storeClock, node, store, trigger) = await FastJobAsync("*/2 * * * * *");
        (await trigger.TriggerDueAsync(store, Ct)).Should().Be(new TriggerPass(RunAgain: false, NextDueAt: _three.AddSeconds(2)));
        if (maintenance)
        {
            await store.AddDirectlyAsync(Runtime("hourly", "0 * * * *", _three.AddSeconds(1)));
            await store.SetMaintenanceAsync(true, Ct);
        }

        storeClock.Now = _three.AddSeconds(1);
        node.Advance(TimeSpan.FromSeconds(1));

        (await trigger.TriggerDueAsync(store, Ct)).Should().Be(
            new TriggerPass(RunAgain: false, NextDueAt: _three.AddSeconds(2)),
            maintenance ? "maintenance holds back every write, not the next instant" : "no job is due at 03:00:01, but the fast one is at 03:00:02");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public async Task ARememberedNextRun_IsForgottenOnceTheNodesClockReachesIt()
    {
        var (storeClock, node, store, trigger) = await FastJobAsync("*/2 * * * * *");
        await trigger.TriggerDueAsync(store, Ct);

        // The store's clock lags the node's, so at 03:00:02 by the node the job is not due yet.
        storeClock.Now = _three.AddSeconds(1);
        node.Advance(TimeSpan.FromSeconds(2));

        (await trigger.TriggerDueAsync(store, Ct)).Should().Be(
            new TriggerPass(RunAgain: false, NextDueAt: null), "a pass at or after the remembered time either wrote the job or found it not due");
    }

    [Theory]
    [Trait("Req", "REQ-216")]
    [InlineData("*/5 * * * * *", true)]
    [InlineData("*/6 * * * * *", false)]
    public async Task OnlyAJobWhoseNextRunIsWithinPollInterval_IsRemembered(string schedule, bool remembered)
    {
        var (storeClock, node, store, trigger) = await FastJobAsync(schedule);
        var next = (await trigger.TriggerDueAsync(store, Ct)).NextDueAt;
        storeClock.Now = _three.AddSeconds(1);
        node.Advance(TimeSpan.FromSeconds(1));

        var later = await trigger.TriggerDueAsync(store, Ct);

        next.Should().Be(_three.AddSeconds(remembered ? 5 : 6));
        later.NextDueAt.Should().Be(
            remembered ? next : null, "PollInterval is 5 s: a pass at most that late finds one instant of a slower job anyway");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    public async Task ALostWrite_ForgetsTheJobsRememberedNextRun()
    {
        var (storeClock, node, store, trigger) = await FastJobAsync("*/2 * * * * *");
        await trigger.TriggerDueAsync(store, Ct);
        storeClock.Now = _three.AddSeconds(2);
        node.Advance(TimeSpan.FromSeconds(1));
        var edited = false;
        store.BeforeRecurringWrite = async name =>
        {
            if (!edited)
            {
                edited = true;
                await store.EditDirectlyAsync(name, j => j with { MaxQueuedOccurrences = 2 });
            }
        };

        (await trigger.TriggerDueAsync(store, Ct)).Should().Be(
            new TriggerPass(RunAgain: true, NextDueAt: null), "the job is read again, and the next run this node wrote for it no longer holds");
        (await store.AllOccurrencesAsync(_job, Ct)).Select(o => o.ScheduledFor).Should().Equal(_three);
    }

    /// <summary>
    /// A trigger with PollInterval 5 s over a store that holds one job of <paramref name="schedule"/>, due at 03:00, with
    /// the store's and the node's clock both at 03:00.
    /// </summary>
    private static async Task<(ManualClock StoreClock, FakeTimeProvider Node, ObservedStore Store, RecurringTrigger Trigger)> FastJobAsync(string schedule)
    {
        var storeClock = new ManualClock(_three);
        var memory = new InMemoryJobStore(storeClock);
        await memory.AddDirectlyAsync(Runtime(_job, schedule, _three));
        var store = new ObservedStore(memory);
        var node = new FakeTimeProvider(_three);
        var trigger = new Release().Writers(store, bellhop: new BellhopOptions { PollInterval = TimeSpan.FromSeconds(5) }, time: node).Trigger;
        return (storeClock, node, store, trigger);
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
