using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// Health while the store reconciles: the store's reading gives a reason for Degraded while it is Reconciling, beside the
/// memory reason when both hold, and none once the reconciliation ended; the health check AddBellhopHealthCheck adds
/// reports a reconciling node Degraded, after a loss and on a new server, Unhealthy when a check that reports Unhealthy
/// fails on the same run and Degraded again when that check passes while the store still reconciles; and once the
/// reconciliation ended, the node recovers through its passing runs.
/// </summary>
/// <remarks>
/// The health checks after a drive run in real time while no clock moves, so no heartbeat is sent between them.
/// StaleNodeAge is NodeLostAfter here: at its default, LeaseDuration, a slow series of runs would find no worker node
/// registered and report Unhealthy on MinNodesAlive.
/// </remarks>
public sealed class ReconcilingHealthTests(RedisServer server) : RedisTest(server)
{
    private const string Reconciling = "reconciling after a reset or on a new server";

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan StaleNodeAge = TimeSpan.FromMinutes(5);

    [Fact]
    [Trait("Req", "REQ-508")]
    [Trait("Req", "REQ-519")]
    public async Task TheReading_GivesAReasonForDegraded_WhileTheStoreReconciles_BesideTheMemoryReason_AndNoneOnceItEnded()
    {
        var application = await Scope.ConnectAsync("allowAdmin=true");
        var hooked = HookedMultiplexer.Wrap(application, rewrite: (command, arguments, reply) =>
            ServerDetectionTests.IsInfo(command, arguments) ? RedisResult.Create((RedisValue)Rewrite((string)reply!)) : reply);
        var store = Scope.Own(new RedisJobStore(new RedisConnection(hooked), Scope.Options(), new FakeTimeProvider(), NullLoggerFactory.Instance, timeOffset: Scope.TimeOffset));
        store.WorkerStarting();
        await IdleClaimAsync(store);
        var ready = await store.ReadServerAsync(Ct);
        await Scope.RemoveGenerationAsync();
        await IdleClaimAsync(store);
        await AcknowledgeResetAsync(store);

        var reconciling = await store.ReadServerAsync(Ct);
        store.Readiness.LeaveReconciling().Should().BeTrue();
        var ended = await store.ReadServerAsync(Ct);

        ready.Degraded.Should().Contain("MemoryDegradedShare").And.NotContain(Reconciling);
        reconciling.Degraded.Should().StartWith(ready.Degraded + "; ").And.EndWith(
            "the Redis store is reconciling after a reset or on a new server: claims and recurring occurrences are paused until it ends");
        ended.Degraded.Should().Be(ready.Degraded, "the reconciliation no longer holds the node Degraded");
    }

    [Theory]
    [Trait("Req", "REQ-508")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "TECH-101")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReconcilingNode_ReportsDegraded_AndOnceTheReconciliationEnded_RecoversThroughItsPassingRuns(bool newServer)
    {
        if (newServer)
        {
            await Scope.RemoveGenerationAsync();
        }

        await using var host = WorkerHost("00:00:03");
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        if (!newServer)
        {
            await Polling.UntilAsync(async () => (await CheckAsync(host)).Status == HealthStatus.Healthy, "the node is Healthy");
            await Scope.RemoveGenerationAsync();
        }

        await DriveUntilAsync(host, () => Task.FromResult(store.Readiness.State == RedisStoreState.Reconciling), "the node reconciles");
        var reconciling = await CheckAsync(host);
        await DriveUntilAsync(host, () => Task.FromResult(store.Readiness.State == RedisStoreState.Ready), "the reconciliation ended");
        await AcknowledgeResetAsync(store);
        var after = await RunsAsync(host, 3);

        reconciling.Status.Should().Be(HealthStatus.Degraded);
        reconciling.Description.Should().Contain(Reconciling);
        after.Should().AllSatisfy(r => r.Description.Should().NotContain(Reconciling));
        after.Select(r => r.Status).Should().Equal([HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy],
            "recovery follows the node's passing runs in a row");
        host.Logged(newServer ? "StoreInitialised" : "StoreWasReset").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-508")]
    [Trait("Req", "TECH-101")]
    public async Task ACheckThatReportsUnhealthy_WinsOverReconciling_AndWhenItPassesAgainTheReconcilingNodeIsDegraded()
    {
        await using var first = WorkerHost("00:00:30", minNodesAlive: 2);
        await first.StartAsync();
        var store = (RedisJobStore)first.Store;
        await DriveUntilAsync(first, () => Task.FromResult(store.Generation.LastSeen is not null), "the node read the marker");
        await Scope.RemoveGenerationAsync();
        await DriveUntilAsync(first, () => Task.FromResult(store.Readiness.State == RedisStoreState.Reconciling), "the node reconciles");

        var alone = await CheckAsync(first);
        await using var second = WorkerHost("00:00:30");
        await second.StartAsync();
        await DriveUntilAsync(second, async () => (await store.GetNodesAsync(Ct)).Count == 2, "the second node sent its heartbeat");
        var joined = await CheckAsync(first);

        alone.Status.Should().Be(HealthStatus.Unhealthy, "fewer worker nodes are alive than MinNodesAlive, which reports Unhealthy on the same run");
        alone.Description.Should().Contain("MinNodesAlive").And.NotContain(Reconciling);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling, "the wait of 30 seconds has not passed");
        joined.Status.Should().Be(HealthStatus.Degraded, "from Unhealthy a node that still reconciles drops to Degraded");
        joined.Description.Should().Contain(Reconciling);
    }

    private RedisHost WorkerHost(string leaseDuration, int minNodesAlive = 1) =>
        RedisHost.Create(
            b =>
            {
                b.UseRedis(Scope.ConnectionString(), o =>
                {
                    o.KeyPrefix = Scope.Prefix;
                    o.StaleNodeAge = StaleNodeAge;
                }).AddWorker();
                b.Services.AddHealthChecks().AddBellhopHealthCheck();
            },
            new Dictionary<string, string?>
            {
                ["Bellhop:LeaseDuration"] = leaseDuration,
                ["Bellhop:MinNodesAlive"] = minNodesAlive.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    // A detected reset holds the node Degraded until it is acknowledged, beyond the reconciliation these tests are about.
    private static async Task AcknowledgeResetAsync(RedisJobStore store)
    {
        if (await store.ReadResetAsync(TestContext.Current.CancellationToken) is { } reset)
        {
            await store.AcknowledgeResetAsync(reset.ResetAt, TestContext.Current.CancellationToken);
        }
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim("node-1", ["idle"], ["PlainJob"], TimeSpan.FromMinutes(5)), TestContext.Current.CancellationToken);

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

    /// <summary>INFO with used_memory past 80% of a set maxmemory, so the memory rule gives its reason too.</summary>
    private static string Rewrite(string info) =>
        string.Join("\r\n", info.Split("\r\n").Select(line =>
            line.StartsWith("used_memory:", StringComparison.Ordinal) ? "used_memory:900"
            : line.StartsWith("maxmemory:", StringComparison.Ordinal) ? "maxmemory:1000"
            : line));

    private static Task DriveUntilAsync(RedisHost host, Func<Task<bool>> done, string what) =>
        Polling.UntilAsync(
            async () =>
            {
                if (await done())
                {
                    return true;
                }

                host.Clock.Advance(Step);
                await Task.Delay(20, TestContext.Current.CancellationToken);
                return false;
            },
            what);
}
