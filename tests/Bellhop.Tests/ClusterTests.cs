namespace Bellhop.Tests;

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
}
