using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Nodes;

/// <summary>Only a node with the worker registered ever claims or runs a job.</summary>
public sealed class NoWorkerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-20")]
    [Trait("Req", "SCN-120")]
    public async Task NodeWithTheClientAndAHandlerButNoWorker_NeverClaimsOrRunsTheJob_UntilAWorkerNodeJoins()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var apiGate = new WaitGate();
        var api = new ObservedStore(store);
        await using var web = await JobNode.StartAsync(api, worker: false, configure: b => b.AddWaitJobs(apiGate));
        var j = (await web.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;

        for (var i = 0; i < 200; i++)
        {
            storeClock.Now = storeClock.Now.AddDays(5);
            web.Clock.Advance(TimeSpan.FromDays(5));
            await Task.Delay(1, Ct);
        }

        store.Job(j).State.Should().Be(JobState.Enqueued);
        api.ClaimCalls.Should().Be(0, "a node without the worker makes no claim call");
        apiGate.Constructed.Should().Be(0, "its handler is never constructed");

        var workerGate = new WaitGate();
        workerGate.ReleaseAll();
        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(workerGate));
        await worker.RunUntilAsync(() => store.Job(j).State == JobState.Succeeded, "the worker node ran the job");

        store.History(j).Single(t => t.Reason == JobTransitionReason.Claimed).Node.Should().Be(worker.Id);
        apiGate.Constructed.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-20")]
    public async Task EveryClaimAndExecution_HappensOnANodeWithTheWorker_ForRandomRegistrations()
    {
        await RandomCases.ForAllAsync(10, async random =>
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var nodes = new List<(JobNode Node, ObservedStore Store, WaitGate Gate, bool Worker)>();
            try
            {
                var count = random.Next(2, 5);
                for (var i = 0; i < count; i++)
                {
                    var worker = random.Chance();
                    var client = worker || random.Chance();
                    var gate = new WaitGate();
                    gate.ReleaseAll();
                    var observed = new ObservedStore(store);
                    nodes.Add((await JobNode.StartAsync(observed, worker, client, b => b.AddWaitJobs(gate)), observed, gate, worker));
                }

                var creator = nodes.FirstOrDefault(n => n.Node.Host.Services.GetService<IJobClient>() is not null).Node;
                var ids = new List<JobId>();
                for (var i = 0; creator is not null && i < 6; i++)
                {
                    ids.Add((await creator.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
                }

                var workers = nodes.Where(n => n.Worker).ToList();
                if (workers.Count > 0)
                {
                    await Eventually.Async(
                        () => ids.All(id => store.Job(id).State == JobState.Succeeded),
                        "every job succeeded",
                        () => workers.ForEach(w => w.Node.Clock.Advance(w.Node.PollInterval)));
                }
                else
                {
                    foreach (var (node, _, _, _) in nodes)
                    {
                        node.Clock.Advance(TimeSpan.FromDays(1));
                    }

                    await Task.Delay(20, Ct);
                    ids.Should().OnlyContain(id => store.Job(id).State == JobState.Enqueued, "no node has the worker");
                }

                var workerIds = workers.Select(w => w.Node.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var id in ids)
                {
                    store.History(id).Where(t => t.Reason == JobTransitionReason.Claimed).Should().OnlyContain(t => workerIds.Contains(t.Node));
                }

                foreach (var (_, observed, gate, _) in nodes.Where(n => !n.Worker))
                {
                    (observed.ClaimCalls, gate.Constructed).Should().Be((0, 0), "a node without the worker neither claims nor runs");
                }
            }
            finally
            {
                foreach (var (node, _, _, _) in nodes)
                {
                    await node.DisposeAsync();
                }
            }
        });
    }
}
