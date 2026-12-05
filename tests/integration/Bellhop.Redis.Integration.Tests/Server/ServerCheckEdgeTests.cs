using Bellhop.Hosting;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The edges of the store's server check on the suite's shared server: a running node whose reconnection finds EVAL
/// refused, a multiplexer whose CommandMap disables EVAL or HELLO, first calls that arrive together, a caller that stops
/// waiting, persistence that cannot be read, and an event that names the connection the store already checked.
/// </summary>
public sealed class ServerCheckEdgeTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-529")]
    public async Task RunningNodeWhoseReconnectionFindsEvalRefused_FailsEachCall_LogsOnce_AndKeepsRunning_UntilEvalIsBack()
    {
        var user = Scope.Stem + "-loses-eval";
        await Server.SetUserAsync(user, SecretScan.CanaryPassword, "~*", "&*", "+@all");
        try
        {
            var connectionString = Scope.ConnectionString("user=" + user);
            await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());
            await host.StartAsync();
            var store = (RedisJobStore)host.Store;

            await Server.SetUserAsync(user, SecretScan.CanaryPassword, "-eval", "-evalsha");
            await Reconnections.KillAndReconnectAsync(Server.AdminServer, Reconnections.ClientName(connectionString), await store.Connection.GetMultiplexerAsync(Ct));
            var first = await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<StoreServerRefusedException>();
            await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<StoreServerRefusedException>();
            var refused = (store.Readiness.State, host.Host.Node().State);

            await Server.SetUserAsync(user, SecretScan.CanaryPassword, "+eval", "+evalsha");
            await store.GetSchemaAsync(Ct);

            first.Which.Message.Should().Contain("EVAL").And.Contain("EVALSHA").And.NotContain("--lua");
            var error = host.Logged("ScriptingUnavailable").Should().ContainSingle("the loss is logged once per connection, however many calls fail").Subject;
            (error.EventId.Id, error.Level).Should().Be((4313, LogLevel.Error));
            error.Message.Should().NotContain("--lua", "an ACL refusal is not a server without scripting");
            refused.Should().Be((RedisStoreState.Connecting, NodeState.Running), "the store stays Connecting and the running node is not stopped");
            store.Readiness.State.Should().Be(RedisStoreState.Ready, "the next call after EVAL is allowed again passes the check");
            host.Logged("ServerDetected").Should().HaveCount(2, "the start's check and the one that passed again");
            host.Host.Node().State.Should().Be(NodeState.Running);
        }
        finally
        {
            await Server.DeleteUserAsync(user);
        }
    }

    [Fact]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "NFR-41")]
    public async Task MultiplexerWhoseCommandMapDisablesEval_FailsTheStart_NamingTheCommandMap_WithNothingWritten()
    {
        await Scope.RemoveGenerationAsync();
        var application = await ConnectAsync(CommandMap.Create(new HashSet<string> { "EVAL" }, available: false));
        await using var host = RedisHost.Create(b => b.UseRedis(application, o => o.KeyPrefix = Scope.Prefix).AddWorker());

        var failure = await host.TryStartAsync();

        failure.Should().NotBeNull();
        Chain(failure!).OfType<StoreServerRefusedException>().Should().ContainSingle()
            .Which.Message.Should().Contain("CommandMap").And.NotContain("--lua");
        host.Host.Node().State.Should().Be(NodeState.StartupFailed);
        (await Scope.KeysAsync()).Should().BeEmpty("no Bellhop key was written");
        host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0 || (e.Exception != null && SecretScan.Find(e.Exception.ToString()).Count > 0));
    }

    [Fact]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "TECH-69")]
    public async Task MultiplexerWhoseCommandMapDisablesHello_StillIdentifiesTheServerThroughInfo()
    {
        var application = await ConnectAsync(CommandMap.Create(new HashSet<string> { "HELLO" }, available: false));
        var store = Scope.CreateStore(application);

        await store.GetSchemaAsync(Ct);

        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        store.DescribeServer().Should().Be(ExpectedServer());
        (await Scope.RecordedAsync()).Should().NotContain(l => l.Command == "HELLO", "the client sends no HELLO its CommandMap disables");
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-500")]
    public async Task FirstCallsThatArriveTogether_ShareOneCheck_AndLogItOnce()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.GetSchemaAsync(Ct), Ct)));

        RecordingChecks.Checks(await Scope.RecordedAsync()).Should().Equal(["HELLO", "INFO", "EVAL return 1 0"], "one check serves every first call");
        logs.Entries.Where(e => e.EventId.Id == 4306).Should().ContainSingle();
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    public async Task CallerThatStopsWaitingForTheCheck_EndsOnlyItsOwnWait_AndAnotherCallerGetsTheStoreReady()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var application = await Scope.ConnectAsync("allowAdmin=true");
        var held = HookedMultiplexer.Wrap(application, rewrite: (command, arguments, reply) =>
        {
            if (command.Equals("HELLO", StringComparison.OrdinalIgnoreCase) && arguments.Count == 0)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return reply;
        });
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.Own(new RedisJobStore(new RedisConnection(held), Scope.Options(), new FakeTimeProvider(), factory, timeOffset: Scope.TimeOffset));
        using var cancelling = new CancellationTokenSource();

        var first = store.GetSchemaAsync(cancelling.Token);
        await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30)), Ct);
        var second = store.GetSchemaAsync(Ct);
        await cancelling.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        var secondWaiting = !second.IsCompleted;
        release.Set();
        await second;

        secondWaiting.Should().BeTrue("the other caller's cancellation ended only its own wait");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        logs.Entries.Where(e => e.EventId.Id == 4306).Should().ContainSingle();
        RecordingChecks.Checks(await Scope.RecordedAsync()).Should().Equal(["HELLO", "INFO", "EVAL return 1 0"], "the check went on for the caller that still waited");
    }

    [Fact]
    [Trait("Req", "REQ-503")]
    public async Task PersistenceThatNeitherInfoNorConfigGetGives_IsWarnedAboutAsUnknown()
    {
        var application = await Scope.ConnectAsync("allowAdmin=true");
        var unknown = HookedMultiplexer.Wrap(application, rewrite: (command, arguments, reply) =>
            ServerDetectionTests.IsInfo(command, arguments)
                ? RedisResult.Create((RedisValue)string.Join("\r\n", ((string)reply!).Split("\r\n").Where(l => !l.StartsWith("aof_enabled:", StringComparison.Ordinal))))
            : command.Equals("CONFIG", StringComparison.OrdinalIgnoreCase) && arguments.Count == 2 && Equals(arguments[1], "appendonly")
                ? RedisResult.Create(Array.Empty<RedisResult>())
            : reply);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.Own(new RedisJobStore(new RedisConnection(unknown), Scope.Options(), new FakeTimeProvider(), factory, timeOffset: Scope.TimeOffset));

        await store.GetSchemaAsync(Ct);

        var warning = logs.Entries.Should().ContainSingle(e => e.EventId.Id == 4309).Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("acknowledged jobs can be lost in a crash");
        logs.Entries.Should().NotContain(e => e.EventId.Id == 4308);
        store.Readiness.Server!.Aof.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-529")]
    public async Task EventForTheConnectionTheStoreAlreadyChecked_CostsTheNextCallABareHello_AndLogsNothing()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);
        await store.GetSchemaAsync(Ct);
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
        var name = multiplexer.ClientName;

        // An ACL user is refused the client's own SUBSCRIBE, which leaves the subscription connection without a channel
        // to tell it apart by; one of the store's channels gives it one, on the server that holds the store's keys.
        await multiplexer.GetSubscriber().SubscribeAsync(store.Keys.ControlsChannel, (_, _) => { });
        var logged = logs.Entries.Count;
        var before = (await Scope.RecordedAsync()).Count;

        // The subscription connection's loss and return leave the interactive connection as it was, and the client raises a
        // change of configuration for them, which starts a generation.
        foreach (var client in (await Server.AdminServer.ClientListAsync()).Where(c => c.Name == name && c.SubscriptionCount > 0))
        {
            await Server.AdminServer.ExecuteAsync("CLIENT", "KILL", "ID", client.Id);
        }

        // The client raises the change for the loss and again for the return, on its own threads: one that lands after a
        // call starts another generation, which the next call settles the same way.
        await Reconnections.UntilConnectingAsync(store);
        await Polling.UntilAsync(
            async () =>
            {
                await store.GetSchemaAsync(Ct);
                return store.Readiness.State == RedisStoreState.Ready;
            },
            "the store was ready again after a call");

        var checks = (await Scope.RecordedAsync()).Skip(before).Where(RecordingChecks.IsDetection).Select(l => string.Join(' ', l.Arguments)).ToList();
        checks.Should().NotBeEmpty().And.AllBe("HELLO", "the same connection is recognised by its id, role and socket count");
        logs.Entries.Should().HaveCount(logged, "nothing about the server changed, so nothing is logged again");
    }

    private async Task<ConnectionMultiplexer> ConnectAsync(CommandMap commandMap)
    {
        var options = ConfigurationOptions.Parse(Scope.ConnectionString());
        options.ClientName += RecordingRules.ApplicationSuffix;
        options.CommandMap = commandMap;
        return Scope.Own(await ConnectionMultiplexer.ConnectAsync(options));
    }

    /// <summary>The server as the store describes it: the family's name and its own version.</summary>
    private string ExpectedServer()
    {
        var space = Server.Software.IndexOf(' ', StringComparison.Ordinal);
        return $"{(Server.Software[..space] == "valkey" ? "Valkey" : "Redis")} {Server.Software[(space + 1)..]}";
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
