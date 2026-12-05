using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// After the server restarts, empty and with an empty script cache, the store reconnects and its next call loads the
/// scripts again by EVAL after NOSCRIPT, with no error reaching the caller. The restart is of a container of
/// this class's own; the server the other tests share is never restarted.
/// </summary>
public sealed class ServerRestartTests(DedicatedRedisServer server) : IClassFixture<DedicatedRedisServer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-53")]
    public async Task AfterARestart_TheStoreReconnects_AndItsNextCallLoadsTheScriptsAgain_WithNoErrorReachingTheCaller()
    {
        if (!server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), which it never restarts.");
        }

        await using var scope = await RedisTestScope.CreateAsync(server);
        var store = scope.CreateStore();
        (await store.MigrateAsync(Ct)).Should().HaveCount(1);
        (await scope.ViolationsAsync()).Should().BeEmpty();
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);

        await server.RestartAsync();
        scope.RecorderRestarted();
        (await server.AdminDatabase.KeyExistsAsync(store.Keys.Store)).Should().BeFalse("the server came back empty");
        // IsConnected can still be true from before the restart, so the store is asked until it answers again. While
        // the client reconnects, its GetServer, which routes TIME, throws InvalidOperationException rather than waiting.
        await Polling.UntilAsync(
            async () =>
            {
                try
                {
                    await store.GetUtcNowAsync(Ct);
                    return multiplexer.IsConnected;
                }
                catch (Exception exception) when (exception is RedisConnectionException or RedisTimeoutException or InvalidOperationException)
                {
                    return false;
                }
            },
            "the store reconnected");

        var applied = await store.MigrateAsync(Ct);
        var afterRestart = RecordingChecks.WithoutDetection(await scope.RecordedAsync()).Where(l => l.Command is "EVAL" or "EVALSHA").Select(l => l.Command).ToList();
        var again = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal([1], "the store migrated the empty server again");
        afterRestart.Should().Equal(["EVALSHA", "EVAL", "EVALSHA", "EVAL"], "each script was loaded once, after the server answered NOSCRIPT");
        again.Should().BeEmpty();
        RecordingChecks.WithoutDetection(await scope.RecordedAsync()).Where(l => l.Command is "EVAL" or "EVALSHA").Select(l => l.Command)
            .Should().Equal(["EVALSHA", "EVAL", "EVALSHA", "EVAL", "EVALSHA"], "the next call used EVALSHA alone");
        (await scope.ViolationsAsync()).Should().BeEmpty();
    }
}
