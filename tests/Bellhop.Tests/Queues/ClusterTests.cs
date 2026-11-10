namespace Bellhop.Tests.Queues;

/// <summary>
/// The <see cref="Cluster"/> tooling that the queue tests' concurrency checks rest on: it has to do what those tests
/// assume, or their assertions prove less than they claim.
/// </summary>
public sealed class ClusterTests
{
    [Fact]
    [Trait("Req", "INV-107")]
    public async Task Waiting_HoldsOnlyTheStartedHandlersNotYetReleased()
    {
        await using var cluster = await Cluster.StartAsync([3], ["q"], released: false);
        for (var i = 0; i < 3; i++)
        {
            await cluster.EnqueueAsync(i, "q");
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count == 3, "every handler started");
        cluster.Release(1);

        cluster.Waiting.Should().BeEquivalentTo([0, 2], "a released handler frees no further slot when picked again");
        cluster.Started.Should().BeEquivalentTo([0, 1, 2]);
    }

    [Fact]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-114")]
    public async Task PollAsync_WaitsForEachFreeNodeToFinishAClaimBegunAfterTheRound_AndNotForAFullNode()
    {
        await using var cluster = await Cluster.StartAsync([1, 1], ["q"], released: false);
        var job = await cluster.EnqueueAsync(1, "q");
        await cluster.RunUntilAsync(() => cluster.Started.Count == 1, "the job started");
        var full = cluster.Job(job).LeaseOwner!;
        var free = cluster.Workers.Select(w => w.Node.Id).Single(id => id != full);
        var (fullBefore, freeBefore) = (cluster.Store.ClaimsAnsweredBy(full), cluster.Store.ClaimsAnsweredBy(free));

        await cluster.PollAsync(2, TimeSpan.FromSeconds(10));

        cluster.Store.ClaimsAnsweredBy(free).Should().BeGreaterThanOrEqualTo(freeBefore + 4, "each round needs two answered claims, the second begun after the round");
        cluster.Store.ClaimsAnsweredBy(full).Should().Be(fullBefore, "a node with no free slot does not poll");
    }

    [Fact]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-114")]
    public async Task PollAsync_Throws_WhenANodeWithAFreeSlotMakesNoClaim()
    {
        await using var cluster = await Cluster.StartAsync([1], ["q"]);
        await cluster.Workers[0].Node.Host.StopAsync(TestContext.Current.CancellationToken);

        // Otherwise a "still not claimed" assertion after the poll would pass without any claim having been tried.
        await cluster.Invoking(c => c.PollAsync(1, TimeSpan.FromMilliseconds(500))).Should().ThrowAsync<TimeoutException>();
    }
}
