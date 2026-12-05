using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// A job whose cancellation was requested while its node was cut off from the store: its lease's end decides it, and
/// the cut-off node's run, once it can reach the store again, is fenced, warned about and recorded. Worker nodes over
/// one in-memory store, with fake clocks; a node is cut off by making all of its store calls fail.
/// </summary>
public sealed class CancelledLeaseTests
{
    private static readonly TimeSpan _defaultLease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "SCN-122")]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "REQ-169")]
    [InlineData(5, JobState.Cancelled)]
    [InlineData(1, JobState.DeadLettered)]
    public async Task RequestedJobOfANodeCutOffFromTheStore_IsCancelledByAnotherNodeWhenItsLeaseEnds_OrDeadLetteredAtItsLastAttempt_AndNeverClaimedAgain(
        int maxAttempts, JobState expected)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB, eventsB) = (new WaitGate(), new WaitGate(), new EventLog());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gateA));
        await using var b = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gateB).AddObserver<FailureObserver>(eventsB));
        await using var operatorNode = await JobNode.StartAsync(shared);
        try
        {
            // B's first claim runs in the background; once it has found nothing, B waits on its own clock, which only the
            // test moves, so it cannot take the job from A.
            await Eventually.Async(() => b.Store.ClaimsAnsweredBy(b.Id) >= 1, "node B's first claim found nothing");
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { MaxAttempts = maxAttempts }, Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1 && shared.Job(id).LeaseOwner == a.Id, "node A started the job");
            a.Store.CutOff(new IOException("node A is cut off"));

            (await operatorNode.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing, "the request is recorded though node A cannot hear it");
            shared.Job(id).CancellationRequested.Should().BeTrue();
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => eventsB.Of(id).Count == 1, "node B took the job back");

            var job = shared.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((expected, 1, (string?)null));
            var last = shared.History(id)[^1];
            (last.From, last.To, last.Reason, last.Node, last.Failure).Should().Be(
                (JobState.Processing, expected, JobTransitionReason.Interrupted, b.Id, (JobFailure?)null));
            var heard = eventsB.Of(id).Single();
            (heard.Event, heard.Job.Node).Should().Be((expected == JobState.Cancelled ? "OnCancelled" : "OnDeadLettered", b.Id));
            eventsB.States[$"{heard.Event} {id} 1"].Should().Be((expected, 1), "the event comes after the store moved the job");
            if (expected == JobState.Cancelled)
            {
                var logged = b.Logged("JobCancelledOnLeaseExpiry").Should().ContainSingle().Subject;
                (logged.EventId.Id, logged.Level, logged.Value("JobId")).Should().Be((2079, LogLevel.Warning, (object?)id));
            }
            else
            {
                b.Logged("JobDeadLettered").Should().ContainSingle();
            }

            b.Logged("JobInterrupted").Should().BeEmpty("the job is not enqueued again");

            await b.RunRecoveryAsync();
            await b.RunUntilAsync(() => b.Store.ClaimsAnsweredBy(b.Id) >= 3, "node B polled for jobs");
            gateB.Started.Should().BeEmpty("the job is never claimed again");
            shared.History(id).Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1);
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "SCN-125")]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "INV-106")]
    public async Task LeaseLostRunOfAJobCancelledOnRecovery_IsFencedWhenThePartitionHeals_AndItsAttemptRecordsTheLostLease()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gate1, gate2) = (new WaitGate(), new WaitGate());
        await using var n1 = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gate1).AddWorker(o => o.Concurrency = 1));
        await using var n2 = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gate2));
        try
        {
            // A timeout far beyond the test's fake time, so only the lost lease can give the slot back.
            // n2's first claim runs in the background; once it has found nothing, n2 waits on its own clock, which only the
            // test moves, so it cannot take the job from n1.
            await Eventually.Async(() => n2.Store.ClaimsAnsweredBy(n2.Id) >= 1, "n2's first claim found nothing");
            var id = (await n1.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct)).JobId;
            await n1.RunUntilAsync(() => gate1.Running == 1 && shared.Job(id).LeaseOwner == n1.Id, "n1 started the job");
            n1.Store.CutOff(new IOException("n1 is partitioned"));

            (await n2.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing);
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await n2.RunUntilAsync(() => shared.Job(id).State == JobState.Cancelled, "n2 cancelled the job on its lease's end");
            var cancelled = shared.Job(id);
            var transitions = shared.History(id).Count;
            cancelled.LeaseOwner.Should().BeNull("the job was cancelled with no new lease token");

            n1.Store.CutOff(null);
            await n1.RunUntilAsync(() => n1.Logged("HandlerLostLease").Count == 1, "n1's heartbeat for the job was refused", _defaultLease / 3);

            shared.Job(id).Should().BeEquivalentTo(cancelled, "the job is still Cancelled and unchanged");
            shared.History(id).Should().HaveCount(transitions, "the record is not a transition");
            shared.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.LeaseLost);
            var lost = n1.Logged("HandlerLostLease").Single();
            (lost.EventId.Id, lost.Level, lost.Value("JobId"), lost.Value("Attempt"), lost.Value("Node"))
                .Should().Be((2089, LogLevel.Warning, (object?)id, (object?)1, (object?)n1.Id));

            var lostAt = n1.Clock.GetUtcNow();
            var next = (await n1.Client.EnqueueAsync(new WaitJob(2), ct: Ct)).JobId;
            await n1.RunUntilAsync(() => gate1.Started.Contains(2), "n1's one slot ran another job");
            n1.Clock.GetUtcNow().Should().BeOnOrBefore(lostAt + (2 * n1.PollInterval), "the slot came back when the heartbeat was refused");
            gate1.Running.Should().Be(2, "the lease-lost handler runs on outside n1's concurrency limit of 1");
            shared.Job(next).LeaseOwner.Should().Be(n1.Id);

            gate1.Release(1);
            await n1.RunUntilAsync(() => n1.Logged("JobCompletionRefused").Count == 1, "the lease-lost run's success was refused");
            shared.Job(id).Should().BeEquivalentTo(cancelled);
            n1.Logged("HandlerLostLease").Should().ContainSingle();
        }
        finally
        {
            gate1.ReleaseAll();
            gate2.ReleaseAll();
        }
    }
}
