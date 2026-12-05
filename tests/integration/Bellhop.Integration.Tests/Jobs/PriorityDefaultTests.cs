using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Jobs;

/// <summary>A job's priority: 0 unless the call, the fluent configuration or the attribute sets one.</summary>
public sealed class PriorityDefaultTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-108")]
    [Trait("Req", "INV-111")]
    public async Task AJobWithoutAPriority_IsStoredAtZero_AndClaimedInEnqueueOrderAmongThePriorityZeroJobsOfItsQueue()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        var a = (await node.Client.EnqueueAsync(new BareJob(), ct: Ct)).JobId;
        var b = (await node.Client.EnqueueAsync(new BareJob(), new EnqueueOptions { Priority = 0 }, Ct)).JobId;
        var c = (await node.Client.EnqueueAsync(new BareJob(), new EnqueueOptions(), Ct)).JobId;

        new[] { a, b, c }.Select(id => store.Job(id).Priority).Should().Equal(0, 0, 0);
        var claim = new JobClaim("node", [BellhopWorkerOptions.DefaultQueue], ["BareJob"], _lease);
        var order = new List<JobId>();
        while (await ((IJobStore)store).ClaimJobAsync(claim, Ct) is { } claimed)
        {
            order.Add(claimed.Job.Id);
        }

        order.Should().Equal(a, b, c);
    }

    [Fact]
    [Trait("Req", "REQ-108")]
    [Trait("Req", "INV-123")]
    [Trait("Req", "INV-111")]
    public async Task APrioritySetFluently_WinsOverTheAttribute_AndOneGivenPerEnqueue_WinsOverBoth()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.ConfigureJob<AttributedJob>(job => job.Priority(3)));

        var bare = (await node.Client.EnqueueAsync(new BareJob(), new EnqueueOptions { Queue = "q" }, Ct)).JobId;
        var fluent = (await node.Client.EnqueueAsync(new AttributedJob(), new EnqueueOptions { Queue = "q" }, Ct)).JobId;
        var perEnqueue = (await node.Client.EnqueueAsync(new AttributedJob(), new EnqueueOptions { Queue = "q", Priority = 9 }, Ct)).JobId;

        (store.Job(bare).Priority, store.Job(fluent).Priority, store.Job(perEnqueue).Priority).Should().Be((0, 3, 9), "[Priority(7)] is overridden");
        // Both AttributedJobs carry [Concurrency("smtp")], a mutex unless its Max admits them both at once.
        await ((IJobStore)store).SetConcurrencyKeyMaxAsync("smtp", 2, Ct);
        var claim = new JobClaim("node", ["q"], ["BareJob", "AttributedJob"], _lease);
        var order = new List<JobId>();
        while (await ((IJobStore)store).ClaimJobAsync(claim, Ct) is { } claimed)
        {
            order.Add(claimed.Job.Id);
        }

        order.Should().Equal(perEnqueue, fluent, bare);
    }
}
