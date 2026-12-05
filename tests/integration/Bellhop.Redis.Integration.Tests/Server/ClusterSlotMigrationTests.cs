using System.Net;
using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// While a Cluster moves a slot to another primary, a key already moved is answered with an ASK redirect, which the
/// client follows by sending ASKING before the command on the server the redirect names. Every key of a store is in one
/// slot, so a resharding that moves it moves the whole store: the documented Cluster grant must let the store's user
/// follow the redirect.
/// </summary>
/// <remarks>
/// The test moves one job's key alone, with CLUSTER SETSLOT MIGRATING and IMPORTING and MIGRATE, as a resharding does
/// key by key, and puts the key and the slot back where they started before it asserts, so the rest of the run is not
/// affected.
/// </remarks>
[Collection(ServerWideTests.Name)]
public sealed class ClusterSlotMigrationTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-64")]
    public async Task KeyMovedWhileItsSlotMigrates_IsReadThroughTheAskRedirect_WithTheDocumentedGrant_AndRefusedWithoutAsking()
    {
        if (Server.Target.Topology != RedisTopology.Cluster)
        {
            Assert.Skip($"The run's topology is {Server.Target.Topology}, and only a Cluster moves a slot between servers.");
        }

        if (!Server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}); MIGRATE needs the password of the servers it starts.");
        }

        var documented = Scope.Stem + "-documented";
        var withoutAsking = Scope.Stem + "-no-asking";
        string[] grant = [.. RedisAclGrants.DataServerRules(RedisTopology.Cluster)];
        await Server.SetUserAsync(documented, SecretScan.CanaryPassword, grant);
        await Server.SetUserAsync(withoutAsking, SecretScan.CanaryPassword, [.. grant.Where(r => r != "+asking")]);
        var source = Server.AdminServer;
        var target = Server.Admin.GetServers().First(s => s is { IsConnected: true, IsReplica: false } && !s.EndPoint.Equals(source.EndPoint));
        var (migrating, importing, restored) = (false, false, false);
        RedisKey key = default;
        var slot = -1;

        // The owner leaves MIGRATING before the key goes back to it: while migrating, it answers a key it does not hold
        // with ASK, even MIGRATE's own restore.
        async Task RestoreAsync()
        {
            restored = true;
            if (migrating)
            {
                await source.ExecuteAsync("CLUSTER", "SETSLOT", slot, "STABLE");
            }

            if (importing)
            {
                await target.ExecuteAsync("MIGRATE", "127.0.0.1", Port(source.EndPoint), "", 0, 5000, "AUTH", SecretScan.CanaryPassword, "KEYS", key.ToString());
                await target.ExecuteAsync("CLUSTER", "SETSLOT", slot, "STABLE");
            }
        }

        var store = Scope.CreateStore(settings: "user=" + documented);
        var refused = Scope.CreateStore(settings: "user=" + withoutAsking);
        try
        {
            var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            (await refused.GetJobAsync(id, Ct)).Should().NotBeNull("the user without ASKING reads the job while its slot stays put");
            key = store.Keys.Job(id);
            slot = HashSlots.Slot(key.ToString());

            await target.ExecuteAsync("CLUSTER", "SETSLOT", slot, "IMPORTING", await NodeIdAsync(source));
            importing = true;
            await source.ExecuteAsync("CLUSTER", "SETSLOT", slot, "MIGRATING", await NodeIdAsync(target));
            migrating = true;
            var moved = (string?)await source.ExecuteAsync(
                "MIGRATE", "127.0.0.1", Port(target.EndPoint), "", 0, 5000, "AUTH", SecretScan.CanaryPassword, "KEYS", key.ToString());
            var read = await store.GetJobAsync(id, Ct);
            Exception? refusal = null;
            try
            {
                await refused.GetJobAsync(id, Ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                refusal = exception;
            }

            var denied = await DeniedAsync(target, withoutAsking);
            await RestoreAsync();
            var back = await refused.GetJobAsync(id, Ct);

            moved.Should().Be("OK", "the job's key moved to the other primary");
            read.Should().NotBeNull("the documented grant follows the ASK redirect to the key's new server");
            read!.Id.Should().Be(id);
            denied.Should().Contain("asking", "the key's new server refused ASKING to the user without it");
            refusal.Should().BeOfType<RedisServerException>()
                .Which.Message.Should().Contain("MOVED", "without ASKING the key's new server sends the read back to the slot's owner, and the client follows one redirect");
            back.Should().NotBeNull("the key and its slot are back where they started");
        }
        finally
        {
            if (!restored)
            {
                await RestoreAsync();
            }

            // Deleting a user closes its connections: the stores go first, so none is left reconnecting.
            await store.DisposeAsync();
            await refused.DisposeAsync();
            await Server.DeleteUserAsync(documented);
            await Server.DeleteUserAsync(withoutAsking);
        }
    }

    /// <summary>What the server's ACL LOG records <paramref name="user"/> was refused.</summary>
    private static async Task<IReadOnlyList<string>> DeniedAsync(IServer server, string user) =>
    [
        .. ((RedisResult[])(await server.ExecuteAsync("ACL", "LOG"))!)
            .Select(e => e.ToDictionary())
            .Where(e => e["username"].ToString() == user)
            .Select(e => e["object"].ToString()),
    ];

    private static async Task<string> NodeIdAsync(IServer server) => (string)(await server.ExecuteAsync("CLUSTER", "MYID"))!;

    private static int Port(EndPoint endPoint) => endPoint switch
    {
        IPEndPoint ip => ip.Port,
        DnsEndPoint dns => dns.Port,
        var other => throw new InvalidOperationException($"The server is at {other}."),
    };
}
