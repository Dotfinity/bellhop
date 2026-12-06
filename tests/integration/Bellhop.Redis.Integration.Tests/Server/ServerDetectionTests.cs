using Bellhop.Hosting;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The store's check of the server on the suite's shared server: the first call on a connection sends HELLO, INFO and
/// the trivial script before its own commands, once per connection; the startup summary names the family and version;
/// a server of another name is warned about and used; an ACL user without EVAL fails the start naming EVAL rather than
/// a server flag.
/// </summary>
public sealed class ServerDetectionTests(RedisServer server) : RedisTest(server)
{
    private const string _pikaName = "pika";
    private const string _pikaVersion = "3.5.0";

    [Fact]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-500")]
    public async Task FirstCallOnAConnection_ChecksTheServerWithHelloInfoAndTheTrivialScript_BeforeItsOwnCommands_OncePerConnection()
    {
        var store = Scope.CreateStore();
        store.Readiness.State.Should().Be(RedisStoreState.Connecting, "the store has not checked a server yet");

        await store.GetSchemaAsync(Ct);
        await store.GetSchemaAsync(Ct);

        var sent = (await Scope.RecordedAsync()).Where(l => !l.IsLua).ToList();
        RecordingChecks.Checks(sent).Should().Equal(
            ["HELLO", "INFO", "EVAL return 1 0"],
            "the store's own multiplexer reads INFO directly, and INFO gives the policy and the persistence");
        var probe = sent.FindIndex(l => l.Command == "EVAL");
        sent.FindIndex(l => !RecordingChecks.IsDetection(l) && !RecordingChecks.IsConnectionManagement(l))
            .Should().BeGreaterThan(probe, "the call's own commands wait for the check");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        store.DescribeServer().Should().Be(ExpectedServer());
    }

    [Fact]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-501")]
    [Trait("Req", "REQ-504")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-511")]
    public async Task HostOnTheSuitesServer_SummaryNamesItsFamilyAndVersion_AfterTheCheck_WithNoSecret()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        var summary = host.Logged("NodeRunning").Should().ContainSingle().Subject;
        summary.Message.Should().Contain($"  Store: RedisJobStore on {ExpectedServer()}, namespace default,");
        SecretScan.Find(summary.Message).Should().BeEmpty();
        var detected = host.Logged("ServerDetected").Should().ContainSingle().Subject;
        (detected.EventId.Id, detected.Level, detected.Value("Server")).Should().Be((4306, LogLevel.Information, (object)ExpectedServer()));
        var order = host.Logs.Entries.ToList();
        order.IndexOf(detected).Should().BeLessThan(order.IndexOf(summary), "the node runs only once the store checked its server");
        host.Logged("ServerFamilyNotRecognised").Should().BeEmpty("the server is of a recognised family");
        if (Server.Target.Topology == RedisTopology.Standalone)
        {
            host.Logged("ReplicationAsynchronous").Should().BeEmpty("the suite's server has no replica");
        }
        else
        {
            host.Logged("ReplicationAsynchronous").Should().ContainSingle("the primary of a Sentinel set or of a Cluster shard has a replica, which the store discloses, and runs on");
        }

        host.Logged("EvictionPolicyUnknown").Should().BeEmpty("INFO gives the policy");
        host.Logged("ServerMayEvict").Should().BeEmpty();
        host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0 || (e.Exception != null && SecretScan.Find(e.Exception.ToString()).Count > 0));
    }

    [Fact]
    [Trait("Req", "REQ-503")]
    public async Task SuitesContainer_WithoutAnAppendOnlyFile_WarnsThatAcknowledgedJobsCanBeLost()
    {
        if (!Server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), whose persistence it does not set.");
        }

        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        var warning = host.Logged("PersistenceWithoutAof").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((4308, LogLevel.Warning));
        warning.Message.Should().Contain("acknowledged jobs can be lost in a crash").And.Contain("appendonly yes");
        host.Logged("PersistenceUnknown").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-500")]
    public async Task BorrowedMultiplexerWithoutAllowAdmin_ReadsInfoThroughAScript_AndStillIdentifiesTheServer()
    {
        var application = await Scope.ConnectAsync();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(application, loggerFactory: factory);

        await store.GetSchemaAsync(Ct);

        var recorded = await Scope.RecordedAsync();
        recorded.Should().Contain(l => l.Command == "EVAL" && l.Arguments[1] == RecordingChecks.InfoScript)
            .And.Contain(l => l.IsLua && l.Command == "INFO");
        store.DescribeServer().Should().Be(ExpectedServer());
        logs.Entries.Should().NotContain(e => e.EventId.Id == 4309 || e.EventId.Id == 4312, "INFO gives the persistence and the policy");
    }

    [Fact]
    [Trait("Req", "REQ-501")]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-529")]
    public async Task ServerOfAnotherName_IsWarnedAboutWithItsNameAndVersion_AndUsed_AndWarnedAboutAgainAfterAReconnection()
    {
        var application = await Scope.ConnectAsync();
        var pika = HookedMultiplexer.Wrap(application, rewrite: AsPika);
        await using var host = RedisHost.Create(b => b.UseRedis(pika, o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        var warning = host.Logged("ServerFamilyNotRecognised").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((4307, LogLevel.Warning));
        (warning.Value("ServerName"), warning.Value("ServerVersion")).Should().Be(((object)_pikaName, (object)_pikaVersion));
        host.Host.Node().State.Should().Be(NodeState.Running, "the store works on a server it does not recognise");
        host.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain($"on {_pikaName} {_pikaVersion} (not a recognised server family)");
        var store = (RedisJobStore)host.Store;
        store.Readiness.State.Should().Be(RedisStoreState.Ready);

        await Reconnections.KillAndReconnectAsync(Server.AdminServer, application.ClientName, application);
        store.Readiness.State.Should().Be(RedisStoreState.Connecting);
        await Reconnections.UntilAnsweredAsync(store);

        host.Logged("ServerFamilyNotRecognised").Should().HaveCount(2, "the reconnection checked the server again");
        host.Logged("ServerDetected").Should().HaveCount(2);
        host.Host.Node().State.Should().Be(NodeState.Running);
    }

    [Fact]
    [Trait("Req", "REQ-501")]
    [Trait("Req", "REQ-500")]
    public async Task ServerThatGivesNeitherItsNameNorItsVersion_IsWarnedAboutAsNotIdentified_AndUsed()
    {
        var application = await Scope.ConnectAsync();
        var nameless = HookedMultiplexer.Wrap(application, rewrite: AsNameless);
        await using var host = RedisHost.Create(b => b.UseRedis(nameless, o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        var warning = host.Logged("ServerNotIdentified").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((4314, LogLevel.Warning));
        host.Logged("ServerFamilyNotRecognised").Should().BeEmpty("there is no name or version to warn about");
        host.Host.Node().State.Should().Be(NodeState.Running, "the store works on a server it cannot identify");
        host.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("on a server that gave neither its name nor its version,");
    }

    [Fact]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-511")]
    public async Task AclUserWithoutEval_FailsTheStart_NamingEvalAndEvalsha_AndNoServerFlag_WithNoKeyWritten()
    {
        await Scope.RemoveGenerationAsync();
        var user = Scope.Stem + "-noeval";
        await Server.SetUserAsync(user, SecretScan.CanaryPassword, "~*", "&*", "+@all", "-eval", "-evalsha");
        try
        {
            await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString("user=" + user), o => o.KeyPrefix = Scope.Prefix).AddWorker());

            var failure = await host.TryStartAsync();

            var refusal = Chain(failure!).OfType<StoreServerRefusedException>().Should().ContainSingle().Subject;
            refusal.Message.Should().Contain("EVAL").And.Contain("EVALSHA").And.NotContain("--lua", "an ACL refusal is not a server without scripting");
            host.Host.Node().State.Should().Be(NodeState.StartupFailed);
            host.Logged("NodeRunning").Should().BeEmpty();
            host.Logged("SchemaMigrated").Should().BeEmpty();
            (await Scope.KeysAsync()).Should().BeEmpty("the check comes before anything the store writes");
            host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0 || (e.Exception != null && SecretScan.Find(e.Exception.ToString()).Count > 0));
        }
        finally
        {
            await Server.DeleteUserAsync(user);
        }
    }

    /// <summary>The server as the store describes it: the family's name and its own version.</summary>
    private string ExpectedServer()
    {
        var (name, version) = (Server.Software[..Server.Software.IndexOf(' ', StringComparison.Ordinal)], Server.Software[(Server.Software.IndexOf(' ', StringComparison.Ordinal) + 1)..]);
        return $"{(name == "valkey" ? "Valkey" : "Redis")} {version}";
    }

    /// <summary>The replies of a server that calls itself pika 3.5.0, rewritten from those of the suite's server.</summary>
    private static RedisResult AsPika(string command, IReadOnlyList<object> arguments, RedisResult reply)
    {
        if (command.Equals("HELLO", StringComparison.OrdinalIgnoreCase) && arguments.Count == 0)
        {
            var parts = (RedisResult[])reply!;
            var rewritten = parts.ToArray();
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                rewritten[i + 1] = (string?)parts[i] switch
                {
                    "server" => RedisResult.Create((RedisValue)_pikaName),
                    "version" => RedisResult.Create((RedisValue)_pikaVersion),
                    _ => parts[i + 1],
                };
            }

            return RedisResult.Create(rewritten);
        }

        return IsInfo(command, arguments)
            ? RedisResult.Create((RedisValue)WithoutFields((string)reply!, "server_name", "valkey_version"))
            : reply;
    }

    /// <summary>The replies of the suite's server with every field that names the server or its version left out.</summary>
    private static RedisResult AsNameless(string command, IReadOnlyList<object> arguments, RedisResult reply)
    {
        if (command.Equals("HELLO", StringComparison.OrdinalIgnoreCase) && arguments.Count == 0)
        {
            var parts = (RedisResult[])reply!;
            var kept = new List<RedisResult>();
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                if ((string?)parts[i] is not ("server" or "version"))
                {
                    kept.AddRange([parts[i], parts[i + 1]]);
                }
            }

            return RedisResult.Create([.. kept]);
        }

        return IsInfo(command, arguments)
            ? RedisResult.Create((RedisValue)WithoutFields((string)reply!, "server_name", "valkey_version", "redis_version"))
            : reply;
    }

    /// <summary>Whether the command is the store's INFO, read directly or through its script.</summary>
    internal static bool IsInfo(string command, IReadOnlyList<object> arguments) =>
        (command.Equals("INFO", StringComparison.OrdinalIgnoreCase) && arguments.Count == 0)
        || (command.Equals("EVAL", StringComparison.OrdinalIgnoreCase) && arguments.Count > 0 && Equals(arguments[0], RecordingChecks.InfoScript));

    private static string WithoutFields(string info, params string[] fields) =>
        string.Join("\r\n", info.Split("\r\n").Where(line => !fields.Any(f => line.StartsWith(f + ":", StringComparison.OrdinalIgnoreCase))));

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
