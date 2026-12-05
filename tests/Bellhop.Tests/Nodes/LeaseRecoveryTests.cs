using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Queues;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// Worker nodes over one in-memory store taking back the jobs of a node that was cut off from it, with fake clocks.
/// A node is cut off by making all of its store calls fail.
/// </summary>
public sealed class LeaseRecoveryTests
{
    private static readonly TimeSpan _defaultLease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "REQ-10")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "INV-104")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-169")]
    [InlineData(null)]
    [InlineData(10)]
    public async Task JobOfANodeCutOffFromTheStore_RunsAgainOnAnotherNode_NoEarlierThanItsLeaseEnd_AndTheFirstRunCannotEndIt(int? leaseSeconds)
    {
        var lease = leaseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : _defaultLease;
        var configuration = leaseSeconds is null ? null : new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = $"00:00:{leaseSeconds:D2}" };
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB, eventsB) = (new WaitGate(), new WaitGate(), new EventLog());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gateA), configuration: configuration);
        try
        {
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");
            var leaseEnd = shared.Job(id).LeaseExpiresAt!.Value;
            leaseEnd.Should().Be(JobNode.Start + lease);
            a.Store.CutOff(new IOException("node A is cut off"));

            await using var b = await JobNode.StartAsync(
                shared, worker: true, configure: c => c.AddWaitJobs(gateB).AddObserver<RecordingObserver>(eventsB), configuration: configuration);
            storeClock.Now = leaseEnd;
            await b.RunRecoveryAsync();
            shared.Job(id).State.Should().Be(JobState.Processing, "a lease ending exactly now has not passed");

            storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => gateB.Running == 1, "node B started the job again");

            var second = shared.Job(id);
            (second.State, second.LeaseOwner, second.Attempt).Should().Be((JobState.Processing, b.Id, 2));
            shared.History(id).Select(t => (t.From, t.To, t.Reason, t.Node)).Should().Equal(
                (null, JobState.Enqueued, JobTransitionReason.Created, a.Id),
                (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, a.Id),
                (JobState.Processing, JobState.Enqueued, JobTransitionReason.Interrupted, b.Id),
                (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, b.Id));
            shared.History(id)[^1].At.Should().BeAfter(leaseEnd, "the second start comes only once the first lease has passed");
            var interrupted = b.Logged("JobInterrupted").Should().ContainSingle().Subject;
            (interrupted.EventId.Id, interrupted.Level).Should().Be((2080, LogLevel.Warning));
            interrupted.Message.Should().Contain(id.Value).And.Contain("attempt 1 of 5");

            // Node A comes back while B's run is still going: its run is stale.
            a.Store.CutOff(null);
            await a.RunUntilAsync(() => a.Logged("LeaseRenewalRefused").Count == 1, "node A's renewal was refused", lease / 3);
            gateA.Release(1);
            await a.RunUntilAsync(() => a.Logged("JobCompletionRefused").Count == 1, "node A's success was refused", lease / 3);

            var afterStaleWrites = shared.Job(id);
            (afterStaleWrites.State, afterStaleWrites.LeaseOwner, afterStaleWrites.Attempt).Should().Be((JobState.Processing, b.Id, 2));
            afterStaleWrites.LeaseExpiresAt.Should().Be(second.LeaseExpiresAt, "node B's clock has not moved, so only A wrote, and it was refused");
            shared.History(id).Should().HaveCount(4);

            gateB.Release(1);
            await b.RunUntilAsync(() => eventsB.Of(id).Any(e => e.Event == "OnSucceeded"), "node B's run succeeded");
            shared.Job(id).State.Should().Be(JobState.Succeeded);
            shared.History(id)[^1].Node.Should().Be(b.Id);
            eventsB.Of(id).Select(e => e.Event).Should().Equal(["OnStarted", "OnSucceeded"], "enqueuing the job again raises no event");
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-169")]
    public async Task JobAtItsLastAttempt_OfANodeCutOffFromTheStore_IsDeadLetteredByAnotherNode_WhichAloneRaisesTheEvent()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, eventsA, eventsB) = (new WaitGate(), new EventLog(), new EventLog());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gateA).AddObserver<FailureObserver>(eventsA));
        try
        {
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");
            a.Store.CutOff(new IOException("node A is cut off"));
            await using var b = await JobNode.StartAsync(
                shared, worker: true, configure: c => c.AddWaitJobs(new WaitGate()).AddObserver<FailureObserver>(eventsB));

            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => eventsB.Of(id).Count == 1, "node B dead-lettered the job");

            var job = shared.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.DeadLettered, 1, (string?)null));
            var last = shared.History(id)[^1];
            (last.From, last.To, last.Reason, last.Node, last.At, last.Failure).Should().Be(
                (JobState.Processing, JobState.DeadLettered, JobTransitionReason.Interrupted, b.Id, storeClock.Now, (JobFailure?)null));
            var heard = eventsB.Of(id).Single();
            (heard.Event, heard.Job.Node, heard.Job.Attempt, heard.Job.Exception).Should().Be(("OnDeadLettered", b.Id, 1, (Exception?)null));
            eventsB.States[$"OnDeadLettered {id} 1"].Should().Be((JobState.DeadLettered, 1), "the event comes after the store moved the job");
            var logged = b.Logged("JobDeadLettered").Should().ContainSingle().Subject;
            (logged.EventId.Id, logged.Level).Should().Be((2071, LogLevel.Error));
            logged.Message.Should().Contain(id.Value).And.Contain(nameof(JobTransitionReason.Interrupted));
            b.Logged("JobInterrupted").Should().BeEmpty();

            // Node A comes back: its run's token is still the job's last one, but the job is no longer processing.
            a.Store.CutOff(null);
            await a.RunUntilAsync(() => a.Logged("LeaseRenewalRefused").Count == 1, "node A's renewal was refused", _defaultLease / 3);
            gateA.Release(1);
            await a.RunUntilAsync(() => a.Logged("JobCompletionRefused").Count == 1, "node A's success was refused", _defaultLease / 3);
            await b.RunRecoveryAsync();

            shared.Job(id).State.Should().Be(JobState.DeadLettered, "a dead-lettered job does not run again");
            shared.History(id).Should().HaveCount(3);
            eventsA.Of(id).Should().BeEmpty("only the node that made the transition raises its event");
            eventsB.Of(id).Should().ContainSingle("the dead letter is raised once");
        }
        finally
        {
            gateA.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-117")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleRun_OfAJobRecoveredAndClaimedElsewhere_IsRefusedEveryWrite_AndWarnedAboutOnce(bool handlerThrows)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var gate = new WaitGate();
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await a.Client.EnqueueAsync(new WaitJob(1, handlerThrows), ct: Ct)).JobId;
            await a.RunUntilAsync(() => gate.Running == 1, "node A started the job");
            await gate.Contexts[1].ReportProgressAsync(0.25, "before the lease was lost");
            a.Store.CutOff(new IOException("node A is cut off"));
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await shared.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            var b = await shared.ClaimJobAsync(new JobClaim("node-b", ["default"], [shared.Job(id).Name], _defaultLease), Ct);
            var claimedByB = shared.Job(id);
            a.Store.CutOff(null);

            await a.RunUntilAsync(() => a.Logged("LeaseRenewalRefused").Count == 1, "node A's renewal was refused", _defaultLease / 3);
            await gate.Contexts[1].ReportProgressAsync(0.5, "after the renewal was refused");
            await gate.Contexts[1].ReportProgressAsync(0.75, "and again");
            gate.Release(1);
            await a.RunUntilAsync(() => a.Logged("JobCompletionRefused").Count == 1, "node A's result was refused", _defaultLease / 3);

            b!.Job.Attempt.Should().Be(2);
            shared.Job(id).Should().BeEquivalentTo(claimedByB, "no write of the stale run changed the job");
            shared.History(id).Select(t => t.Reason).Should().Equal(
                JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed);
            var renewal = a.Logged("LeaseRenewalRefused").Single();
            (renewal.EventId.Id, renewal.Level).Should().Be((2028, LogLevel.Warning));
            renewal.Message.Should().Contain(id.Value).And.Contain("stale");
            var completion = a.Logged("JobCompletionRefused").Single();
            (completion.EventId.Id, completion.Level).Should().Be((2034, LogLevel.Warning));
            completion.Message.Should().Contain(id.Value).And.Contain("stale");
            var progress = a.Logged("StaleProgressRefused").Should().ContainSingle("only the first stale report is warned about").Subject;
            (progress.EventId.Id, progress.Level).Should().Be((2084, LogLevel.Warning));
            progress.Message.Should().Contain(id.Value);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "INV-104")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "REQ-132")]
    public async Task NodeWhoseClockIsFarAheadOfTheStores_RecoversNoLeaseUntilTheStoresClockHasPassedIt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared);
        await using var b = await JobNode.StartAsync(shared, worker: true, claims: false, clock: JobNode.Start + _defaultLease * 120);

        await b.RunRecoveryAsync();
        b.Clock.Advance(_defaultLease * 10);
        await b.RunRecoveryAsync();

        shared.Job(id).State.Should().Be(JobState.Processing, "only the store's clock decides that a lease has passed");
        storeClock.Now = leaseEnd.AddTicks(1);
        await b.RunRecoveryAsync();
        shared.Job(id).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "INV-104")]
    [Trait("Req", "SCN-103")]
    [Trait("Req", "REQ-126")]
    public async Task HealthyJobRunningForTenLeases_IsNeverRecovered_ByAnotherNodeLookingAllTheWhile()
    {
        var storeClock = new FollowingClock();
        var shared = new InMemoryJobStore(storeClock);
        var gate = new WaitGate();
        var a = JobNode.Create(shared, worker: true, configure: b => b.AddWaitJobs(gate));
        storeClock.Source = a.Clock;
        await using (a)
        {
            await a.Host.StartAsync(Ct);
            await using var b = await JobNode.StartAsync(shared, worker: true, claims: false);
            try
            {
                // A job that runs for ten leases needs a timeout longer than the 5-minute default.
                var id = (await a.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { Timeout = TimeSpan.FromDays(1) }, Ct)).JobId;
                await a.RunUntilAsync(() => gate.Running == 1, "node A started the job", TimeSpan.FromMilliseconds(100));
                var firstLeaseEnd = shared.Job(id).LeaseExpiresAt!.Value;
                int? passesAfterTheFirstLease = null;

                // A's clock, which the store follows, moves on only while the lease has more than half its length left,
                // so a slow renewal is waited for rather than mistaken for a lost node.
                await Eventually.Async(
                    () => storeClock.GetUtcNow() >= firstLeaseEnd + _defaultLease * 10 && b.Store.RecoverCalls > passesAfterTheFirstLease + 10,
                    "the job ran for ten more leases while node B kept looking",
                    () =>
                    {
                        if (shared.Job(id).LeaseExpiresAt!.Value - storeClock.GetUtcNow() > _defaultLease / 2)
                        {
                            a.Clock.Advance(TimeSpan.FromSeconds(1));
                        }

                        if (passesAfterTheFirstLease is null && storeClock.GetUtcNow() > firstLeaseEnd)
                        {
                            passesAfterTheFirstLease = b.Store.RecoverCalls;
                        }

                        b.Clock.Advance(b.PollInterval);
                    });

                var job = shared.Job(id);
                (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, a.Id, 1));
                shared.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Interrupted);
                b.Store.RenewCalls.Should().Be(0, "recovery renews no lease of its own");
                a.Logged("LeaseRenewalRefused").Should().BeEmpty();
            }
            finally
            {
                gate.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "REQ-40")]
    public async Task ExpiredLease_StaysProcessingWhileNoWorkerNodeRuns_AndIsRecoveredOnceOneStarts()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared);
        storeClock.Now = leaseEnd + TimeSpan.FromHours(1);
        await using var client = await JobNode.StartAsync(shared);

        for (var i = 0; i < 20; i++)
        {
            client.Clock.Advance(client.PollInterval);
            await Task.Delay(2, Ct);
        }

        shared.Job(id).State.Should().Be(JobState.Processing);
        client.Store.RecoverCalls.Should().Be(0, "a node without the worker runs no background duty");

        await using var worker = await JobNode.StartAsync(shared, worker: true, claims: false);
        await worker.RunUntilAsync(() => shared.Job(id).State == JobState.Enqueued, "the worker node recovered the job");
        shared.History(id)[^1].Node.Should().Be(worker.Id);
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "INV-114")]
    public async Task DuringMaintenance_AnExpiredLeaseIsRecovered_ButTheJobIsNotClaimedUntilMaintenanceEnds()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared);
        await using var node = await JobNode.StartAsync(shared, worker: true);
        var queues = node.Host.Services.GetRequiredService<IQueueManager>();
        (await queues.StartMaintenanceAsync(Ct)).Should().BeTrue();
        storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);

        await node.RunUntilAsync(() => shared.Job(id).State == JobState.Enqueued, "the job was recovered during maintenance");
        var claimsBefore = node.Store.ClaimsAnsweredBy(node.Id);
        await node.RunUntilAsync(() => node.Store.ClaimsAnsweredBy(node.Id) >= claimsBefore + 3, "the node polled for work");

        (shared.Job(id).State, shared.Job(id).Attempt).Should().Be((JobState.Enqueued, 1), "no job is claimed while maintenance is on");
        (await queues.EndMaintenanceAsync(Ct)).Should().BeTrue();
        await node.RunUntilAsync(() => shared.Job(id).State == JobState.Succeeded, "the job ran once maintenance ended");
        shared.Job(id).Attempt.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "LIV-101")]
    public async Task FailingRecovery_IsWarnedAboutOnceAMinute_RetriedEveryPollInterval_AndItsRecoveryIsLogged()
    {
        var failure = new IOException("connection reset");
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared);
        storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);
        var observed = new ObservedStore(shared) { RecoveryFailure = failure };
        await using var node = await JobNode.StartAsync(observed, worker: true, claims: false);

        while (node.Clock.GetUtcNow() < JobNode.Start.AddMinutes(5))
        {
            await node.RunRecoveryAsync();
        }

        shared.Job(id).State.Should().Be(JobState.Processing);
        var minutes = (int)((node.Clock.GetUtcNow() - JobNode.Start) / TimeSpan.FromMinutes(1));
        var warnings = node.Logged("LeaseRecoveryFailed");
        warnings.Should().HaveCountGreaterThanOrEqualTo(minutes - 1).And.HaveCountLessThanOrEqualTo(minutes + 1, "repeats within a minute are not warnings");
        var first = warnings[0];
        (first.EventId.Id, first.Level).Should().Be((2081, LogLevel.Warning));
        first.Exception.Should().BeSameAs(failure);
        first.Message.Should().Contain("failed passes in a row: 1").And.Contain("00:00:01");
        node.Logged("LeaseRecoveryStillFailing").Should().NotBeEmpty().And.AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level).Should().Be((2082, LogLevel.Debug));
            entry.Exception.Should().BeSameAs(failure);
        });

        observed.RecoveryFailure = null;
        await node.RunRecoveryAsync();

        shared.Job(id).State.Should().Be(JobState.Enqueued, "the duty keeps running after failures");
        var recovered = node.Logged("LeaseRecoveryRecovered").Should().ContainSingle().Subject;
        (recovered.EventId.Id, recovered.Level).Should().Be((2083, LogLevel.Information));
    }

    [Fact]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "REQ-132")]
    public async Task FullBatchOfExpiredLeases_IsFollowedByAnotherPassAtOnce_WithoutWaitingForThePollInterval()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var ids = new List<JobId>();
        for (var i = 0; i < LeaseRecoveryDuty.BatchSize + 5; i++)
        {
            ids.Add((await ClaimedByAnotherNodeAsync(shared)).Id);
        }

        storeClock.Now = JobNode.Start + _defaultLease + TimeSpan.FromSeconds(1);
        await using var node = await JobNode.StartAsync(shared, worker: true, claims: false);

        // Each pass logs its jobs after the store has moved them, so the store shows the second batch before its log does.
        await Eventually.Async(
            () => ids.All(id => shared.Job(id).State == JobState.Enqueued) && node.Logged("JobInterrupted").Count >= ids.Count,
            "both batches were recovered and logged");

        node.Clock.GetUtcNow().Should().Be(JobNode.Start, "the node's clock never moved");
        node.Logged("JobInterrupted").Should().HaveCount(ids.Count);
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "LIV-101")]
    public async Task Recovery_RunsOnlyWhileTheWorkerRuns_AndStopsWithIt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var node = JobNode.Create(shared, worker: true, claims: false);
        await using (node)
        {
            node.Store.RecoverCalls.Should().Be(0);
            await node.Host.StartAsync(Ct);
            await node.RunRecoveryAsync();

            await node.Host.StopAsync(Ct);
            var afterStop = node.Store.RecoverCalls;
            var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared);
            storeClock.Now = leaseEnd + TimeSpan.FromHours(1);
            for (var i = 0; i < 20; i++)
            {
                node.Clock.Advance(node.PollInterval);
                await Task.Delay(2, Ct);
            }

            node.Store.RecoverCalls.Should().Be(afterStop, "the duty stops with the worker");
            shared.Job(id).State.Should().Be(JobState.Processing);
        }
    }

    [Fact]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "REQ-169")]
    public async Task RecoveryPassWhoseAnswerArrivesAfterTheNodeBeganToStop_StillLogsAndRaisesItsDeadLetter()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var observer = new DeadLetterObserver(hangs: false);
        await using var node = await JobNode.StartAsync(
            shared, worker: true, claims: false, configure: b => b.AddObserver(observer, new EventLog()));
        var (id, leaseEnd) = await ClaimedByAnotherNodeAsync(shared, maxAttempts: 1);
        var answer = new TaskCompletionSource();
        node.Store.HoldRecoveryAnswer = answer.Task;

        storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);
        await node.RunUntilAsync(() => shared.Job(id).State == JobState.DeadLettered, "the store dead-lettered the job");
        var stopping = node.Host.Services.GetRequiredService<LeaseRecoveryDuty>().StopAsync(Ct);
        await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromMilliseconds(200), Ct));
        answer.SetResult();
        await stopping;

        observer.Entered.Should().Equal([id], "the store moved the job, so its event is owed");
        node.Logged("JobDeadLettered").Should().ContainSingle().Which.Message.Should().Contain(id.Value);
    }

    [Fact]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "REQ-169")]
    public async Task DeadLetterObserverThatHangs_HoldsUpNeitherLaterRecoveryNorTheOtherDeadLettersOfItsPass()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var observer = new DeadLetterObserver(hangs: true);
        await using var node = await JobNode.StartAsync(
            shared, worker: true, claims: false, configure: b => b.AddObserver(observer, new EventLog()));
        var (first, firstLeaseEnd) = await ClaimedByAnotherNodeAsync(shared, maxAttempts: 1);
        var (second, _) = await ClaimedByAnotherNodeAsync(shared, maxAttempts: 1);
        storeClock.Now = firstLeaseEnd + TimeSpan.FromSeconds(1);
        var (later, laterLeaseEnd) = await ClaimedByAnotherNodeAsync(shared);

        await Eventually.Async(
            () => observer.Entered.Count == 2, "both dead letters reached the observer", () => node.Clock.Advance(node.PollInterval), TimeSpan.FromSeconds(5));
        node.Logged("JobDeadLettered").Select(e => e.Message).Should().SatisfyRespectively(
            m => m.Should().Contain(first.Value), m => m.Should().Contain(second.Value));

        storeClock.Now = laterLeaseEnd + TimeSpan.FromSeconds(1);
        await Eventually.Async(
            () => shared.Job(later).State == JobState.Enqueued,
            "the job whose lease ended later was taken back while the observer still hangs",
            () => node.Clock.Advance(node.PollInterval),
            TimeSpan.FromSeconds(5));
        observer.Entered.Should().HaveCount(2, "the observer has not returned, and no event was raised twice");
    }

    /// <summary>Stores a plain job and claims it for a node that is not running, as one that crashed would leave it.</summary>
    private static async Task<(JobId Id, DateTimeOffset LeaseEnd)> ClaimedByAnotherNodeAsync(IJobStore store, int maxAttempts = 5)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: maxAttempts), "client", Ct)).JobId;
        var claimed = await store.ClaimJobAsync(new JobClaim("crashed-node", ["default"], ["PlainJob"], _defaultLease), Ct);
        claimed!.Job.Id.Should().Be(id);
        return (id, claimed.Job.LeaseExpiresAt!.Value);
    }
}

/// <summary>Hears dead letters; one that hangs never returns from one until the node stops.</summary>
public sealed class DeadLetterObserver(bool hangs) : IJobEvents
{
    public ConcurrentQueue<JobId> Entered { get; } = new();

    public async Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct)
    {
        Entered.Enqueue(jobEvent.JobId);
        if (hangs)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
