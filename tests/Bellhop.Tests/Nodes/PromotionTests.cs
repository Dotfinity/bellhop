using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Nodes;

public sealed class PromotionTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task ScheduledJob_IsEnqueued_OnceTheStoresClockHasPassedItsTime()
    {
        var storeClock = new ManualClock(T);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: T, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(5), ct: Ct)).JobId;

        storeClock.Now = T.AddMinutes(5).AddTicks(1);
        await node.RunPromotionAsync();

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, T.AddMinutes(5)), "scheduledAt still records the time it was scheduled for");
        job.Name.Should().Be("PlainJob");
        node.Logged("JobsPromoted").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task ScheduledJob_IsDue_WhenTheStoresClockReachesItsTimeExactly()
    {
        var storeClock = new ManualClock(T);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: T, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(5), ct: Ct)).JobId;

        storeClock.Now = T.AddMinutes(5);
        await node.RunPromotionAsync();

        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    public async Task ScheduledJob_StaysScheduled_WhileOnlyTheNodesClockHasPassedItsTime()
    {
        var storeClock = new ManualClock(T);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: T, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(5), ct: Ct)).JobId;

        node.Clock.Advance(TimeSpan.FromHours(2));
        storeClock.Now = T.AddMinutes(4);
        await node.RunPromotionAsync();

        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Scheduled);
        node.Logged("JobsPromoted").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-115")]
    public async Task FailedJob_IsEnqueued_OnceItsRetryAtHasPassed()
    {
        var storeClock = new ManualClock(T);
        var store = new InMemoryJobStore(storeClock);
        var due = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: T.AddMinutes(1));
        var later = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: T.AddHours(1));
        await using var node = await JobNode.StartAsync(store, worker: true, clock: T, claims: false);

        storeClock.Now = T.AddMinutes(2);
        await node.RunPromotionAsync();

        var promoted = await store.GetJobAsync(due, Ct);
        (promoted!.State, promoted.RetryAt).Should().Be((JobState.Enqueued, (DateTimeOffset?)null));
        (await store.GetJobAsync(later, Ct))!.State.Should().Be(JobState.Failed);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public async Task FullBatch_IsFollowedByAnotherPassAtOnce_WithoutWaitingForThePollInterval()
    {
        var storeClock = new ManualClock(T);
        var store = new InMemoryJobStore(storeClock);
        var ids = Enumerable.Range(0, PromotionDuty.BatchSize + 5)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: T))
            .ToList();
        await using var node = await JobNode.StartAsync(store, worker: true, clock: T, claims: false);

        await Eventually.Async(() => node.Logged("JobsPromoted").Count == 2, "both batches were promoted");

        node.Clock.GetUtcNow().Should().Be(T, "the node's clock never moved");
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
        var storeClock = new ManualClock(T);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = await JobNode.StartAsync(store, worker: false, clock: T);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(5), ct: Ct)).JobId;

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
            var storeClock = new ManualClock(T);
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
                    nodes.Add((await JobNode.StartAsync(new ObservedStore(shared), worker, client, clock: T, claims: false), worker));
                }

                var scheduler = nodes.FirstOrDefault(n => n.Worker || n.Node.Host.Services.GetService(typeof(IJobClient)) is not null).Node;
                var scheduled = scheduler is null ? null : (await scheduler.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(1), ct: Ct)).JobId;
                storeClock.Now = T.AddHours(1);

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
        var storeClock = new ManualClock(T);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        var node = JobNode.Create(store, worker: true, clock: T, claims: false);
        var statesSeen = new ConcurrentQueue<string>();
        store.OnPromote = () => statesSeen.Enqueue(node.Host.Node().State.ToString());
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await node.RunPromotionAsync();
            statesSeen.Should().OnlyContain(state => state == nameof(NodeState.Running));

            await node.Host.StopAsync(Ct);
            var afterStop = store.PromoteCalls;
            storeClock.Now = T.AddDays(1);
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
        var storeClock = new ManualClock(T);
        var store = new ObservedStore(new InMemoryJobStore(storeClock)) { PromoteFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true, clock: T, claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(1), ct: Ct)).JobId;
        storeClock.Now = T.AddMinutes(2);

        await node.RunPromotionAsync();

        var warnings = node.Logged("PromotionFailed");
        warnings.Should().HaveCountLessThanOrEqualTo(
            (int)((node.Clock.GetUtcNow() - T) / PromotionDuty.RepeatedWarningInterval) + 1, "repeats within a minute are not warnings");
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
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(T))) { PromoteFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true, clock: T, claims: false);

        while (node.Clock.GetUtcNow() < T.AddMinutes(5))
        {
            await node.RunPromotionAsync();
        }

        var elapsed = node.Clock.GetUtcNow() - T;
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
        var storeClock = new ManualClock(T);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, clock: T, claims: false);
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
        var storeClock = new ManualClock(T);
        var store = new InMemoryJobStore(storeClock);
        var random = new Random(7);
        var due = new HashSet<JobId>();
        var notDue = new HashSet<JobId>();
        for (var i = 0; i < 4_000; i++)
        {
            var isFailed = i % 2 == 0;
            var at = T.AddSeconds(random.Next(-3_600, 600));
            var id = store.InsertForTest(
                new NewJob("PlainJob", "{}", "default"),
                isFailed ? JobState.Failed : JobState.Scheduled,
                scheduledAt: isFailed ? null : at,
                retryAt: isFailed ? at : null);
            (at <= T ? due : notDue).Add(id);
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
        var storeClock = new ManualClock(T);
        var store = new InMemoryJobStore(storeClock);
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                nodes.Add(await JobNode.StartAsync(new ObservedStore(store), worker: true, clock: T, claims: false));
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
        IJobStore store = new InMemoryJobStore(new ManualClock(T));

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
        var store = new InMemoryJobStore(new ManualClock(T));
        var late = store.InsertForTest(new NewJob("a", "{}", "default"), JobState.Scheduled, scheduledAt: T.AddMinutes(-1));
        var early = store.InsertForTest(new NewJob("a", "{}", "default"), JobState.Failed, retryAt: T.AddMinutes(-10));

        (await store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().Equal(early);
        (await store.PromoteDueJobsAsync(5, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().Equal(late);
        (await store.PromoteDueJobsAsync(5, TimeSpan.FromSeconds(1), "test-node", Ct)).Promoted.Should().BeEmpty();
    }
}
