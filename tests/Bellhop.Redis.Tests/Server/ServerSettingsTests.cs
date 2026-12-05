using Bellhop.Hosting;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The server settings the store checks on every connection, set with CONFIG SET on a container of this class's own:
/// an evicting maxmemory-policy fails a starting node and is logged as an error by a running one, a server without an
/// append-only file is warned about after each connection, and leaving Reconciling logs nothing.
/// </summary>
public sealed class ServerSettingsTests(DedicatedRedisServer server) : IClassFixture<DedicatedRedisServer>, IAsyncLifetime
{
    private RedisTestScope? _scope;

    private RedisTestScope Scope => _scope!;

    [Theory]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    [InlineData("allkeys-lru")]
    [InlineData("volatile-lru")]
    public async Task EvictingPolicy_FailsTheHostsStart_NamingMaxmemoryPolicy_WithNothingWrittenAndNoSecret(string policy)
    {
        await SetAsync("maxmemory-policy", policy);
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker());

        var failure = await host.TryStartAsync();

        failure.Should().NotBeNull();
        var refusal = Chain(failure!).OfType<StoreServerRefusedException>().Should().ContainSingle().Subject;
        refusal.Message.Should().Contain("maxmemory-policy").And.Contain(policy)
            .And.Contain("eviction can silently delete job data without any reset being detected");
        host.Host.Node().State.Should().Be(NodeState.StartupFailed, "the node never reached Running");
        host.Logged("NodeRunning").Should().BeEmpty();
        host.Logged("SchemaMigrated").Should().BeEmpty("the connection checks come before the migration");
        host.Logged("ServerMayEvict").Should().BeEmpty("a starting node fails instead of logging");
        (await Scope.KeysAsync()).Should().BeEmpty("no Bellhop key was written");
        host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0 || (e.Exception != null && SecretScan.Find(e.Exception.ToString()).Count > 0));
    }

    [Fact]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-531")]
    public async Task Noeviction_StartsTheNode_AndLogsNoEvictionError()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        host.Host.Node().State.Should().Be(NodeState.Running);
        ((RedisJobStore)host.Store).Readiness.Server!.MaxMemoryPolicy.Should().Be("noeviction");
        host.Logged("ServerMayEvict").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-531")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-529")]
    public async Task RunningNodeThatReconnectsToAnEvictingServer_LogsAnError_AndKeepsRunning()
    {
        var connectionString = Scope.ConnectionString();
        await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;

        await SetAsync("maxmemory-policy", "allkeys-lru");
        await ReconnectAsync(store, connectionString);

        var error = host.Logged("ServerMayEvict").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level, error.Value("Policy")).Should().Be((4311, LogLevel.Error, (object)"allkeys-lru"));
        error.Message.Should().Contain("evict job data").And.Contain("resets caused by eviction are not detected");
        host.Host.Node().State.Should().Be(NodeState.Running, "a running node is not stopped");
        host.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
    }

    [Fact]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "REQ-529")]
    public async Task WithoutAnAppendOnlyFile_EachConnectionWarns_AndOneWithItDoesNot()
    {
        var connectionString = Scope.ConnectionString();
        await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var first = host.Logged("PersistenceWithoutAof").Should().ContainSingle().Subject;

        await SetAsync("appendonly", "yes");
        await ReconnectAsync(store, connectionString);
        var withAof = host.Logged("PersistenceWithoutAof").Count;
        await SetAsync("appendonly", "no");
        await ReconnectAsync(store, connectionString);

        (first.EventId.Id, first.Level).Should().Be((4308, LogLevel.Warning));
        first.Message.Should().Contain("acknowledged jobs can be lost in a crash");
        withAof.Should().Be(1, "the connection to a server with an append-only file logs no warning");
        host.Logged("PersistenceWithoutAof").Should().HaveCount(2, "the reconnection checked the server again and the warning still applies");
        host.Logged("ServerDetected").Should().HaveCount(3, "one check per connection");
        host.Logged("PersistenceUnknown").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "REQ-504")]
    public async Task LeavingReconciling_MakesTheStoreReadyAgain_WithoutACheckAndWithoutLogging()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);
        await store.GetSchemaAsync(TestContext.Current.CancellationToken);
        logs.Entries.Should().Contain(e => e.EventId.Id == 4308, "the connection's check warned once");
        var logged = logs.Entries.Count;
        var sent = (await Scope.RecordedAsync()).Count;

        store.Readiness.EnterReconciling().Should().BeTrue();
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        store.Readiness.LeaveReconciling().Should().BeTrue();
        await store.GetSchemaAsync(TestContext.Current.CancellationToken);

        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        logs.Entries.Should().HaveCount(logged, "reconciliation makes the store ready again without a warning or a notice");
        (await Scope.RecordedAsync()).Skip(sent).Should().NotContain(l => RecordingChecks.IsDetection(l), "leaving Reconciling checks nothing");
    }

    public async ValueTask InitializeAsync()
    {
        if (!server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), whose settings it never changes.");
        }

        // Its tests check that a refused server gets nothing written, and none claims.
        _scope = await RedisTestScope.CreateAsync(server, seedsGeneration: false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_scope is not null)
            {
                await _scope.DisposeAsync();
            }
        }
        finally
        {
            if (server.IsContainer)
            {
                await SetAsync("maxmemory-policy", "noeviction");
                await SetAsync("appendonly", "no");
            }
        }
    }

    private async Task SetAsync(string setting, string value) => await server.AdminServer.ExecuteAsync("CONFIG", "SET", setting, value);

    private async Task ReconnectAsync(RedisJobStore store, string connectionString)
    {
        await Reconnections.KillAndReconnectAsync(
            server.AdminServer, Reconnections.ClientName(connectionString), await store.Connection.GetMultiplexerAsync(TestContext.Current.CancellationToken));
        store.Readiness.State.Should().Be(RedisStoreState.Connecting);
        await Reconnections.UntilAnsweredAsync(store);
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
