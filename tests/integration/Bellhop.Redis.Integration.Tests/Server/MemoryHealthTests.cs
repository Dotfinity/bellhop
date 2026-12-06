using System.Globalization;
using Bellhop.Redis.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The health check of a node on a server with a small maxmemory, on a container of this class's own: memory filled
/// past 80% of maxmemory reports the node Degraded, from Healthy; below it the rule reports nothing and the node needs
/// its passing runs in a row to be Healthy again; no maxmemory reports nothing; and a store that does not answer
/// reports Unhealthy whatever the memory.
/// </summary>
public sealed class MemoryHealthTests(DedicatedRedisServer server) : IClassFixture<DedicatedRedisServer>, IAsyncLifetime
{
    private const int _megabyte = 1024 * 1024;

    private RedisTestScope? _scope;

    private RedisTestScope Scope => _scope!;

    // Outside the scope's prefix, so the layout check never meets it.
    private string FillKey => Scope.Stem + "-filler";

    [Fact]
    [Trait("Req", "REQ-519")]
    [Trait("Req", "REQ-520")]
    [Trait("Req", "REQ-506")]
    public async Task MemoryFilledPastTheDefaultShare_ReportsAHealthyNodeDegraded_AndBelowItTheNodeRecoversThroughItsPassingRuns()
    {
        var maxmemory = await UsedMemoryAsync() + (8L * _megabyte);
        await SetAsync("maxmemory", Text(maxmemory));
        await using var host = await StartAsync(Scope.ConnectionString());
        var healthy = await RunsAsync(host, 3);

        await FillAsync(7 * _megabyte);
        var filled = await CheckAsync(host);
        await server.AdminDatabase.KeyDeleteAsync(FillKey);
        var emptied = await RunsAsync(host, 3);

        healthy[^1].Status.Should().Be(HealthStatus.Healthy, "about 1 MB of 9 MB is far below 80%");
        filled.Status.Should().Be(HealthStatus.Degraded);
        filled.Description.Should().Contain("RedisStoreOptions.MemoryDegradedShare").And.Contain(Text(maxmemory));
        ((long)filled.Data[RedisJobStore.UsedMemoryKey]).Should().BeGreaterThan((long)(0.8 * maxmemory));
        filled.Data[RedisJobStore.MaxMemoryKey].Should().Be(maxmemory);
        filled.Data[RedisJobStore.PersistenceKey].Should().Be("snapshot-or-none");
        emptied.Select(r => r.Status).Should().Equal([HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy],
            "below the share the rule reports nothing, and the node needs HealthyAfterPasses passing runs in a row");
    }

    [Fact]
    [Trait("Req", "REQ-519")]
    [Trait("Req", "REQ-506")]
    public async Task NoMaxmemory_ReportsNoDegraded_HoweverMuchMemoryIsUsed()
    {
        await using var host = await StartAsync(Scope.ConnectionString());
        await FillAsync(7 * _megabyte);

        var runs = await RunsAsync(host, 3);

        runs.Select(r => r.Status).Should().Equal([HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy],
            "a node starts its health Degraded and becomes Healthy after its passing runs; maxmemory 0 adds no reason");
        runs[^1].Data[RedisJobStore.MaxMemoryKey].Should().Be(0L);
    }

    [Fact]
    [Trait("Req", "REQ-519")]
    [Trait("Req", "REQ-31")]
    public async Task MemoryPastTheShare_WhileTheStoreDoesNotAnswer_ReportsUnhealthy()
    {
        var maxmemory = await UsedMemoryAsync() + (8L * _megabyte);
        await SetAsync("maxmemory", Text(maxmemory));
        await using var host = await StartAsync(Scope.ConnectionString("asyncTimeout=500,syncTimeout=500"));
        await FillAsync(7 * _megabyte);
        (await CheckAsync(host)).Status.Should().Be(HealthStatus.Degraded, "the memory alone is past the share");

        await server.AdminServer.ExecuteAsync("CLIENT", "PAUSE", "4000", "ALL");
        var paused = await CheckAsync(host);
        await Polling.UntilAsync(async () => await TryPingAsync(), "the pause ended");

        paused.Status.Should().Be(HealthStatus.Unhealthy, "a check that reports Unhealthy wins on the same run");
        paused.Description.Should().Contain("the store could not be reached").And.NotContain("MemoryDegradedShare");
    }

    public async ValueTask InitializeAsync()
    {
        if (!server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), whose settings it never changes.");
        }

        _scope = await RedisTestScope.CreateAsync(server);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_scope is not null)
            {
                await server.AdminDatabase.KeyDeleteAsync(FillKey);
                await _scope.DisposeAsync();
            }
        }
        finally
        {
            if (server.IsContainer)
            {
                await SetAsync("maxmemory", "0");
            }
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task<RedisHost> StartAsync(string connectionString, string prefix)
    {
        var host = RedisHost.Create(b =>
        {
            b.UseRedis(connectionString, o => o.KeyPrefix = prefix).AddClient();
            b.Services.AddHealthChecks().AddBellhopHealthCheck();
        });
        await host.StartAsync();
        return host;
    }

    private Task<RedisHost> StartAsync(string connectionString) => StartAsync(connectionString, Scope.Prefix);

    private static async Task<HealthReportEntry> CheckAsync(RedisHost host) =>
        (await host.Host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestContext.Current.CancellationToken)).Entries["bellhop"];

    private static async Task<IReadOnlyList<HealthReportEntry>> RunsAsync(RedisHost host, int runs)
    {
        var results = new List<HealthReportEntry>();
        for (var i = 0; i < runs; i++)
        {
            results.Add(await CheckAsync(host));
        }

        return results;
    }

    private async Task<long> UsedMemoryAsync() =>
        long.Parse(
            (await server.AdminServer.InfoAsync("memory")).SelectMany(g => g).Single(p => p.Key == "used_memory").Value,
            CultureInfo.InvariantCulture);

    // SETRANGE allocates the whole value on the server from a short command: a value sent whole would also count in the
    // query buffer and in MONITOR's output buffer, and pass maxmemory on its way in.
    private async Task FillAsync(int bytes) => await server.AdminDatabase.ExecuteAsync("SETRANGE", FillKey, bytes - 1, "x");

    private async Task SetAsync(string setting, string value) => await server.AdminServer.ExecuteAsync("CONFIG", "SET", setting, value);

    private async Task<bool> TryPingAsync()
    {
        try
        {
            await server.AdminDatabase.PingAsync();
            return true;
        }
        catch (RedisTimeoutException)
        {
            return false;
        }
    }
}
