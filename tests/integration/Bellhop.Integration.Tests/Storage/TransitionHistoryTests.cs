using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>Every change of a job's state is recorded once, in order, with its time, node and reason.</summary>
public sealed class TransitionHistoryTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-116")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-182")]
    public async Task ScheduledJobsAndJobsEnqueuedAtOnce_RecordTheirCreation_AndThePromotingNode()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var client = await JobNode.StartAsync(store);
        // The promoter serves no queue of these jobs, so a heartbeat pass that runs after the clock's 6-minute step would
        // otherwise mark the enqueued one Unroutable.
        await using var promoter = await JobNode.StartAsync(
            store, worker: true, claims: false, configuration: new Dictionary<string, string?> { ["Bellhop:UnroutableAfter"] = "01:00:00" });

        var later = (await client.Client.ScheduleAsync(new PlainJob("a", 1), JobNode.Start.AddMinutes(5), ct: Ct)).JobId;
        var past = (await client.Client.ScheduleAsync(new PlainJob("b", 2), JobNode.Start.AddMinutes(-5), ct: Ct)).JobId;
        storeClock.Now = JobNode.Start.AddMinutes(6);
        await promoter.RunPromotionAsync();

        store.History(later).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            (null, JobState.Scheduled, JobTransitionReason.Created, client.Id, JobNode.Start),
            (JobState.Scheduled, JobState.Enqueued, JobTransitionReason.Promoted, promoter.Id, JobNode.Start.AddMinutes(6)));
        store.History(past).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created, client.Id, JobNode.Start));
        client.Id.Should().NotBe(promoter.Id, "two Bellhop instances in one process have different node ids");
    }

    [Fact]
    [Trait("Req", "INV-116")]
    public async Task UnknownJob_HasNoHistory()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));

        (await store.GetJobHistoryAsync(new JobId("nope"), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "INV-116")]
    public async Task EveryStateChange_AppearsInTheHistoryExactlyOnce_InOrder_ForRandomTransitionSequencesOnSeveralNodes()
    {
        string[] nodes = ["node-a", "node-b", "node-c"];
        await RandomCases.ForAllAsync(40, async random =>
        {
            var clock = new ManualClock(JobNode.Start);
            IJobStore store = new InMemoryJobStore(clock);
            var expected = new Dictionary<JobId, List<(JobState? From, JobState To, JobTransitionReason Reason, string Node, DateTimeOffset At)>>();
            var due = new Dictionary<JobId, DateTimeOffset>();
            var held = new Dictionary<JobId, (string Node, string Token)>();

            JobState Current(JobId id) => expected[id][^1].To;

            for (var step = 0; step < 120; step++)
            {
                var node = random.Pick(nodes);
                var now = clock.Now;
                switch (random.Next(7))
                {
                    case 0 or 1:
                        TimeSpan? delay = random.Chance() ? TimeSpan.FromSeconds(random.Next(-60, 120)) : null;
                        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: delay), node, Ct)).JobId;
                        var state = delay > TimeSpan.Zero ? JobState.Scheduled : JobState.Enqueued;
                        expected[id] = [(null, state, JobTransitionReason.Created, node, now)];
                        if (state == JobState.Scheduled)
                        {
                            due[id] = now + delay!.Value;
                        }

                        break;
                    case 2:
                        foreach (var promoted in (await store.PromoteDueJobsAsync(random.Next(1, 4), TimeSpan.FromSeconds(1), node, Ct)).Promoted)
                        {
                            Current(promoted).Should().Be(JobState.Scheduled);
                            due[promoted].Should().BeOnOrBefore(now);
                            expected[promoted].Add((JobState.Scheduled, JobState.Enqueued, JobTransitionReason.Promoted, node, now));
                        }

                        break;
                    case 3 or 4:
                        if (await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], _lease), Ct) is { } claimed)
                        {
                            Current(claimed.Job.Id).Should().Be(JobState.Enqueued);
                            expected[claimed.Job.Id].Add((JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, node, now));
                            held[claimed.Job.Id] = (node, claimed.LeaseToken);
                        }

                        break;
                    case 5 when held.Count > 0:
                        var (job, (owner, token)) = random.Pick(held.ToList());
                        if (random.Next(4) == 0)
                        {
                            (await store.EndRunAsync(job, token + "-stale", owner, RunOutcome.Succeeded(), Ct)).Should().BeNull("a write under another token changes nothing");
                            break;
                        }

                        (await store.EndRunAsync(job, token, owner, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                        expected[job].Add((JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, owner, now));
                        held.Remove(job);
                        break;
                    default:
                        clock.Now = now.AddSeconds(random.Next(0, 30));
                        break;
                }
            }

            foreach (var (id, transitions) in expected)
            {
                (await store.GetJobHistoryAsync(id, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(transitions);
                store.Job(id).State.Should().Be(transitions[^1].To, "the last transition is the job's state");
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-105")]
    [Trait("Req", "REQ-102")]
    [Trait("Req", "REQ-126")]
    public async Task ClaimsAndRenewals_EndTheLeaseByTheStoresClock_NeverTheNodes_ForRandomClockOffsets()
    {
        await RandomCases.ForAllAsync(12, async random =>
        {
            var offset = TimeSpan.FromSeconds(random.Next(-36_000, 36_001));
            var lease = TimeSpan.FromSeconds(random.Next(3, 300));
            var storeClock = new FollowingClock { Offset = offset };
            var observed = new ObservedStore(new InMemoryJobStore(storeClock));
            var gate = new WaitGate();
            var node = JobNode.Create(
                observed,
                worker: true,
                configure: b => b.AddWaitJobs(gate).Configure(o => o.LeaseDuration = lease));
            storeClock.Source = node.Clock;
            var renewals = new ConcurrentQueue<DateTimeOffset?>();
            observed.OnRenew = (_, expiry) => renewals.Enqueue(expiry);
            var id = (await observed.CreateJobAsync(new NewJob("WaitJob", """{"Number":1}""", "default"), "client", Ct)).JobId;
            await using (node)
            {
                await node.Host.StartAsync(Ct);
                try
                {
                    await Eventually.Async(() => gate.Running == 1, "the job was claimed at the node's first poll");
                    var claimedAt = node.Clock.GetUtcNow();
                    observed.Job(id).LeaseExpiresAt.Should().Be(claimedAt + offset + lease, $"the store's clock is {offset} from the node's");

                    // The heartbeat's timer exists once the handler runs, so one step is exactly one interval.
                    node.Clock.Advance(lease / 3);
                    await Eventually.Async(() => renewals.Count == 1, "the lease was renewed");
                    renewals.Single().Should().Be(claimedAt + (lease / 3) + offset + lease);
                    observed.Job(id).LeaseExpiresAt.Should().Be(renewals.Single());
                }
                finally
                {
                    gate.ReleaseAll();
                }
            }
        });
    }
}
