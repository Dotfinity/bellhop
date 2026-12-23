using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>A worker node claiming, renewing and completing jobs on the in-memory store, with fake clocks.</summary>
public sealed class ClaimAndRunTests
{
    private static readonly TimeSpan _defaultLease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-100")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "INV-116")]
    public async Task FireAndForget_IsClaimedAtAttemptOne_AndSucceeds_WithThreeRecordedTransitions()
    {
        var storeClock = new ManualClock(JobNode.Start.AddMinutes(3));
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new SendWelcomeEmail("ada@example.com"), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var job = store.Job(id);
        (job.Name, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be(("send-welcome-email", 1, (string?)null, (DateTimeOffset?)null));
        store.History(id).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created, node.Id, storeClock.Now),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, node.Id, storeClock.Now),
            (JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, node.Id, storeClock.Now));
        node.Logged("JobSucceeded").Should().ContainSingle().Which.Message.Should().Contain(id.Value);
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-102")]
    [Trait("Req", "INV-105")]
    public async Task Claim_RecordsTheNode_IssuesAToken_CountsTheAttempt_AndEndsTheLeaseByTheStoresClock()
    {
        var gate = new WaitGate();
        var storeTime = JobNode.Start.AddHours(5);
        var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(storeTime)));
        var claims = new ConcurrentQueue<ClaimedJob>();
        observed.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                claims.Enqueue(claimed);
            }
        };
        await using var node = await JobNode.StartAsync(observed, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the handler started");

            var claimed = claims.Should().ContainSingle().Subject;
            claimed.LeaseToken.Should().NotBeNullOrEmpty();
            var job = observed.Job(id);
            (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, node.Id, 1));
            job.LeaseExpiresAt.Should().Be(storeTime + _defaultLease, "the store's time plus LeaseDuration; the node's clock is 5 hours behind");
            node.Logged("JobClaimed").Should().ContainSingle().Which.Message.Should().Contain(id.Value).And.Contain("attempt 1");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task ClaimOfAJobFromAnEarlierAttempt_IssuesADifferentToken_AndCountsTheNextAttempt()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Enqueued, attempt: 2, leaseToken: "earlier-token");

        var claimed = await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _defaultLease), Ct);

        claimed!.Job.Id.Should().Be(id);
        claimed.LeaseToken.Should().NotBe("earlier-token");
        (claimed.Job.Attempt, store.Job(id).Attempt).Should().Be((3, 3));
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-101")]
    public async Task JobStoredUnderAnAlias_IsClaimedTheSameWay()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = store.InsertForTest(new NewJob("build-report", "{}", "default"), JobState.Enqueued);
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job stored under the alias succeeded");

        gate.Contexts[-1].JobName.Should().Be("build-report", "the context shows the name the job is stored under");
        store.History(id).Should().Contain(t => t.Reason == JobTransitionReason.Claimed && t.Node == node.Id);
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task JobWithoutAHandlerOnTheNode_OrInAQueueTheWorkerDoesNotDrain_StaysEnqueued()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var unknown = store.InsertForTest(new NewJob("nobody-handles-this", "{}", "default"), JobState.Enqueued);
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Queues = ["default", "reports"]));
        var elsewhere = (await node.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { Queue = "billing" }, Ct)).JobId;
        var drained = (await node.Client.EnqueueAsync(new WaitJob(2), new EnqueueOptions { Queue = "reports" }, Ct)).JobId;
        gate.ReleaseAll();

        await node.RunUntilAsync(() => store.Job(drained).State == JobState.Succeeded, "the job in a drained queue succeeded");
        for (var i = 0; i < 20; i++)
        {
            node.Clock.Advance(node.PollInterval);
            await Task.Delay(2, Ct);
        }

        store.Job(unknown).State.Should().Be(JobState.Enqueued, "no handler on the node has its name or an alias");
        store.Job(elsewhere).State.Should().Be(JobState.Enqueued, "the worker does not drain its queue");
        (store.History(elsewhere).Count, store.Job(unknown).Attempt).Should().Be((1, 0));
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "INV-106")]
    public async Task SucceededJob_NoLongerCountsAgainstTheLimit_SoTheNodeClaimsTheNext()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 1));
        try
        {
            var first = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            var second = (await node.Client.EnqueueAsync(new WaitJob(2), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the first handler started");
            for (var i = 0; i < 10; i++)
            {
                node.Clock.Advance(node.PollInterval);
                await Task.Delay(2, Ct);
            }

            store.Job(second).State.Should().Be(JobState.Enqueued, "the node's one slot is taken");

            gate.Release(1);
            await node.RunUntilAsync(() => store.Job(second).State == JobState.Processing, "the second job was claimed");
            store.Job(first).State.Should().Be(JobState.Succeeded);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task ResultJob_WhoseHandlerReturnsAValue_IsSucceeded()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<SumJob, SumJobHandler>());

        var id = (await node.Client.EnqueueAsync(new SumJob(2, 3), ct: Ct)).JobId;

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the result job succeeded");
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-106")]
    public async Task HandlerThatThrows_IsNotMarkedSucceeded_IsLogged_IsMarkedFailed_AndGivesItsSlotBackAtOnce()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 1));
        try
        {
            var failing = (await node.Client.EnqueueAsync(new FailingJob(), ct: Ct)).JobId;
            await node.RunUntilAsync(() => store.Job(failing).State == JobState.Failed, "the failure was written");
            var failedAt = node.Clock.GetUtcNow();
            var next = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;

            var entry = node.Logged("JobExecutionFailed").Single();
            (entry.EventId.Id, entry.Level).Should().Be((2022, LogLevel.Warning));
            entry.Message.Should().Contain(failing.Value).And.Contain("attempt 1 of 5");
            entry.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("the failing job fails");
            var job = store.Job(failing);
            (job.LeaseOwner, job.LeaseExpiresAt).Should().Be(((string?)null, (DateTimeOffset?)null));
            store.History(failing).Select(t => t.To).Should().NotContain(JobState.Succeeded);

            await node.RunUntilAsync(() => gate.Running == 1, "the next job was claimed");
            (node.Clock.GetUtcNow() - failedAt).Should().BeLessThan(
                _defaultLease / 2, "the slot comes back once the store no longer shows the job processing under this node");
            store.Job(next).State.Should().Be(JobState.Processing);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "INV-106")]
    [Trait("Req", "REQ-126")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewalWhoseAnswerIsLost_CountsAsApplied_SoAFailedHandlersSlotOutlastsTheStoresLease(bool cancelledInFlight)
    {
        var gate = new WaitGate();
        var storeClock = new FollowingClock();
        // Its failure cannot be written either, so only the lease reckoning gives its slot back. Nor can the node take the
        // job back once the lease ends, so the job stays processing and the test sees only the slot.
        var store = new ObservedStore(new InMemoryJobStore(storeClock))
        {
            FailureWriteFailure = new IOException("the store is down"),
            RecoveryFailure = new IOException("the store is down"),
        };
        var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 1));
        storeClock.Source = node.Clock;
        var nodeId = node.Id;
        var applied = 0;
        if (cancelledInFlight)
        {
            // The renewal reaches the store and then waits until the handler's end cancels it.
            store.OnRenew = (_, _) => Interlocked.Increment(ref applied);
            store.HoldRenewal = new TaskCompletionSource().Task;
        }
        else
        {
            store.OnRenew = (_, _) =>
            {
                Interlocked.Increment(ref applied);
                throw new IOException("the reply was lost after the store renewed");
            };
        }

        var ids = new ConcurrentQueue<JobId>();
        var unexpiredAtClaims = new ConcurrentQueue<int>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                unexpiredAtClaims.Enqueue(store.Inner.UnexpiredClaimsHeldBy(nodeId, ids, storeClock.GetUtcNow()));
            }
        };
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            try
            {
                var failing = (await node.Client.EnqueueAsync(new WaitJob(1, Throw: true), ct: Ct)).JobId;
                ids.Enqueue(failing);
                await node.RunUntilAsync(() => gate.Running == 1, "the handler started", TimeSpan.FromMilliseconds(100));
                var next = (await node.Client.EnqueueAsync(new WaitJob(2), ct: Ct)).JobId;
                ids.Enqueue(next);

                await node.RunUntilAsync(() => Volatile.Read(ref applied) >= 1, "a renewal reached the store", TimeSpan.FromSeconds(1));
                for (var i = 0; i < 20; i++)
                {
                    node.Clock.Advance(TimeSpan.FromSeconds(1));
                    await Task.Delay(2, Ct);
                }

                gate.Release(1);
                await node.RunUntilAsync(() => node.Logged("JobExecutionFailed").Count == 1, "the handler failed", TimeSpan.FromMilliseconds(100));
                await node.RunUntilAsync(() => store.Job(next).State == JobState.Processing, "the next job was claimed", TimeSpan.FromSeconds(1));

                unexpiredAtClaims.Should().OnlyContain(held => held <= 1, "the slot comes back only once the store's lease, renewed by a call whose answer was lost, has ended");
                store.Job(failing).State.Should().Be(JobState.Processing);
            }
            finally
            {
                gate.ReleaseAll();
            }
        }
    }

    [Theory]
    [Trait("Req", "REQ-102")]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "INV-105")]
    [InlineData(null)]
    [InlineData(30)]
    public async Task LongRunningHandler_HasItsLeaseRenewedEveryThirdOfTheLease_AndItNeverExpires(int? leaseSeconds)
    {
        var lease = leaseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : _defaultLease;
        var gate = new WaitGate();
        var storeClock = new FollowingClock { Offset = TimeSpan.FromMinutes(-7) };
        var observed = new ObservedStore(new InMemoryJobStore(storeClock));
        var node = JobNode.Create(
            observed,
            worker: true,
            configure: b => b.AddWaitJobs(gate),
            configuration: leaseSeconds is null ? null : new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = $"00:00:{leaseSeconds}" });
        storeClock.Source = node.Clock;
        var renewals = new ConcurrentQueue<(DateTimeOffset NodeTime, DateTimeOffset StoreTimeAfter, DateTimeOffset? Expiry)>();
        observed.OnRenew = (_, expiry) => renewals.Enqueue((node.Clock.GetUtcNow(), storeClock.GetUtcNow(), expiry));

        // Read when the claim answers: the handler is seen to start only some clock steps later on a busy machine.
        var atClaim = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        observed.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                atClaim.TrySetResult(node.Clock.GetUtcNow());
            }
        };
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            try
            {
                // A job that runs for ten leases needs a timeout longer than the 5-minute default.
                var id = (await node.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { Timeout = TimeSpan.FromDays(1) }, Ct)).JobId;
                await node.RunUntilAsync(() => gate.Running == 1, "the handler started", TimeSpan.FromMilliseconds(100));
                var claimedAtNode = await atClaim.Task;
                var claimed = observed.Job(id);
                // The clock may have moved on several steps before the test saw the handler start, so the claim's own
                // store time, recorded with it, is the reference.
                var claimedAtStore = observed.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).At;
                claimed.LeaseExpiresAt.Should().Be(claimedAtStore + lease);
                claimedAtStore.Should().BeOnOrBefore(storeClock.GetUtcNow());

                await node.RunUntilAsync(() => renewals.Count >= 30, "ten leases' worth of renewals", TimeSpan.FromSeconds(1));

                var previousExpiry = claimed.LeaseExpiresAt!.Value;
                var previousNodeTime = claimedAtNode;
                var previousStoreTime = storeClock.GetUtcNow() - TimeSpan.FromDays(1);
                foreach (var (nodeTime, storeTimeAfter, expiry) in renewals)
                {
                    expiry.Should().NotBeNull("the run holds the job's current token");
                    (nodeTime - previousNodeTime).Should().BeGreaterThanOrEqualTo(lease / 3, "renewals come every LeaseDuration / 3");
                    var renewedAt = expiry!.Value - lease;
                    renewedAt.Should().BeOnOrBefore(storeTimeAfter, "the lease runs from the store's time of the renewal");
                    renewedAt.Should().BeOnOrAfter(previousStoreTime);
                    previousExpiry.Should().BeOnOrAfter(renewedAt, "the lease never ran out before it was renewed");
                    expiry.Value.Should().BeAfter(previousExpiry);
                    (previousExpiry, previousNodeTime, previousStoreTime) = (expiry.Value, nodeTime, storeTimeAfter);
                }

                var job = observed.Job(id);
                (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, node.Id, 1));
                StoreHasOneClaim(observed, id);
                (node.Clock.GetUtcNow() - claimedAtNode).Should().BeGreaterThanOrEqualTo(lease * 9);
            }
            finally
            {
                gate.ReleaseAll();
            }
        }

        static void StoreHasOneClaim(IJobStore store, JobId id) =>
            store.History(id).Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1, "the job stayed under the same claim");
    }

    [Fact]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "INV-105")]
    public async Task RenewalsThatDoNotReachTheStore_LetTheLeasePass_AndALateRenewalOfTheCurrentRun_IsApplied()
    {
        var gate = new WaitGate();
        var storeClock = new FollowingClock { Offset = TimeSpan.FromHours(2) };
        var observed = new ObservedStore(new InMemoryJobStore(storeClock));
        var node = JobNode.Create(observed, worker: true, configure: b => b.AddWaitJobs(gate));
        storeClock.Source = node.Clock;
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            try
            {
                var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
                await node.RunUntilAsync(() => gate.Running == 1, "the handler started");
                var failure = new IOException("connection reset");
                observed.RenewFailure = failure;
                // A partition: the node cannot take the passed lease back either, so the late renewal finds the run current.
                observed.RecoveryFailure = new IOException("connection reset");
                var expiry = observed.Job(id).LeaseExpiresAt!.Value;

                await node.RunUntilAsync(() => storeClock.GetUtcNow() > expiry + TimeSpan.FromSeconds(30), "the lease passed by the store's clock", TimeSpan.FromSeconds(1));

                observed.Job(id).LeaseExpiresAt.Should().Be(expiry, "no renewal reached the store");
                var warning = node.Logged("LeaseRenewalFailed").Should().ContainSingle("later failures of the same run are Debug").Subject;
                (warning.EventId.Id, warning.Level).Should().Be((2026, LogLevel.Warning));
                warning.Message.Should().Contain(id.Value);
                warning.Exception.Should().BeSameAs(failure);
                node.Logged("LeaseRenewalStillFailing").Should().NotBeEmpty().And.OnlyContain(e => e.Level == LogLevel.Debug);

                observed.RenewFailure = null;
                await node.RunUntilAsync(() => node.Logged("LeaseRenewalRecovered").Count == 1, "a renewal reached the store again", TimeSpan.FromSeconds(1));

                var renewed = observed.Job(id);
                renewed.LeaseExpiresAt.Should().BeAfter(storeClock.GetUtcNow(), "the run holding the current token renewed its passed lease");
                (renewed.State, renewed.LeaseOwner).Should().Be((JobState.Processing, node.Id));
                node.Logged("LeaseRenewalRecovered").Single().Level.Should().Be(LogLevel.Information);

                observed.RecoveryFailure = null;
                await node.RunRecoveryAsync();
                observed.Job(id).State.Should().Be(JobState.Processing, "the renewed lease has not passed, so recovery leaves the job alone");
                gate.Release(1);
                await node.RunUntilAsync(() => observed.Job(id).State == JobState.Succeeded, "the job succeeded");
            }
            finally
            {
                gate.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-126")]
    public async Task LateRenewalByTheRunHoldingTheCurrentToken_IsApplied_ButAnotherTokenIsRefused()
    {
        var storeClock = new ManualClock(JobNode.Start);
        IJobStore store = new InMemoryJobStore(storeClock);
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "node-a", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _defaultLease), Ct))!;

        storeClock.Now = JobNode.Start.AddMinutes(5);
        (await store.RenewLeaseAsync(id, "another-token", _defaultLease, Ct)).Should().BeNull();
        (await store.EndRunAsync(id, "another-token", "node-a", RunOutcome.Succeeded(), Ct)).Should().BeNull();
        store.Job(id).LeaseExpiresAt.Should().Be(JobNode.Start + _defaultLease, "a refused write changes nothing");

        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _defaultLease, Ct)).Should().Be(storeClock.Now + _defaultLease);
        store.Job(id).LeaseExpiresAt.Should().Be(storeClock.Now + _defaultLease);
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, TimeSpan.FromSeconds(1), Ct)).Should().Be(
            storeClock.Now + _defaultLease, "a renewal never brings the lease's end forward");
    }

    [Fact]
    [Trait("Req", "REQ-103")]
    public async Task IdleNode_LooksForWorkOncePerPollInterval_AndClaimsAJobFromAnotherNodeAtItsNextPoll()
    {
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var observed = new ObservedStore(shared);
        var worker = JobNode.Create(observed, worker: true);
        var polls = new ConcurrentQueue<(DateTimeOffset At, bool Claimed)>();
        observed.OnClaim = claimed => polls.Enqueue((worker.Clock.GetUtcNow(), claimed is not null));
        await using (worker)
        await using (var client = await JobNode.StartAsync(shared))
        {
            await worker.Host.StartAsync(Ct);
            await worker.RunUntilAsync(() => polls.Count >= 5, "the idle node polled a few times", TimeSpan.FromMilliseconds(250));

            var enqueuedAt = worker.Clock.GetUtcNow();
            var pollsBefore = polls.Count;
            var id = (await client.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
            await Task.Delay(50, Ct);
            polls.Count.Should().Be(pollsBefore, "an idle node does not poll while its clock stands still");
            shared.Job(id).State.Should().Be(JobState.Enqueued);

            await worker.RunUntilAsync(() => shared.Job(id).State == JobState.Succeeded, "the job was claimed and run", TimeSpan.FromMilliseconds(250));

            var times = polls.ToList();
            // After a claim that found a job the node asks again at once; only a poll that found nothing waits.
            times.Zip(times.Skip(1), (a, b) => (Idle: !a.Claimed, Gap: b.At - a.At)).Where(p => p.Idle)
                .Should().OnlyContain(p => p.Gap >= TimeSpan.FromSeconds(1), "an idle node polls once per PollInterval");            var claim = times.FindIndex(p => p.Claimed);
            claim.Should().Be(pollsBefore, "the first poll after the enqueue claims the job, and no poll before it does");
            (times[claim].At - times[claim - 1].At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
            times[claim - 1].At.Should().BeOnOrBefore(enqueuedAt);
        }
    }

    [Fact]
    [Trait("Req", "REQ-103")]
    public async Task ConfiguredPollInterval_SpacesTheIdlePolls()
    {
        var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = JobNode.Create(observed, worker: true, configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:05" });
        var polls = new ConcurrentQueue<DateTimeOffset>();
        observed.OnClaim = _ => polls.Enqueue(node.Clock.GetUtcNow());
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await node.RunUntilAsync(() => polls.Count >= 6, "the idle node polled", TimeSpan.FromSeconds(1));

            var times = polls.ToList();
            times.Zip(times.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= TimeSpan.FromSeconds(5));
            (times[^1] - times[0]).Should().BeLessThan(TimeSpan.FromSeconds(5 * (times.Count - 1) + 30), "it keeps polling at that pace");
        }
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-18")]
    public async Task Claims_HappenOnlyWhileTheNodeIsRunning_AndStopWithTheWorker()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = JobNode.Create(store, worker: true);
        var statesSeen = new ConcurrentQueue<string>();
        store.OnClaim = _ => statesSeen.Enqueue(node.Host.Node().State.ToString());
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await node.RunUntilAsync(() => store.ClaimCalls >= 3, "the worker polled");
            statesSeen.Should().OnlyContain(state => state == nameof(NodeState.Running));

            await node.Host.StopAsync(Ct);
            var afterStop = store.ClaimCalls;
            for (var i = 0; i < 20; i++)
            {
                node.Clock.Advance(node.PollInterval);
                await Task.Delay(2, Ct);
            }

            store.ClaimCalls.Should().Be(afterStop, "the claim loop stops with the worker");
        }
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteThatFails_IsTriedAgain_AndTheJobSucceedsOnceTheStoreAnswers()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var failure = new IOException("connection reset");
        store.CompletionFailure = failure;
        store.OnCompletion = _ =>
        {
            if (store.CompletionCalls >= 2)
            {
                store.CompletionFailure = null;
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded after the retries");

        store.CompletionCalls.Should().Be(3);
        var warning = node.Logged("JobCompletionFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level, warning.Exception).Should().Be((2031, LogLevel.Warning, (Exception)failure));
        warning.Message.Should().Contain(id.Value);
        node.Logged("JobCompletionStillFailing").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
        node.Logged("JobCompletionAbandoned").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteWhoseAnswerWasLost_IsRefusedWhenRepeated_AndTheJobIsStillLoggedAsSucceeded()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        store.OnCompleted = (_, _) =>
        {
            if (store.CompletionCalls == 0)
            {
                throw new IOException("the reply was lost after the store marked the job");
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.CompletionCalls >= 2, "the write was repeated");
        await node.RunUntilAsync(() => node.Logged("JobSucceeded").Count == 1, "the outcome was logged");

        store.Job(id).State.Should().Be(JobState.Succeeded);
        node.Logged("JobCompletionFailed").Should().ContainSingle();
        node.Logged("JobCompletionRefused").Should().BeEmpty("the earlier try had marked the job under this run");
        node.Logged("JobSucceeded").Single().Message.Should().Contain(id.Value);
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteRefusedWhenRepeated_AfterAnotherNodeEndedTheJob_IsLoggedAsRefused()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var claims = new ConcurrentQueue<ClaimedJob>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                claims.Enqueue(claimed);
            }
        };
        store.CompletionFailure = new IOException("connection reset");
        store.OnCompletion = id =>
        {
            if (store.CompletionCalls == 0)
            {
                store.Inner.EndRunAsync(id, claims.Single().LeaseToken, "another-node", RunOutcome.Succeeded(), CancellationToken.None).GetAwaiter().GetResult()
                    .Should().NotBeNull();
            }
            else
            {
                store.CompletionFailure = null;
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobCompletionRefused").Count == 1, "the repeated write was refused");

        node.Logged("JobSucceeded").Should().BeEmpty("another node's write is not this run's");
        store.History(id)[^1].Node.Should().Be("another-node");
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteRefusedWhenRepeated_WithTheJobUnreadable_IsLoggedWithTheJobsId()
    {
        var failure = new IOException("the read failed");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        store.OnCompleted = (_, _) =>
        {
            if (store.CompletionCalls == 0)
            {
                store.ReadFailure = failure;
                throw new IOException("the reply was lost after the store marked the job");
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobRunFailed").Count == 1, "the failed check was logged");

        var entry = node.Logged("JobRunFailed").Single();
        (entry.EventId.Id, entry.Level, entry.Exception).Should().Be((2036, LogLevel.Error, (Exception)failure));
        entry.Message.Should().Contain(id.Value);
        node.Logged("JobSucceeded").Should().BeEmpty();
        node.Logged("JobCompletionRefused").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "INV-106")]
    [InlineData(null, null)]
    [InlineData("00:01:30", null)]
    [InlineData(null, "00:00:01")]
    public async Task SuccessWriteThatKeepsFailing_IsGivenUpWhenTheLeaseRunsOut_AndOnlyThenIsTheSlotFree(string? pollInterval, string? leaseDuration)
    {
        var gate = new WaitGate();
        var storeClock = new FollowingClock();
        var store = new ObservedStore(new InMemoryJobStore(storeClock)) { CompletionFailure = new IOException("connection reset") };
        var configuration = new Dictionary<string, string?>();
        if (pollInterval is not null)
        {
            configuration["Bellhop:PollInterval"] = pollInterval;
        }

        if (leaseDuration is not null)
        {
            configuration["Bellhop:LeaseDuration"] = leaseDuration;
        }

        var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 1), configuration: configuration);
        storeClock.Source = node.Clock;
        var nodeId = node.Id;
        var ids = new ConcurrentQueue<JobId>();
        var unexpiredAtClaims = new ConcurrentQueue<int>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                unexpiredAtClaims.Enqueue(store.Inner.UnexpiredClaimsHeldBy(nodeId, ids, storeClock.GetUtcNow()));
            }
        };
        // Enqueued before the worker starts, which claims a at once, and the clock stays still until a's first write has
        // failed: moved while the run had not reached that write, it could end a one-second lease before the write was tried.
        JobId id, next;
        await using (var client = await JobNode.StartAsync(store.Inner, configure: b => b.AddWaitJobs(gate)))
        {
            id = (await client.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
            next = (await client.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
        }

        ids.Enqueue(id);
        ids.Enqueue(next);
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            try
            {
                await Eventually.Async(() => store.CompletionCalls >= 1, "the first write was tried");
                await node.RunUntilAsync(() => gate.Running == 1, "the next job was claimed", TimeSpan.FromSeconds(1));

                var abandoned = node.Logged("JobCompletionAbandoned").Should().ContainSingle().Subject;
                (abandoned.EventId.Id, abandoned.Level).Should().Be((2033, LogLevel.Error));
                node.Logged("JobCompletionLeaseRenewed").Should().ContainSingle();
                abandoned.Message.Should().Contain(id.Value);
                unexpiredAtClaims.Should().OnlyContain(held => held <= 1, "the slot comes back only once the store's lease on the abandoned job has ended");
                // Lease recovery takes the job back one PollInterval after its lease ends, and the test's clock can get there
                // before the next handler has started, so the history, not the state at the time of reading, shows what the
                // node did with it.
                var history = store.History(id);
                history.Take(2).Select(t => t.Reason).Should().Equal([JobTransitionReason.Created, JobTransitionReason.Claimed]);
                history.Skip(2).Should().OnlyContain(
                    t => t.Reason == JobTransitionReason.Interrupted, "the job is left to its lease: the node writes no outcome for it");
                store.CompletionCalls.Should().BeGreaterThan(1, "the write is tried again, at the latest when the lease ends");
                if (pollInterval is null && leaseDuration is null)
                {
                    store.CompletionCalls.Should().BeGreaterThan(30, "the write was tried every PollInterval while the lease lasted");
                }

                store.Job(next).State.Should().Be(JobState.Processing);
            }
            finally
            {
                gate.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteStillFailingWhenTheLeaseRunsOut_WhileTheStoreHoldsTheRun_RenewsTheLeaseOnce_AndTheJobSucceeds()
    {
        // The store's clock stands still, so the store holds the run however far the node's clock moves.
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CompletionFailure = new IOException("deadlock victim") };
        await using var node = await JobNode.StartAsync(store, worker: true);
        store.OnCompletion = _ =>
        {
            if (node.Logged("JobCompletionLeaseRenewed").Count == 1)
            {
                store.CompletionFailure = null;
            }
        };

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded after its lease was renewed");

        var renewed = node.Logged("JobCompletionLeaseRenewed").Should().ContainSingle().Subject;
        (renewed.EventId.Id, renewed.Level).Should().Be((2019, LogLevel.Warning));
        renewed.Message.Should().Contain(id.Value).And.Contain("succeeded");
        node.Logged("JobCompletionAbandoned").Should().BeEmpty("the run was still live, so its outcome is recorded");
        store.History(id).Select(t => t.Reason).Should().NotContain(JobTransitionReason.Interrupted, "the job is not run again");
        store.Job(id).Attempt.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteStillFailingWhenTheLeaseRunsOut_WithTheJobNoLongerTheRuns_IsGivenUpSayingSo()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CompletionFailure = new IOException("deadlock victim") };
        var claims = new ConcurrentQueue<ClaimedJob>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                claims.Enqueue(claimed);
            }
        };
        store.OnCompletion = id =>
        {
            if (store.CompletionCalls == 0)
            {
                store.Inner.EndRunAsync(id, claims.Single().LeaseToken, "another-node", RunOutcome.Succeeded(), CancellationToken.None).GetAwaiter().GetResult()
                    .Should().NotBeNull();
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobCompletionAbandoned").Count == 1, "the write was given up");

        var abandoned = node.Logged("JobCompletionAbandoned").Single();
        (abandoned.EventId.Id, abandoned.Level).Should().Be((2033, LogLevel.Error));
        abandoned.Message.Should().Contain(id.Value).And.Contain("the store no longer holds the job under this run's claim");
        node.Logged("JobCompletionLeaseRenewed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteWhoseAnswerWasLost_ThenFailingUntilTheLeaseRunsOut_IsRecognisedWhenTheRenewalIsRefused()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        store.OnCompleted = (_, _) =>
        {
            if (store.CompletionCalls == 0)
            {
                store.CompletionFailure = new IOException("deadlock victim");
                throw new IOException("the reply was lost after the store marked the job");
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobSucceeded").Count == 1, "the outcome was logged");

        store.Job(id).State.Should().Be(JobState.Succeeded);
        node.Logged("JobCompletionAbandoned").Should().BeEmpty("the earlier try had marked the job under this run");
        node.Logged("JobCompletionLeaseRenewed").Should().BeEmpty("the store refused the renewal of a job no longer processing");
    }

    [Theory]
    [Trait("Req", "REQ-127")]
    [InlineData(false, "the write still failed when the lease, renewed once for it, ran out again")]
    [InlineData(true, "the write still failed when the lease ran out again, after a renewal for it that failed too")]
    public async Task SuccessWriteThatNeverSucceeds_IsGivenUpWhenTheLeaseRenewedForItRunsOut_SayingWhy(bool renewalFails, string reason)
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CompletionFailure = new IOException("deadlock victim") };
        await using var node = await JobNode.StartAsync(store, worker: true);
        var lease = node.LeaseDuration;
        store.OnCompletion = _ =>
        {
            if (renewalFails && store.CompletionCalls == 0)
            {
                store.RenewFailure = new IOException("connection reset");
            }
        };

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        var start = node.Clock.GetUtcNow();
        await node.RunUntilAsync(() => node.Logged("JobCompletionAbandoned").Count == 1, "the write was given up");

        node.Logged("JobCompletionAbandoned").Single().Message.Should().Contain(id.Value).And.Contain(reason);
        node.Logged("JobCompletionLeaseRenewed").Should().HaveCount(renewalFails ? 0 : 1);
        var renewalFailed = node.Logged("JobCompletionLeaseRenewalFailed");
        renewalFailed.Should().HaveCount(renewalFails ? 1 : 0);
        if (renewalFails)
        {
            (renewalFailed[0].EventId.Id, renewalFailed[0].Level, renewalFailed[0].Exception).Should().Be((2048, LogLevel.Warning, (Exception)store.RenewFailure!));
        }

        (node.Clock.GetUtcNow() - start).Should().BeGreaterThanOrEqualTo(2 * lease, "the write was tried for the claim's lease and one more");
        store.Job(id).State.Should().Be(JobState.Processing, "the job is left to its lease");
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessWriteThatFails_WhileTheWorkerStops_IsGivenUpSayingTheWorkerIsStopping()
    {
        var gate = new WaitGate();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));

        var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => gate.Running == 1, "the job is running");
        store.CompletionFailure = new IOException("deadlock victim");
        var stopped = node.Host.StopAsync(Ct);
        gate.ReleaseAll();
        await stopped;

        var abandoned = node.Logged("JobCompletionAbandoned").Should().ContainSingle().Subject;
        abandoned.Message.Should().Contain(id.Value).And.Contain("the worker is stopping, so it tries no more");
        node.Logged("JobCompletionLeaseRenewed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "REQ-127")]
    public async Task RunWhoseJobWasEndedElsewhere_StopsRenewing_AndItsSuccessIsRefused()
    {
        var gate = new WaitGate();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var claims = new ConcurrentQueue<ClaimedJob>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                claims.Enqueue(claimed);
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the handler started");
            (await store.Inner.EndRunAsync(id, claims.Single().LeaseToken, "another-node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

            await node.RunUntilAsync(() => node.Logged("LeaseRenewalRefused").Count == 1, "the next renewal was refused", TimeSpan.FromSeconds(1));
            var renewals = store.RenewCalls;
            for (var i = 0; i < 70; i++)
            {
                node.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(1, Ct);
            }

            store.RenewCalls.Should().Be(renewals, "a refused run stops renewing");
            gate.Release(1);
            await node.RunUntilAsync(() => node.Logged("JobCompletionRefused").Count == 1, "the success write was refused");

            node.Logged("LeaseRenewalRefused").Single().Message.Should().Contain(id.Value);
            node.Logged("JobCompletionRefused").Single().Level.Should().Be(LogLevel.Warning);
            store.History(id)[^1].Node.Should().Be("another-node", "the refused run changed nothing");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task ClaimsThatFail_AreWarnedAboutOnceAMinute_RetriedEveryPollInterval_AndTheirRecoveryIsLogged()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { ClaimFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true);
        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;

        await node.RunUntilAsync(() => node.Clock.GetUtcNow() >= JobNode.Start.AddMinutes(3), "three minutes of failed claims");

        var warnings = node.Logged("ClaimFailed");
        warnings.Should().HaveCountGreaterThanOrEqualTo(2).And.HaveCountLessThanOrEqualTo(4, "at most one warning a minute");
        (warnings[0].EventId.Id, warnings[0].Level, warnings[0].Exception).Should().Be((2023, LogLevel.Warning, (Exception)failure));
        node.Logged("ClaimStillFailing").Count.Should().BeGreaterThan(100, "a claim is tried every PollInterval");
        store.Job(id).State.Should().Be(JobState.Enqueued);

        store.ClaimFailure = null;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran once claims worked again");
        node.Logged("ClaimRecovered").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task WorkerStoppedWhileAHandlerStillRuns_SaysSo_WhenTheHostStopsWaiting()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct);
            await node.RunUntilAsync(() => gate.Running == 1, "the handler started");

            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await node.Host.StopAsync(timeout.Token);

            var entry = node.Logged("WorkerStoppedWithRunningJobs").Should().ContainSingle().Subject;
            (entry.EventId.Id, entry.Level).Should().Be((2037, LogLevel.Warning));
            entry.Message.Should().Contain("1 jobs");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task WorkerWithNoJobRegistered_ClaimsNothing_AndSaysWhy()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        using var node = TestNode.Create(b => b.UseStore(store).AddWorker());

        await node.StartAsync();
        await Task.Delay(50, Ct);
        await node.StopAsync();

        store.ClaimCalls.Should().Be(0);
        node.WorkerIsRunning.Should().BeFalse();
        var entry = node.Logged("NothingToClaim").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2038, LogLevel.Warning));
    }
}
