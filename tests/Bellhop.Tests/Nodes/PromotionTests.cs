using System.Collections.Concurrent;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Nodes;

public sealed class PromotionTests
{
    private const string _payload = "{\"To\":\"ada@example.com\",\"Count\":1}";

    private static readonly DateTimeOffset _ = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan _poll = TimeSpan.FromSeconds(1);

    // How late after its due instant a pass wakes for a job it was told of: the wait is rounded up to whole milliseconds
    // and one more, so a timer that drops part of a millisecond cannot wake before the instant.
    private static readonly TimeSpan _wakeBound = TimeSpan.FromMilliseconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task ScheduledJob_IsEnqueued_OnceTheStoresClockHasPassedItsTime()
    {
        var storeClock = new ManualClock(_);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: _, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(5), ct: Ct)).JobId;

        storeClock.Now = _.AddMinutes(5).AddTicks(1);
        await node.RunPromotionAsync();

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, _.AddMinutes(5)), "scheduledAt still records the time it was scheduled for");
        job.Name.Should().Be("PlainJob");
        node.Logged("JobsPromoted").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task ScheduledJob_IsDue_WhenTheStoresClockReachesItsTimeExactly()
    {
        var storeClock = new ManualClock(_);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: _, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(5), ct: Ct)).JobId;

        storeClock.Now = _.AddMinutes(5);
        await node.RunPromotionAsync();

        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    public async Task ScheduledJob_StaysScheduled_WhileOnlyTheNodesClockHasPassedItsTime()
    {
        var storeClock = new ManualClock(_);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: _, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(5), ct: Ct)).JobId;

        node.Clock.Advance(TimeSpan.FromHours(2));
        storeClock.Now = _.AddMinutes(4);
        await node.RunPromotionAsync();

        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Scheduled);
        node.Logged("JobsPromoted").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-115")]
    public async Task FailedJob_IsEnqueued_OnceItsRetryAtHasPassed()
    {
        var storeClock = new ManualClock(_);
        var store = new InMemoryJobStore(storeClock);
        var due = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: _.AddMinutes(1));
        var later = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: _.AddHours(1));
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, claims: false);

        storeClock.Now = _.AddMinutes(2);
        await node.RunPromotionAsync();

        var promoted = await store.GetJobAsync(due, Ct);
        (promoted!.State, promoted.RetryAt).Should().Be((JobState.Enqueued, (DateTimeOffset?)null));
        (await store.GetJobAsync(later, Ct))!.State.Should().Be(JobState.Failed);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task FullBatch_IsFollowedByAnotherPassAtOnce_WithoutWaitingForThePollInterval()
    {
        var storeClock = new ManualClock(_);
        var store = new InMemoryJobStore(storeClock);
        var ids = Enumerable.Range(0, PromotionDuty.BatchSize + 5)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: PromotionTests._))
            .ToList();
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, claims: false);

        await Eventually.Async(() => node.Logged("JobsPromoted").Count == 2, "both batches were promoted");

        node.Clock.GetUtcNow().Should().Be(_, "the node's clock never moved");
        foreach (var id in ids)
        {
            (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        }
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-122")]
    public async Task NodeWithoutTheWorker_PromotesNothing_HoweverFarTheClocksMove()
    {
        var storeClock = new ManualClock(_);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = await JobNode.StartAsync(store, worker: false, clock: _);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(5), ct: Ct)).JobId;

        for (var i = 0; i < 50; i++)
        {
            storeClock.Now = storeClock.Now.AddDays(30);
            node.Clock.Advance(TimeSpan.FromDays(30));
            await Task.Delay(2, Ct);
        }

        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Scheduled);
        store.PromoteCalls.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    public async Task BackgroundDuties_RunOnANode_ExactlyWhenTheWorkerIsRegisteredThere_ForRandomRegistrations()
    {
        await RandomCases.ForAllAsync(15, async random =>
        {
            var storeClock = new ManualClock(_);
            var shared = new InMemoryJobStore(storeClock);
            var nodes = new List<(JobNode Node, bool Worker)>();
            try
            {
                var count = random.Next(2, 5);
                for (var i = 0; i < count; i++)
                {
                    // Each node sees the shared store through its own counter.
                    var worker = random.Chance();
                    var client = worker || random.Chance();
                    nodes.Add((await JobNode.StartAsync(new ObservedStore(shared), worker, client, clock: _, claims: false), worker));
                }

                var scheduler = nodes.FirstOrDefault(n => n.Worker || n.Node.Host.Services.GetService(typeof(IJobClient)) is not null).Node;
                var scheduled = scheduler is null ? null : (await scheduler.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(1), ct: Ct)).JobId;
                storeClock.Now = _.AddHours(1);

                var workers = nodes.Where(n => n.Worker).Select(n => n.Node).ToList();
                if (workers.Count > 0)
                {
                    await JobNode.RunPromotionAsync(workers);
                }

                foreach (var (node, worker) in nodes)
                {
                    node.Clock.Advance(TimeSpan.FromHours(1));
                    if (worker)
                    {
                        node.Store.PromoteCalls.Should().BeGreaterThan(0);
                        await Eventually.Async(() => node.Store.CleanupCalls > 0, "the worker node ran retention cleanup");
                    }
                    else
                    {
                        node.Store.PromoteCalls.Should().Be(0, "a node without the worker runs no background duty");
                        node.Store.CleanupCalls.Should().Be(0, "nor retention cleanup");
                    }
                }

                if (scheduled is not null)
                {
                    (await shared.GetJobAsync(scheduled, Ct))!.State.Should().Be(workers.Count > 0 ? JobState.Enqueued : JobState.Scheduled);
                }
            }
            finally
            {
                foreach (var (node, _) in nodes)
                {
                    await node.DisposeAsync();
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-40")]
    public async Task Promotion_StartsOnlyOnceTheNodeIsRunning_AndStopsWithTheWorker()
    {
        var storeClock = new ManualClock(_);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        var node = JobNode.Create(store, worker: true, clock: _, claims: false);
        var statesSeen = new ConcurrentQueue<string>();
        store.OnPromote = () => statesSeen.Enqueue(node.Host.Node().State.ToString());
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await node.RunPromotionAsync();
            statesSeen.Should().OnlyContain(state => state == nameof(NodeState.Running));

            await node.Host.StopAsync(Ct);
            var afterStop = store.PromoteCalls;
            storeClock.Now = _.AddDays(1);
            for (var i = 0; i < 20; i++)
            {
                node.Clock.Advance(node.PollInterval);
                await Task.Delay(2, Ct);
            }

            store.PromoteCalls.Should().Be(afterStop, "the duty stops with the worker");
        }
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task FailingPromotion_IsLoggedWithItsEventId_AndRetriedAtTheNextInterval()
    {
        var failure = new IOException("connection reset");
        var storeClock = new ManualClock(_);
        var store = new ObservedStore(new InMemoryJobStore(storeClock)) { PromoteFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(1), ct: Ct)).JobId;
        storeClock.Now = _.AddMinutes(2);

        await node.RunPromotionAsync();

        var warnings = node.Logged("PromotionFailed");
        warnings.Should().HaveCountLessThanOrEqualTo(
            (int)((node.Clock.GetUtcNow() - _) / PromotionDuty.RepeatedWarningInterval) + 1, "repeats within a minute are not warnings");
        var first = warnings[0];
        first.EventId.Id.Should().Be(2011);
        first.Level.Should().Be(LogLevel.Warning);
        first.Exception.Should().BeSameAs(failure);
        first.Message.Should().Contain("failed passes in a row: 1").And.Contain("00:00:01");
        node.Logged("PromotionStillFailing").Should().NotBeEmpty("the next interval tried again")
            .And.AllSatisfy(entry =>
            {
                entry.EventId.Id.Should().Be(2012);
                entry.Level.Should().Be(LogLevel.Debug);
                entry.Exception.Should().BeSameAs(failure);
            });
        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Scheduled);

        store.PromoteFailure = null;
        await node.RunPromotionAsync();
        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "the duty keeps running after a failure");
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task StoreThatKeepsFailing_IsWarnedAboutOnceAMinute_AndItsRecoveryIsLogged()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(_))) { PromoteFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, claims: false);

        while (node.Clock.GetUtcNow() < _.AddMinutes(5))
        {
            await node.RunPromotionAsync();
        }

        var elapsed = node.Clock.GetUtcNow() - _;
        var warnings = node.Logged("PromotionFailed");
        warnings.Should().HaveCountGreaterThanOrEqualTo(2, "a failure that lasts is warned about again")
            .And.HaveCountLessThanOrEqualTo((int)(elapsed / PromotionDuty.RepeatedWarningInterval) + 1, "at most once a minute");
        warnings.Should().AllSatisfy(entry => entry.Level.Should().Be(LogLevel.Warning));
        warnings[1].Message.Should().NotContain("in a row: 1)", "the repeat counts every failed pass so far");
        node.Logged("PromotionStillFailing").Count.Should().BeGreaterThan(warnings.Count * 10, "one pass a second fails meanwhile");

        store.PromoteFailure = null;
        await node.RunPromotionAsync();
        var recovered = node.Logged("PromotionRecovered").Should().ContainSingle().Which;
        recovered.EventId.Id.Should().Be(2013);
        recovered.Level.Should().Be(LogLevel.Information);

        store.PromoteFailure = failure;
        await node.RunPromotionAsync();
        node.Logged("PromotionFailed").Should().HaveCount(warnings.Count + 1, "a new failure after the recovery warns at once")
            .And.Subject.Last().Message.Should().Contain("in a row: 1)");
    }

    [Fact]
    [Trait("Req", "INV-105")]
    [Trait("Req", "REQ-122")]
    public async Task EveryPromotionDecision_FollowsTheStoresClock_NeverTheNodes_ForRandomClockOffsets()
    {
        var storeClock = new ManualClock(_);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, claims: false);
        var disagreements = 0;

        await RandomCases.ForAllAsync(60, async random =>
        {
            var nodeNow = node.Clock.GetUtcNow();
            var storeNow = nodeNow.AddSeconds(random.Next(-36_000, 36_001));
            storeClock.Now = storeNow;
            var dueAt = storeNow.AddSeconds(random.Next(1, 3_600));
            var id = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: dueAt);

            // The store's clock moves to either side of the due time; the node's moves on by the passes alone.
            var later = dueAt.AddSeconds(random.Next(-1_800, 1_801));
            storeClock.Now = later < storeNow ? storeNow : later;
            await node.RunPromotionAsync();

            var dueByStore = dueAt <= storeClock.Now;
            if (dueByStore != (dueAt <= node.Clock.GetUtcNow()))
            {
                disagreements++;
            }

            (await store.GetJobAsync(id, Ct))!.State.Should().Be(
                dueByStore ? JobState.Enqueued : JobState.Scheduled,
                $"the job is due at {dueAt:O} and the store's time is {storeClock.Now:O}");
        });

        disagreements.Should().BeGreaterThan(10, "the clocks must often disagree for the property to say anything");
    }

    [Fact]
    [Trait("Req", "INV-115")]
    public async Task ConcurrentPromotions_MoveEachDueJobExactlyOnce_AndNeverCopyIt()
    {
        var storeClock = new ManualClock(_);
        var store = new InMemoryJobStore(storeClock);
        var random = new Random(7);
        var due = new HashSet<JobId>();
        var notDue = new HashSet<JobId>();
        for (var i = 0; i < 4_000; i++)
        {
            var isFailed = i % 2 == 0;
            var at = _.AddSeconds(random.Next(-3_600, 600));
            var id = store.InsertForTest(
                new NewJob("PlainJob", "{}", "default"),
                isFailed ? JobState.Failed : JobState.Scheduled,
                scheduledAt: isFailed ? null : at,
                retryAt: isFailed ? at : null);
            (at <= _ ? due : notDue).Add(id);
        }

        var promoted = new ConcurrentQueue<JobId>();
        using var start = new Barrier(16);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(worker => Task.Run(
            async () =>
            {
                var batches = new Random(worker);
                start.SignalAndWait(Ct);
                while (true)
                {
                    var moved = (await store.PromoteDueJobsAsync(batches.Next(1, 40), TimeSpan.FromSeconds(1), $"node-{worker}", Ct)).Promoted;
                    if (moved.Count == 0)
                    {
                        return;
                    }

                    foreach (var id in moved)
                    {
                        promoted.Enqueue(id);
                    }
                }
            },
            Ct)));

        // Set arithmetic, not structural equivalence, which compares every pair of thousands of ids.
        var ids = promoted.Select(id => id.Value).ToList();
        ids.Distinct(StringComparer.Ordinal).Count().Should().Be(ids.Count, "no job is promoted twice");
        ids.ToHashSet(StringComparer.Ordinal).SetEquals(due.Select(id => id.Value)).Should().BeTrue("exactly the due jobs are promoted");
        foreach (var id in due)
        {
            (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        }

        foreach (var id in notDue)
        {
            (await store.GetJobAsync(id, Ct))!.State.Should().BeOneOf(JobState.Scheduled, JobState.Failed);
        }

        (await store.GetJobAsync(Payloads.NthId(4_001), Ct)).Should().BeNull("promotion never copies a job");
    }

    [Fact]
    [Trait("Req", "INV-115")]
    public async Task SeveralWorkerNodes_PromotingAtOnceOverAndOver_PromoteEachDueJobExactlyOnce()
    {
        var storeClock = new ManualClock(_);
        var store = new InMemoryJobStore(storeClock);
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                nodes.Add(await JobNode.StartAsync(new ObservedStore(store), worker: true, clock: _, claims: false));
            }

            var all = new List<JobId>();
            for (var round = 1; round <= 5; round++)
            {
                var roundStart = storeClock.Now;
                for (var i = 0; i < 300; i++)
                {
                    var isFailed = i % 2 == 0;
                    var at = roundStart.AddSeconds(1 + (i % 50));
                    all.Add(store.InsertForTest(
                        new NewJob("PlainJob", "{}", "default"),
                        isFailed ? JobState.Failed : JobState.Scheduled,
                        scheduledAt: isFailed ? null : at,
                        retryAt: isFailed ? at : null));
                }

                storeClock.Now = roundStart.AddMinutes(1);
                await JobNode.RunPromotionAsync(nodes);

                foreach (var id in all)
                {
                    (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, $"round {round} has passed its due time");
                }
            }

            var promotions = nodes.SelectMany(n => n.Logged("JobsPromoted"))
                .Sum(entry => int.Parse(entry.Message.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture));
            promotions.Should().Be(all.Count, "each job left Scheduled or Failed exactly once across every node");
            nodes.Count(n => n.Logged("JobsPromoted").Count > 0).Should().BeGreaterThan(0);
            (await store.GetJobAsync(Payloads.NthId(all.Count + 1), Ct)).Should().BeNull("promotion never copies a job");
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
    [Trait("Req", "REQ-122")]
    public async Task PromoteDueJobs_RejectsANonPositiveBatch_AndHonoursCancellation()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(_));

        await FluentActions.Awaiting(() => store.PromoteDueJobsAsync(0, TimeSpan.FromSeconds(1), "test-node", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "test-node", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.CreateJobAsync(new NewJob("a", "{}", "default"), "test-node", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetJobAsync(Payloads.NthId(1), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull("a cancelled call changes nothing");
    }

    [Fact]
    [Trait("Req", "INV-115")]
    public async Task EarliestDueJobs_ArePromotedFirst()
    {
        var store = new InMemoryJobStore(new ManualClock(_));
        var late = store.InsertForTest(new NewJob("a", "{}", "default"), JobState.Scheduled, scheduledAt: _.AddMinutes(-1));
        var early = store.InsertForTest(new NewJob("a", "{}", "default"), JobState.Failed, retryAt: _.AddMinutes(-10));

        (await store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().Equal(early);
        (await store.PromoteDueJobsAsync(5, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().Equal(late);
        (await store.PromoteDueJobsAsync(5, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "NFR-6")]
    public async Task AJobDueBetweenTwoPasses_IsPromotedWithinTwoMillisecondsOfItsDueInstant_NotAtTheNextPass()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var due = _ + _poll + TimeSpan.FromMilliseconds(300);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: due);
        var (store, nodeClock, passes) = Observed(memory, storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);

        (await WakeAsync(node, storeClock)).Should().Be(_ + _poll, "the job was beyond the first pass's look-ahead, so it waited a whole PollInterval");
        memory.Job(id).State.Should().Be(JobState.Scheduled, "the job was not due at the second pass");
        var woke = await WakeAsync(node, storeClock);

        woke.Should().BeOnOrAfter(due).And.BeOnOrBefore(due + _wakeBound, "the second pass reported the job due in 300 ms, half a PollInterval before the next one");
        memory.Job(id).State.Should().Be(JobState.Enqueued);
        (await memory.GetJobHistoryAsync(id, Ct))![^1].Should().Match<JobTransition>(t => t.Reason == JobTransitionReason.Promoted && t.At >= due);
        passes.Select(p => p.Node).Should().Equal([_, _ + _poll, woke], "one pass at the start, one a PollInterval later, and one at the job's due instant");
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-38")]
    public async Task AJobDueBetweenTwoPasses_StartsWithinTwoMillisecondsOfItsDueInstant_WhenTheStorePushesNews()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var due = _ + _poll + TimeSpan.FromMilliseconds(300);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: due);
        var (store, nodeClock, _) = Observed(memory, storeClock);
        PushNewsOfPromotions(store);
        var claimedAt = new ConcurrentQueue<DateTimeOffset>();
        store.OnClaim = claimed =>
        {
            if (claimed?.Job.Id == id)
            {
                claimedAt.Enqueue(nodeClock.GetUtcNow());
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);
        await WakeAsync(node, storeClock);

        var woke = await WakeAsync(node, storeClock);
        await Eventually.Async(() => memory.Job(id).State == JobState.Succeeded, "the worker the promotion's news woke claimed and ran the job");

        claimedAt.Should().ContainSingle().Which.Should().Be(woke, "the store's news of the promotion, not a poll, made the claim")
            .And.BeOnOrAfter(due).And.BeOnOrBefore(due + _wakeBound);
        node.Clock.GetUtcNow().Should().Be(woke, "the node's clock did not move after the pass that promoted the job");
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "NFR-6")]
    public async Task AJobDueBetweenTwoPasses_WithoutNews_IsEnqueuedBeforeTheNextClaimPoll_SoItStartsWithinAPollIntervalOfItsDueInstant()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var due = _ + _poll + TimeSpan.FromMilliseconds(300);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: due);
        var (store, nodeClock, _) = Observed(memory, storeClock);
        var claimedAt = new ConcurrentQueue<DateTimeOffset>();
        store.OnClaim = claimed =>
        {
            if (claimed?.Job.Id == id)
            {
                claimedAt.Enqueue(nodeClock.GetUtcNow());
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);
        await WakeAsync(node, storeClock);
        await Eventually.Async(() => ClaimPolls(node).Any(p => p.StartedAt == _ + _poll), "the idle claim loop polled at the second pass and waits again");

        var promotedAt = await WakeAsync(node, storeClock);
        var nextPoll = ClaimPolls(node).Last(p => p.StartedAt == _ + _poll);

        promotedAt.Should().BeOnOrBefore(due + _wakeBound);
        memory.Job(id).State.Should().Be(JobState.Enqueued, "the job waits for the claim loop's poll, which no news cuts short");
        (nextPoll.StartedAt + nextPoll.DueTime).Should().BeAfter(promotedAt, "the job is enqueued before the claim poll that follows its due instant");
        claimedAt.Should().BeEmpty();

        storeClock.Now = nextPoll.StartedAt + nextPoll.DueTime;
        node.Clock.Advance(nextPoll.StartedAt + nextPoll.DueTime - node.Clock.GetUtcNow());
        await Eventually.Async(() => memory.Job(id).State == JobState.Succeeded, "the claim poll claimed and ran the job");

        claimedAt.Should().ContainSingle().Which.Should().Be(nextPoll.StartedAt + nextPoll.DueTime)
            .And.BeOnOrBefore(due + _poll, "promotion and the claim poll together start the job within a PollInterval of its due instant");
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "NFR-10")]
    public async Task JobsDueAFewMillisecondsApart_ArePromotedByPassesNoCloserThanTheFloor()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var first = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddMilliseconds(300));
        var second = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddMilliseconds(305));
        var (store, nodeClock, passes) = Observed(memory, storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);

        var firstWake = await WakeAsync(node, storeClock);
        (memory.Job(first).State, memory.Job(second).State).Should().Be((JobState.Enqueued, JobState.Scheduled));
        PromotionWaits(node)[^1].DueTime.Should().Be(PromotionDuty.MinimumWait, "the next job is due in 4 ms, sooner than the floor");
        var secondWake = await WakeAsync(node, storeClock);

        (secondWake - firstWake).Should().Be(PromotionDuty.MinimumWait);
        memory.Job(second).State.Should().Be(JobState.Enqueued);
        passes.Select(p => p.Node).Should().Equal([_, _.AddMilliseconds(301), _.AddMilliseconds(351)], "no pass came between the floor's two");
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleNode_PassesExactlyOncePerPollInterval_LookingOnePollIntervalAhead(bool jobsBeyondTheLookAhead)
    {
        var poll = TimeSpan.FromSeconds(2);
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        if (jobsBeyondTheLookAhead)
        {
            memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddHours(1));
            memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Failed, retryAt: _ + poll + poll + poll + poll + poll + poll + TimeSpan.FromTicks(1));
        }

        var (store, nodeClock, passes) = Observed(memory, storeClock);
        await using var node = await JobNode.StartAsync(
            store,
            worker: true,
            claims: false,
            configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:02" },
            nodeClock: nodeClock,
            nameTimerStarters: true);
        await PassesEndedAsync(node, 1);

        for (var i = 0; i < 5; i++)
        {
            await WakeAsync(node, storeClock);
        }

        passes.Select(p => p.Node).Should().Equal(Enumerable.Range(0, 6).Select(k => _ + (k * poll)), "an idle node reads the store once per PollInterval, as before");
        PromotionWaits(node).Select(w => w.DueTime).Should().AllBeEquivalentTo(poll);
        store.PromoteLookAheads.Should().AllBeEquivalentTo(poll).And.HaveCount(6);
        store.PromoteCalls.Should().Be(6);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "NFR-10")]
    public async Task AStoreClockBehindTheNodes_NeverHasAJobPromotedEarly_NorMakesTheDutySpin_AndPromotesItOnceItsClockPasses()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var due = _.AddMilliseconds(300);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: due);
        var (store, nodeClock, passes) = Observed(memory, storeClock);
        var promoted = new ConcurrentQueue<JobId>();
        store.OnPromoted = promotion =>
        {
            foreach (var moved in promotion.Promoted)
            {
                promoted.Enqueue(moved);
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);

        // The node wakes when the store said the job falls due, but the store's clock stays a tick short of it.
        while (node.Clock.GetUtcNow() < due + _poll)
        {
            await WakeAsync(node, storeClock, _ => due - TimeSpan.FromTicks(1));
            promoted.Should().BeEmpty("by the store's clock the job is not due yet");
        }

        var stalled = PromotionWaits(node).Skip(1).Select(w => w.DueTime).ToList();
        stalled.Should().NotBeEmpty().And.AllSatisfy(wait => wait.Should().BeGreaterThanOrEqualTo(PromotionDuty.MinimumWait, "a job a tick away never makes the duty pass without pause"));
        var elapsed = node.Clock.GetUtcNow() - _;
        store.PromoteCalls.Should().BeLessThanOrEqualTo(
            2 + (int)(elapsed / PromotionDuty.MinimumWait),
            "every pass after the first waits at least the floor, so the floor bounds how many fit in the time that passed");
        memory.Job(id).State.Should().Be(JobState.Scheduled);

        var woke = await WakeAsync(node, storeClock, _ => due);

        promoted.Should().Equal(id);
        (await memory.GetJobHistoryAsync(id, Ct))![^1].Should().Match<JobTransition>(t => t.Reason == JobTransitionReason.Promoted && t.At == due);
        passes.Last().Should().Be((woke, due));
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    public async Task AFailedPass_WaitsAWholePollInterval_ThoughAnEarlierPassReportedTheNextDueTime()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddMilliseconds(300));
        var (store, nodeClock, passes) = Observed(memory, storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);
        PromotionWaits(node)[^1].DueTime.Should().Be(TimeSpan.FromMilliseconds(301));

        store.PromoteFailure = new IOException("connection reset");
        var failedAt = await WakeAsync(node, storeClock);
        PromotionWaits(node)[^1].DueTime.Should().Be(_poll, "the failed pass learned no next due time");
        store.PromoteFailure = null;
        var retriedAt = await WakeAsync(node, storeClock);

        (retriedAt - failedAt).Should().Be(_poll);
        memory.Job(id).State.Should().Be(JobState.Enqueued);
        node.Logged("PromotionFailed").Should().ContainSingle();
        passes.Should().HaveCount(3);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public async Task AStoreThatAnswersAPromotionWithNoResult_FailsThePass_WhichWaitsAWholePollInterval()
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var id = memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddMilliseconds(300));
        var (store, nodeClock, _) = Observed(memory, storeClock);
        store.ChangePromotion = _ => null;
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);

        await PassesEndedAsync(node, 1);

        var failure = node.Logged("PromotionFailed").Should().ContainSingle().Which;
        failure.Level.Should().Be(LogLevel.Warning);
        failure.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain(nameof(ObservedStore)).And.Contain("returned no result from PromoteDueJobsAsync");
        PromotionWaits(node)[^1].DueTime.Should().Be(_poll, "the job due in 300 ms is not known from an answer the duty could not read");
        memory.Job(id).State.Should().Be(JobState.Scheduled);

        store.ChangePromotion = null;
        await WakeAsync(node, storeClock);
        memory.Job(id).State.Should().Be(JobState.Enqueued, "the duty goes on once the store answers");
    }

    [Theory]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileDueTimesAreDense_WaitingOccurrencesAreStartedOncePerPollInterval_NotOnEveryPass(bool failing)
    {
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        for (var k = 0; k < 60; k++)
        {
            memory.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Scheduled, scheduledAt: _.AddMilliseconds(300 + (50 * k)));
        }

        var (store, nodeClock, passes) = Observed(memory, storeClock);
        store.WaitingStartFailure = failing ? new IOException("connection reset") : null;
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);
        List<DateTimeOffset> started = store.WaitingStartCalls == 1 ? [_] : [];

        while (node.Clock.GetUtcNow() < _ + (3 * _poll))
        {
            var before = store.WaitingStartCalls;
            var woke = await WakeAsync(node, storeClock);
            if (store.WaitingStartCalls > before)
            {
                started.Add(woke);
            }
        }

        passes.Should().HaveCountGreaterThan(50, "a job falls due every 50 ms, so promotion passes at the floor");
        started.Should().HaveCountGreaterThanOrEqualTo(3).And.StartWith(_, "the first pass starts them");
        started.Zip(started.Skip(1), (earlier, later) => later - earlier).Should().AllSatisfy(gap => gap.Should()
            .BeGreaterThanOrEqualTo(_poll, failing ? "a failed step counts as run, so it is not retried on the next pass" : "a pass that comes sooner leaves them")
            .And.BeLessThan(_poll + PromotionDuty.MinimumWait, "the first pass once a PollInterval has passed starts them"));
        store.WaitingStartCalls.Should().Be(started.Count);
        if (failing)
        {
            node.Logged("WaitingOccurrencesStartFailed").Should().ContainSingle();
            node.Logged("PromotionFailed").Should().BeEmpty("the two steps fail apart");
        }
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    public async Task AnIdleNode_StartsWaitingOccurrencesOnEveryPass_ThoughItsTimerFiresJustBeforeAPollIntervalHasPassed()
    {
        var early = TimeSpan.FromMilliseconds(1);
        var storeClock = new ManualClock(_);
        var memory = new InMemoryJobStore(storeClock);
        var store = new ObservedStore(memory);
        var nodeClock = new EarlyTimerClock(_, early);
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, nodeClock: nodeClock, nameTimerStarters: true);
        await PassesEndedAsync(node, 1);

        for (var pass = 2; pass <= 6; pass++)
        {
            var (startedAt, dueTime) = PromotionWaits(node)[^1];
            dueTime.Should().Be(_poll, "an idle node waits a whole PollInterval");
            var firesAt = startedAt + dueTime - early;
            storeClock.Now = firesAt;
            node.Clock.Advance(firesAt - node.Clock.GetUtcNow());
            await PassesEndedAsync(node, pass);

            store.WaitingStartCalls.Should().Be(pass, "a whole PollInterval's wait starts them, though the clock shows a millisecond less since they last started");
        }
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-122")]
    public async Task AFullBatchOfWaitingOccurrences_IsFollowedByAnotherAtOnce_ThoughPromotionMovedNothing()
    {
        var storeClock = new ManualClock(_);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = await JobNode.StartAsync(
            store, worker: true, claims: false, clock: _, present: observed => new FullOccurrenceBatchOnce(observed), nameTimerStarters: true);

        await Eventually.Async(
            () => store.PromoteCalls == 2 && PromotionWaits(node).Count == 1,
            "the pass after the full batch ended and the duty waits for the next");

        store.WaitingStartCalls.Should().Be(2, "the pass that came at once after a full batch of them started more");
        PromotionWaits(node).Should().Equal([(_, _poll)], "neither pass waited, and nothing was left to start after the second");
        node.Clock.GetUtcNow().Should().Be(_);
    }

    /// <summary>
    /// The store a node sees, on a fake clock of its own at <see cref="_"/>, with the node's and the store's time of every
    /// promotion that reached it.
    /// </summary>
    private static (ObservedStore Store, FakeTimeProvider NodeClock, ConcurrentQueue<(DateTimeOffset Node, DateTimeOffset Store)> Passes) Observed(
        InMemoryJobStore memory, ManualClock storeClock)
    {
        var store = new ObservedStore(memory);
        var nodeClock = new FakeTimeProvider(_);
        var passes = new ConcurrentQueue<(DateTimeOffset Node, DateTimeOffset Store)>();
        store.OnPromote = () => passes.Enqueue((nodeClock.GetUtcNow(), storeClock.Now));
        return (store, nodeClock, passes);
    }

    /// <summary>
    /// Answers the claim loop's waits for work as a pushing store does: each one ends when a promotion moves jobs, and
    /// news that finds no wait is kept for the next, which ends at once.
    /// </summary>
    /// <remarks>
    /// The claim loop claims first and only then waits again, so a promotion can land between the two; without the kept
    /// news it would wait for a poll the fake clock never reaches.
    /// </remarks>
    private static void PushNewsOfPromotions(ObservedStore store)
    {
        var gate = new Lock();
        var waits = new List<(TaskCompletionSource News, CancellationToken Ct)>();
        var kept = false;
        store.WaitForWork = ct =>
        {
            lock (gate)
            {
                if (kept)
                {
                    kept = false;
                    return Task.CompletedTask;
                }

                var news = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waits.Add((news, ct));
                return news.Task.WaitAsync(ct);
            }
        };
        store.OnPromoted = promotion =>
        {
            if (promotion.Promoted.Count == 0)
            {
                return;
            }

            lock (gate)
            {
                // A wait the loop already gave up on, when its poll won, is no one listening.
                var heard = false;
                foreach (var (news, ct) in waits)
                {
                    heard |= !ct.IsCancellationRequested && news.TrySetResult();
                }

                waits.Clear();
                kept |= !heard;
            }
        };
    }

    /// <summary>A node's clock whose timers fire a little before they are due, as a coarse system timer's may.</summary>
    private sealed class EarlyTimerClock(DateTimeOffset start, TimeSpan early) : FakeTimeProvider(start)
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime > early ? dueTime - early : dueTime, period);
    }

    /// <summary>A store that answers its first start of waiting occurrences with a full batch of them.</summary>
    private sealed class FullOccurrenceBatchOnce(IJobStore inner) : ForwardingJobStore(inner)
    {
        private int _calls;

        public override async Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
        {
            var started = await base.StartWaitingOccurrencesAsync(maxCount, node, ct);
            if (Interlocked.Increment(ref _calls) > 1)
            {
                return started;
            }

            // Skipped occurrences are only logged, so the duty sees a full batch without jobs to report.
            return [.. Enumerable.Range(1, RecurringOccurrences.BatchSize).Select(id => new OccurrenceDecision(
                new RecurringOccurrence
                {
                    Id = id,
                    RecurringJobName = "nightly",
                    State = RecurringOccurrenceState.Skipped,
                    ScheduledFor = _,
                    SkipReason = RecurringOccurrenceSkipReason.Overlap,
                },
                null,
                []))];
        }
    }

    /// <summary>The waits the node's promotion duty started, one after each pass, oldest first.</summary>
    private static IReadOnlyList<(DateTimeOffset StartedAt, TimeSpan DueTime)> PromotionWaits(JobNode node) => node.Timers!.StartedBy(typeof(PromotionDuty));

    /// <summary>The polls the node's claim loop started waiting for while idle, oldest first.</summary>
    private static IReadOnlyList<(DateTimeOffset StartedAt, TimeSpan DueTime)> ClaimPolls(JobNode node) =>
        [.. node.Timers!.StartedBy(typeof(ClaimLoop)).Where(t => t.DueTime == node.PollInterval)];

    /// <summary>
    /// Waits until the duty has made <paramref name="passes"/> passes and started its wait after the last, so it stands
    /// still until the node's clock reaches that wait's end.
    /// </summary>
    private static Task PassesEndedAsync(JobNode node, int passes) =>
        Eventually.Async(
            () => node.Store.PromoteCalls == passes && PromotionWaits(node).Count == passes,
            $"promotion pass {passes} ended and the duty waits for the next");

    /// <summary>
    /// Moves the store's clock to <paramref name="storeAt"/> of the end of the duty's latest wait, that end itself when
    /// null, then the node's clock to that end, and waits for the pass it wakes to end. Returns when the pass woke, by the
    /// node's clock. The duty must stand still, as <see cref="PassesEndedAsync"/> leaves it.
    /// </summary>
    private static async Task<DateTimeOffset> WakeAsync(JobNode node, ManualClock storeClock, Func<DateTimeOffset, DateTimeOffset>? storeAt = null)
    {
        var passes = node.Store.PromoteCalls;
        await PassesEndedAsync(node, passes);
        var (startedAt, dueTime) = PromotionWaits(node)[^1];
        var wake = startedAt + dueTime;
        storeClock.Now = storeAt?.Invoke(wake) ?? wake;
        node.Clock.Advance(wake - node.Clock.GetUtcNow());
        await PassesEndedAsync(node, passes + 1);
        return wake;
    }
}
