using Bellhop.Nodes;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Node metrics samples on a real store, shared by every store's tests: a running node writes one sample per
/// NodeSampleInterval, seen through the store spy every <see cref="JobNode"/> wraps its store in; worker nodes prune the
/// old samples and keep the young, each old one once however many prune at once; and a node without the worker prunes
/// none. Each node's clock starts at the store's time, in whole seconds, so no store's time resolution moves a sample.
/// </summary>
internal static class NodeSampleNodeChecks
{
    private const string _seeded = "seeded-node";

    // Unlike the retention run's pause, so the timers the checks count are the cleanup's own.
    private static readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(7);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ARunningNode_WritesExactlyOneSamplePerInterval_ThroughTheStoreAsync(ConformanceStore store)
    {
        var start = await StartTimeAsync(store);
        await using var node = await JobNode.StartAsync(store.Store, clock: start, recordTimers: true);
        var interval = NodeSampling.Interval(node);

        await NodeSampling.RunIntervalsAsync(node, 4);

        node.Store.SampleWrites.Should().Be(4, "the store saw exactly one write per interval");
        (await store.Store.AllNodeSamplesAsync(start, Ct)).Where(s => s.Node == node.Id).Select(s => s.TakenAt)
            .Should().Equal(Enumerable.Range(1, 4).Select(i => start + (i * interval)), "each write stored one sample, of its interval");
    }

    public static async Task AWorkerNodesPruning_RemovesTheSamplesOlderThanNodeSampleRetention_AndKeepsTheYoungerAsync(ConformanceStore store)
    {
        var start = await StartTimeAsync(store);
        await SeedAsync(store.Store, start.AddDays(-8), start.AddDays(-6), start.AddHours(-1));
        await using var node = await StartWorkerAsync(store.Store, start);

        await RunCleanupAsync(node);

        (await SeededAsync(store.Store, start)).Should().Equal([start.AddDays(-6), start.AddHours(-1)], "only the sample older than 7 days is removed");
        node.Logged("NodeSamplesRemoved").Should().ContainSingle().Which.Value("Removed").Should().Be(1);
    }

    public static async Task ANodeWithoutTheWorker_RemovesNoSample_HoweverOldAsync(ConformanceStore store)
    {
        var start = await StartTimeAsync(store);
        await SeedAsync(store.Store, start.AddDays(-30));
        await using var node = await JobNode.StartAsync(store.Store, clock: start);

        for (var i = 0; i < 20; i++)
        {
            node.Clock.Advance(TimeSpan.FromDays(30));
            await Task.Delay(5, Ct);
        }

        node.Store.SampleRemovals.Should().Be(0, "a node without the worker runs no background duty");
        (await SeededAsync(store.Store, start)).Should().Equal([start.AddDays(-30)], "however old the sample is");
    }

    public static async Task TwoWorkerNodesPruningAtOnce_RemoveEachOldSampleOnce_KeepEveryYoungOne_AndLogNoErrorAsync(ConformanceStore store)
    {
        var start = await StartTimeAsync(store);
        var old = Enumerable.Range(0, 600).Select(i => start.AddDays(-8).AddMinutes(-i)).ToArray();
        var young = Enumerable.Range(0, 30).Select(i => start.AddDays(-6).AddMinutes(i)).ToArray();
        await SeedAsync(store.Store, [.. old, .. young]);
        var other = await store.OpenNodeAsync(Ct);

        var nodes = await Task.WhenAll(StartWorkerAsync(store.Store, start), StartWorkerAsync(other, start));
        try
        {
            await RunCleanupAsync(nodes);

            (await SeededAsync(store.Store, start)).Should().Equal(young, "only the samples older than 7 days are removed");
            nodes.Sum(n => n.Logged("NodeSamplesRemoved").Sum(e => (int)e.Value("Removed")!)).Should().Be(old.Length, "each old sample is removed once");
            nodes.SelectMany(n => n.Logs.Entries).Should().NotContain(e => e.Level >= LogLevel.Error || e.EventId.Name == "RetentionCleanupFailed");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    /// <summary>The store's time in whole seconds, where the node's clock starts.</summary>
    private static async Task<DateTimeOffset> StartTimeAsync(ConformanceStore store)
    {
        var now = (await store.Store.GetUtcNowAsync(Ct)).ToUniversalTime();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    private static Task<JobNode> StartWorkerAsync(IJobStore store, DateTimeOffset start) =>
        JobNode.StartAsync(store, worker: true, claims: false, clock: start, recordTimers: true, configure: b => b.Configure(o => o.PollInterval = _pollInterval));

    /// <summary>
    /// Waits until each node's cleanup run at its start has ended, which it has once the wait for the next run begins,
    /// moving a node's clock only past each pause between batches it starts; no other time passes.
    /// </summary>
    private static Task RunCleanupAsync(params JobNode[] nodes)
    {
        var pausesPassed = new int[nodes.Length];
        bool Ended(JobNode node) => node.Timers!.StartsOf(RetentionCleanupDuty.Interval).Count >= 1;
        return Eventually.Async(
            () => nodes.All(Ended),
            "every worker node ended its cleanup run",
            () =>
            {
                for (var i = 0; i < nodes.Length; i++)
                {
                    if (!Ended(nodes[i]) && nodes[i].Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Count > pausesPassed[i])
                    {
                        pausesPassed[i]++;
                        nodes[i].Clock.Advance(RetentionCleanupDuty.BatchPause);
                    }
                }
            });
    }

    private static async Task SeedAsync(IJobStore store, params DateTimeOffset[] takenAt)
    {
        foreach (var at in takenAt)
        {
            await store.WriteNodeSampleAsync(
                new NodeSample { Node = _seeded, TakenAt = at, Cpu = 0.1, WorkingSet = 1024, GcHeap = 512, ThreadPoolQueue = 0, InFlight = 0 }, Ct);
        }
    }

    /// <summary>When each seeded sample still stored was taken, oldest first; none was taken more than a year before <paramref name="start"/>.</summary>
    private static async Task<IReadOnlyList<DateTimeOffset>> SeededAsync(IJobStore store, DateTimeOffset start) =>
        [.. (await store.AllNodeSamplesAsync(start.AddYears(-1), Ct)).Where(s => s.Node == _seeded).Select(s => s.TakenAt)];
}
