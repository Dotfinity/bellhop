using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The server's client list while hosts run the Redis store: with the application's multiplexer, passed or registered,
/// the store adds no connection and sends everything through that multiplexer's; with a connection string, the store's
/// own connections appear, named as the connection string says, and are gone once the host stops.
/// </summary>
public sealed class ClientListTests(RedisServer server) : RedisTest(server)
{
    [Theory]
    [Trait("Req", "TECH-53")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithTheApplicationsMultiplexer_TheStoreOpensNoConnection_AndSendsEverythingThroughThatMultiplexersOwn(bool registered)
    {
        var application = await Scope.ConnectAsync();
        var before = await ConnectionsAsync(application.ClientName);
        await using var host = RedisHost.Create(
            b => (registered ? b.UseRedis(o => o.KeyPrefix = Scope.Prefix) : b.UseRedis(application, o => o.KeyPrefix = Scope.Prefix)).AddClient(),
            services: s =>
            {
                if (registered)
                {
                    s.AddSingleton<IConnectionMultiplexer>(application);
                }
            });

        await host.StartAsync();
        await host.Store.GetUtcNowAsync(Ct);
        await host.Store.MigrateAsync(Ct);
        var during = await ConnectionsAsync(application.ClientName);
        await host.DisposeAsync();

        before.Should().NotBeEmpty();
        during.Should().BeEquivalentTo(before, "the store uses the application's connections, and no others");
        var touching = (await Scope.AllRecordedAsync()).Where(l => RecordingChecks.KeysOf(l.Line).Any(k => k.StartsWith(Scope.Prefix, StringComparison.Ordinal))).ToList();
        touching.Should().NotBeEmpty().And.OnlyContain(l => l.Name == application.ClientName, "every command on the store's keys came through the application's multiplexer");
        application.IsConnected.Should().BeTrue("the host's stop leaves the application's multiplexer to the application");
        (await ConnectionsAsync(application.ClientName)).Should().BeEquivalentTo(before);
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task WithAConnectionString_TheStoresOwnConnectionsAppear_AndAreGoneOnceTheHostStops()
    {
        var connectionString = Scope.ConnectionString();
        var name = ConfigurationOptions.Parse(connectionString).ClientName!;
        await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());
        (await ConnectionsAsync(name)).Should().BeEmpty("the store connects when the host starts");

        await host.StartAsync();
        var running = await ConnectionsAsync(name);
        await host.DisposeAsync();

        running.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(2, "the multiplexer's interactive and subscription connections");
        await Polling.UntilAsync(async () => (await ConnectionsAsync(name)).Count == 0, "the store's connections are closed");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task WithAConnectionStringAndAMultiplexerRegistered_TheStoreUsesItsOwnConnection_AndLeavesTheRegisteredOneUnused()
    {
        var registered = await Scope.ConnectAsync();
        var connectionString = Scope.ConnectionString();
        await using var host = RedisHost.Create(
            b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient(),
            services: s => s.AddSingleton<IConnectionMultiplexer>(registered));

        await host.StartAsync();
        await host.DisposeAsync();

        var touching = (await Scope.AllRecordedAsync()).Where(l => RecordingChecks.KeysOf(l.Line).Any(k => k.StartsWith(Scope.Prefix, StringComparison.Ordinal))).ToList();
        touching.Should().NotBeEmpty().And.OnlyContain(l => l.Name == ConfigurationOptions.Parse(connectionString).ClientName);
    }

    private async Task<IReadOnlyList<long>> ConnectionsAsync(string name) =>
        [.. (await Server.AdminServer.ClientListAsync()).Where(c => c.Name == name).Select(c => c.Id)];
}
