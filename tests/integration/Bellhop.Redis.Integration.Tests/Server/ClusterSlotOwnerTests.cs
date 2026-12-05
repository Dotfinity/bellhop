using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// On a Cluster whose server that owns the store's slot the client cannot reach, the client routes the slot to whichever
/// other primary it picks; the store must not take that primary for the owner.
/// </summary>
/// <remarks>
/// The owner stays up for the Cluster, the admin connection and the recorder: only the test's user is deleted on it, so
/// the store's connections to it drop and cannot come back, and the Cluster does not fail over.
/// </remarks>
[Collection(ServerWideTests.Name)]
public sealed class ClusterSlotOwnerTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-64")]
    [Trait("Req", "REQ-500")]
    public async Task OwnerTheClientCannotReach_IsAnOutage_NeverAnotherPrimaryChecked_UntilTheOwnerIsBack()
    {
        if (Server.Target.Topology != RedisTopology.Cluster)
        {
            Assert.Skip($"The run's topology is {Server.Target.Topology}, and only a Cluster routes the store's slot to a server of its own.");
        }

        var user = Scope.Stem + "-owner";
        await Server.SetUserAsync(user, SecretScan.CanaryPassword, "~*", "&*", "+@all");
        try
        {
            var connectionString = Scope.ConnectionString("user=" + user);
            await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());
            await host.StartAsync();
            var store = (RedisJobStore)host.Store;
            var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
            var owner = await store.Readiness.GetServerAsync(Ct);

            await Server.AdminServer.ExecuteAsync("ACL", "DELUSER", user);
            await Polling.UntilAsync(() => Task.FromResult(!owner.IsConnected), "the store's client reports the owner disconnected", TimeSpan.FromSeconds(60));
            var routed = multiplexer.GetServer(store.Keys.StoreRoute, flags: CommandFlags.DemandMaster);
            var refusals = new List<RedisConnectionException>();
            for (var call = 0; call < 3; call++)
            {
                refusals.Add((await FluentActions.Awaiting(() => store.Readiness.GetServerAsync(Ct)).Should().ThrowAsync<RedisConnectionException>()).Which);
            }

            var outage = (store.Readiness.State, host.Logged("ServerDetected").Count);

            await Server.SetUserAsync(user, SecretScan.CanaryPassword, "~*", "&*", "+@all");
            IServer? back = null;
            await Polling.UntilAsync(
                async () =>
                {
                    try
                    {
                        back = await store.Readiness.GetServerAsync(Ct);
                        return true;
                    }
                    catch (RedisConnectionException)
                    {
                        return false;
                    }
                },
                "the store is ready on the owner again",
                TimeSpan.FromSeconds(60));

            routed.EndPoint.Should().NotBe(owner.EndPoint, "the client routes the slot of a disconnected owner to another primary");
            refusals.Should().AllSatisfy(r => r.Message.Should().Contain("hash slot"));
            outage.Should().Be((RedisStoreState.Connecting, 1), "no server but the owner is checked or logged as the store's");
            back!.EndPoint.Should().Be(owner.EndPoint);
            store.Readiness.State.Should().Be(RedisStoreState.Ready);
        }
        finally
        {
            await Server.DeleteUserAsync(user);
        }
    }
}
