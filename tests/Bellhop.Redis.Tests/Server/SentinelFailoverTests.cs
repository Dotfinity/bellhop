using Bellhop.Hosting;
using Bellhop.Redis.Storage;

namespace Bellhop.Redis.Tests.Server;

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

        // Started once the failover is over: the Sentinel kills the normal clients of the server it promotes.
        await using var recorder = await MonitorRecorder.StartAsync("127.0.0.1", servers.Second, SecretScan.CanaryPassword, Ct);
        await Reconnections.UntilAnsweredAsync(store);

        store.Readiness.Server!.Aof.Should().BeTrue("the settings reported are the new primary's");
        host.Logged("ServerDetected").Should().HaveCount(2, "one per connection: the first primary's and the new primary's");
        host.Logged("PersistenceWithoutAof").Should().ContainSingle("only the first primary writes no append-only file");
        host.Host.Node().State.Should().Be(NodeState.Running);
        var sent = (await servers.RecordedAsync(recorder, servers.Second)).Where(l => l.Name == name && !l.Line.IsLua).Select(l => l.Line).ToList();
        RecordingChecks.Checks(sent).Should().Equal(["HELLO", "INFO", "EVAL return 1 0"], "the new primary is checked once, on the store's connection to it");
        sent.FindIndex(l => l.Command == "HGET").Should().BeGreaterThan(
            sent.FindIndex(l => l.Command == "EVAL" && l.Arguments[1] == RecordingChecks.ProbeScript), "the call's own read waits for the check");
    }
}
