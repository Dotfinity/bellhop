using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The suite's server, on whatever topology the run targets, with an evicting maxmemory-policy on the server that holds
/// the store's keys: a starting node fails for that reason, as it does on one server. The policy is the whole server's,
/// so the class runs alone; a server the suite was given is never changed.
/// </summary>
[Collection(ServerWideTests.Name)]
public sealed class EvictingServerTests(RedisServer server) : RedisTest(server)
{
    // The test checks that a refused server gets nothing written.
    protected override bool SeedsGeneration => false;

    [Fact]
    [Trait("Req", "REQ-511")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "TECH-64")]
    public async Task EvictingPolicyOnTheServerThatHoldsTheKeys_FailsTheStart_NamingMaxmemoryPolicy_WithNothingWritten()
    {
        if (!Server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), whose settings it never changes.");
        }

        // Only the server of the keys: a store that checked another primary of a Cluster would start.
        await Server.AdminServer.ExecuteAsync("CONFIG", "SET", "maxmemory-policy", "allkeys-lru");
        try
        {
            await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker());

            var failure = await host.TryStartAsync();

            failure.Should().NotBeNull();
            Chain(failure!).OfType<StoreServerRefusedException>().Should().ContainSingle()
                .Which.Message.Should().Contain("maxmemory-policy").And.Contain("allkeys-lru");
            host.Host.Node().State.Should().Be(NodeState.StartupFailed);
            host.Logged("NodeRunning").Should().BeEmpty();
            (await Scope.KeysAsync()).Should().BeEmpty("the check comes before anything the store writes");
        }
        finally
        {
            await Server.AdminServer.ExecuteAsync("CONFIG", "SET", "maxmemory-policy", "noeviction");
        }
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
