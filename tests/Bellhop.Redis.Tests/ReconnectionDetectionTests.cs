using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// A lost connection makes the store Connecting, also from Reconciling, and the first call on the new connection checks
/// the server again (HELLO, INFO, the trivial script) before its own commands, once per connection: after the store's
/// connection is killed and after the server restarts. The restart is of a container of this class's own.
/// </summary>
public sealed class ReconnectionDetectionTests(DedicatedRedisServer server) : IClassFixture<DedicatedRedisServer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-69")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledConnection_MakesTheStoreConnecting_AndTheNextCallChecksTheServerAgain_BeforeItsOwnCommands(bool reconciling)
    {
        SkipWithoutContainer();
        await using var scope = await RedisTestScope.CreateAsync(server);
        var connectionString = scope.ConnectionString();
        var store = scope.Own(new RedisJobStore(
            new RedisConnection(connectionString), scope.Options(), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, timeOffset: scope.TimeOffset));
        await store.GetSchemaAsync(Ct);
        if (reconciling)
        {
            store.Readiness.EnterReconciling().Should().BeTrue();
        }

        var before = (await scope.RecordedAsync()).Count;

        await Reconnections.KillAndReconnectAsync(server.AdminServer, Reconnections.ClientName(connectionString), await store.Connection.GetMultiplexerAsync(Ct));
        store.Readiness.State.Should().Be(RedisStoreState.Connecting, "the lost connection ended the check it passed");
        await Reconnections.UntilAnsweredAsync(store);
        await store.GetSchemaAsync(Ct);

        store.Readiness.State.Should().Be(RedisStoreState.Ready, "the check passed on the new connection, which leaves Reconciling behind too");
        ShouldCheckOnceBeforeTheCallsOwnCommands([.. (await scope.RecordedAsync()).Skip(before)]);
        (await scope.ViolationsAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-69")]
    public async Task ServerRestart_MakesTheStoreConnecting_AndTheNextCallChecksTheServerAgain()
    {
        SkipWithoutContainer();
        await using var scope = await RedisTestScope.CreateAsync(server);
        var store = scope.CreateStore();
        await store.GetSchemaAsync(Ct);
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
        (await scope.ViolationsAsync()).Should().BeEmpty();

        await server.RestartAsync();
        scope.RecorderRestarted();
        await Reconnections.UntilConnectingAsync(store);
        await Polling.UntilAsync(() => Task.FromResult(multiplexer.IsConnected), "the client reconnected");
        await Reconnections.UntilAnsweredAsync(store);

        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        ShouldCheckOnceBeforeTheCallsOwnCommands(await scope.RecordedAsync());
        (await scope.ViolationsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// The recording after the connection changed holds one check, HELLO, INFO and the trivial script in that order, and
    /// no command of the store's own calls before it.
    /// </summary>
    private static void ShouldCheckOnceBeforeTheCallsOwnCommands(IReadOnlyList<MonitorLine> recorded)
    {
        var sent = recorded.Where(l => !l.IsLua).ToList();
        RecordingChecks.Checks(sent)
            .Should().Equal(["HELLO", "INFO", "EVAL return 1 0"], "the new connection is checked once");
        var probe = sent.FindIndex(l => l.Command == "EVAL" && l.Arguments[1] == RecordingChecks.ProbeScript);
        var own = sent.FindIndex(l => !RecordingChecks.IsDetection(l) && !RecordingChecks.IsConnectionManagement(l));
        own.Should().BeGreaterThan(probe, "no call goes through on the new connection before the check passed");
    }

    private void SkipWithoutContainer()
    {
        if (!server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), which it never restarts.");
        }
    }
}
