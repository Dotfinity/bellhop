using Bellhop.Storage;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A node tells a store that pauses while it reconciles (<see cref="IReseedingStore"/>) that its worker starts,
/// once and before the worker's first claim or heartbeat pass, so only a worker node's store detects a reset and writes
/// the marker; a client-only node, and a worker a test harness drives without heartbeats, never tell it.
/// </summary>
public sealed class WorkerStartingTests
{
    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-507")]
    public async Task AWorkerNode_TellsTheStoreItsWorkerStarts_OnceAndBeforeItsFirstClaimAndPass()
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, worker: true, present: _ => store);

        await node.RunHeartbeatsAsync();

        var calls = store.Calls.ToList();
        calls.Where(c => c == "worker-starting").Should().ContainSingle();
        var starting = calls.IndexOf("worker-starting");
        calls.FindIndex(c => c == "claim").Should().BeGreaterThan(starting);
        calls.FindIndex(c => c.StartsWith("pass ", StringComparison.Ordinal)).Should().BeGreaterThan(starting);
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-507")]
    public async Task AClientOnlyNode_NeverTellsTheStoreAWorkerStarts_AndRunsNoPass()
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, present: _ => store);
        await node.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: TestContext.Current.CancellationToken);

        node.Clock.Advance(TimeSpan.FromMinutes(5));

        store.Calls.Should().NotContain(c => c == "worker-starting" || c.StartsWith("pass ", StringComparison.Ordinal) || c.StartsWith("reseeded", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-507")]
    public async Task AWorkerDrivenByATestHarness_NeverTellsTheStoreAWorkerStarts()
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, client: false, configure: b => b.AddWorkerDrivenByCaller(), present: _ => store);

        node.Clock.Advance(TimeSpan.FromMinutes(5));

        store.Calls.Should().NotContain("worker-starting", "a harness's worker sends no heartbeat, so it could never end a reconciliation");
    }

    private static ReseedingStore Store() => new(new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))));
}
