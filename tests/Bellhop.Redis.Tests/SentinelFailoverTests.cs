using Bellhop.Hosting;

namespace Bellhop.Redis.Tests;

/// <summary>
/// A node that reaches its primary through a Sentinel, with a primary and a replica and the Sentinel in a container of
/// this class's own: after a Sentinel failover the store checks the new primary before its next call goes through, and
/// reports that server's settings.
/// </summary>
public sealed class SentinelFailoverTests(ReplicatedRedisServer servers) : IClassFixture<ReplicatedRedisServer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-503")]
    public async Task SentinelFailover_TheStoreChecksTheNewPrimaryBeforeItsNextCall_AndReportsThatServersSettings()
    {
        if (!servers.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}); it starts no Sentinel then.");
        }

        await servers.StartSentinelAsync();
        await servers.Admin(servers.Second).ExecuteAsync("CONFIG", "SET", "appendonly", "yes");
        var name = $"bt-{Guid.NewGuid():N}";
        await using var host = RedisHost.Create(b => b.UseRedis(servers.SentinelConnectionString + ",name=" + name, o => o.KeyPrefix = $"bt-{Guid.NewGuid():N}:").AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        store.Readiness.Server!.Aof.Should().BeFalse("the first primary writes no append-only file");

        await servers.SentinelFailoverAsync();
        await Reconnections.UntilConnectingAsync(store);
        await Reconnections.UntilAnsweredAsync(store);

        store.Readiness.Server!.Aof.Should().BeTrue("the settings reported are the new primary's");
        host.Logged("ServerDetected").Should().HaveCountGreaterThanOrEqualTo(2, "the new primary was checked");
        host.Logged("PersistenceWithoutAof").Should().ContainSingle("only the first primary writes no append-only file");
        host.Host.Node().State.Should().Be(NodeState.Running);
    }
}
