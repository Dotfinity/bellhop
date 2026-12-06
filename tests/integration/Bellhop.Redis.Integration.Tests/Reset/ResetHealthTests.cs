using System.Globalization;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Health through AddBellhopHealthCheck while a reset is recorded and unacknowledged: Degraded after the reconciliation
/// ended, on every node that uses the store, worker or client, also when the detecting script's reply was lost and no
/// node logged or remembers the reset; Unhealthy when the store does not answer on the same run, and Degraded again once it
/// does; Healthy after HealthyAfterPasses runs once the reset is acknowledged; nothing held on a new server. A node that
/// remembers the reset writes a deleted record back at its heartbeats, so the node stays Degraded; once no running node
/// remembers it, nothing writes it back. The reset is the marker's removal alone, which a worker detects as it detects a
/// FLUSHALL, so the registration and the layout version the health check also reads stay in place. The hosts' clocks are
/// fakes the test moves to drive their loops; the reconciliation's wait passes in real time on the server's clock.
/// </summary>
/// <remarks>
/// The health checks run in real time while no clock moves, so no heartbeat is sent between them. StaleNodeAge is
/// NodeLostAfter here: at its default, LeaseDuration (one second), a slow series of runs would find no worker node
/// registered and report Unhealthy on MinNodesAlive.
/// </remarks>
public sealed class ResetHealthTests(RedisServer server) : RedisTest(server)
{
    private const string _resetReason = "was reset at";
    private const string _reconciling = "reconciling after a reset";

    private static readonly TimeSpan _staleNodeAge = TimeSpan.FromMinutes(5);

    [Fact]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "TECH-101")]
    public async Task AnUnacknowledgedReset_KeepsTheNodeDegradedAfterTheReconciliation_AndOnceAcknowledged_HealthyAfterHealthyAfterPasses()
    {
        await using var host = WorkerHost(healthyAfterPasses: 2);
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await HealthyAsync(host);

        await Scope.RemoveGenerationAsync();
        await ReconciledAsync([host], store);
        var unacknowledged = await RunsAsync(host, 3);
        var reset = (await store.ReadResetAsync(Ct))!;
        (await store.AcknowledgeResetAsync(reset.ResetAt, Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
        var acknowledged = await RunsAsync(host, 2);

        unacknowledged.Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(HealthStatus.Degraded, "the reset is unacknowledged although the reconciliation ended");
            r.Description.Should().Contain(_resetReason).And.NotContain(_reconciling);
            r.Data[RedisJobStore.UnacknowledgedResetKey].Should().Be(reset.ResetAt.ToString("O", CultureInfo.InvariantCulture));
        });
        acknowledged.Select(r => r.Status).Should().Equal([HealthStatus.Degraded, HealthStatus.Healthy], "two passing runs, HealthyAfterPasses, make the node Healthy");
        acknowledged.Should().AllSatisfy(r => r.Data.Should().NotContainKey(RedisJobStore.UnacknowledgedResetKey));
    }

    [Fact]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "TECH-101")]
    public async Task AStoreThatDoesNotAnswer_ReportsUnhealthyOnTheSameRun_AndOnceItAnswers_DegradedWhileUnacknowledged()
    {
        var unreachable = false;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), rewrite: (command, _, reply) =>
            Volatile.Read(ref unreachable) && command == "TIME"
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : reply);
        await using var host = WorkerHost(b => b.UseRedis(hooked, StoreOptions));
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await HealthyAsync(host);
        await Scope.RemoveGenerationAsync();
        await ReconciledAsync([host], store);
        var degraded = await CheckAsync(host);

        Volatile.Write(ref unreachable, true);
        var down = await CheckAsync(host);
        Volatile.Write(ref unreachable, false);
        var back = await CheckAsync(host);

        degraded.Status.Should().Be(HealthStatus.Degraded);
        down.Status.Should().Be(HealthStatus.Unhealthy, "a check that reports Unhealthy wins on the same run");
        down.Description.Should().Contain("could not be reached").And.NotContain(_resetReason);
        back.Status.Should().Be(HealthStatus.Degraded, "from Unhealthy a node whose reset is unacknowledged drops to Degraded");
        back.Description.Should().Contain(_resetReason);
    }

    [Fact]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "SCN-503")]
    [Trait("Req", "REQ-528")]
    public async Task ANewServerInitialisedByTheFirstWorker_HoldsNothingDegraded_AfterItsReconciliation()
    {
        await Scope.RemoveGenerationAsync();
        await using var host = WorkerHost();
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;

        await ReconciledAsync([host], store);
        var runs = await RunsAsync(host, 3);

        host.Logged("StoreInitialised").Should().ContainSingle();
        (await Scope.ResetAsync()).Should().Be(ResetHash.None, "a new server records no reset");
        runs.Should().AllSatisfy(r => r.Description.Should().NotContain(_resetReason));
        runs[^1].Status.Should().Be(HealthStatus.Healthy, "nothing waits for an acknowledgement");
    }

    [Fact]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "REQ-523")]
    public async Task ANodeThatRemembersTheReset_WritesADeletedRecordBackAtItsHeartbeat_AndTheNodeStaysDegraded()
    {
        await using var host = WorkerHost();
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await HealthyAsync(host);
        await Scope.RemoveGenerationAsync();
        await ReconciledAsync([host], store);
        var remembered = store.Generation.RememberedReset;
        remembered.Should().NotBeNull("the node detected the reset");
        (await CheckAsync(host)).Status.Should().Be(HealthStatus.Degraded);

        await Scope.WriteResetAsync(ResetHash.None);
        var deleted = await CheckAsync(host);
        // Waits for the log line, which the node writes once the script's reply is in: the record is back before that.
        await Pacing.HostsUntilAsync([host], () => host.Logged("StoreResetRecordRestored").Count > 0, "the node wrote the record back and logged it");
        var back = await RunsAsync(host, 3);

        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(remembered!.Value), "written back as unacknowledged");
        host.Logged("StoreResetRecordRestored").Should().NotBeEmpty();
        deleted.Status.Should().Be(HealthStatus.Degraded, "one passing run does not make the node Healthy");
        back.Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(HealthStatus.Degraded, "the record is back");
            r.Description.Should().Contain(_resetReason);
        });
    }

    [Theory]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-525")]
    [InlineData("acknowledged")]
    [InlineData("the remembering node stopped")]
    public async Task WithNoRunningNodeThatRemembersTheReset_NothingWritesADeletedRecordBack(string because)
    {
        RedisHost[] hosts = [WorkerHost(), WorkerHost()];
        try
        {
            foreach (var host in hosts)
            {
                await host.StartAsync();
            }

            var stores = hosts.Select(h => (RedisJobStore)h.Store).ToList();
            await Pacing.HostsUntilAsync(hosts, () => stores.All(s => s.Generation.LastSeen is not null), "both nodes saw the marker");
            await Task.Delay(100, Ct);
            await Scope.RemoveGenerationAsync();

            // Only the first node's clock moves, but a call the second still had in flight may detect the reset instead.
            await Pacing.HostsUntilAsync([hosts[0]], () => stores.Any(s => s.Generation.RememberedReset is not null), "a node detected the reset");
            var detecting = stores[0].Generation.RememberedReset is not null ? 0 : 1;
            var (detectingHost, joiningHost) = (hosts[detecting], hosts[1 - detecting]);
            var (detector, other) = (stores[detecting], stores[1 - detecting]);
            await ReconciledAsync(hosts, detector);
            await Pacing.HostsUntilAsync(hosts, () => other.Readiness.State == RedisStoreState.Ready, "the other node joined and ended its reconciliation");
            other.Generation.RememberedReset.Should().BeNull("a node that joined remembers nothing");
            if (because == "acknowledged")
            {
                (await other.AcknowledgeResetAsync((await other.ReadResetAsync(Ct))!.ResetAt, Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
                // The node forgets the reset, then logs: a wait for the forgetting alone can read the log before the line.
                await Pacing.HostsUntilAsync(hosts, () => detectingHost.Logged("StoreResetAcknowledged").Count > 0, "the detecting node found the reset acknowledged and logged it");
                detectingHost.Logged("StoreResetAcknowledged").Should().ContainSingle();
                detector.Generation.RememberedReset.Should().BeNull("the node forgot the reset it found acknowledged");
            }
            else
            {
                await detectingHost.DisposeAsync();
            }

            await Scope.WriteResetAsync(ResetHash.None);
            var running = because == "acknowledged" ? hosts : [joiningHost];
            await HeartbeatsAsync(running, other, 4);

            (await Scope.ResetAsync()).Should().Be(ResetHash.None, because);
            hosts.SelectMany(h => h.Logged("StoreResetRecordRestored")).Should().BeEmpty();
            (await RunsAsync(joiningHost, 3))[^1].Status.Should().Be(HealthStatus.Healthy, "no record holds the node Degraded");
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "TECH-130")]
    public async Task AfterTheDetectingReplyWasLost_TheRecordAloneKeepsEveryNodeDegraded_ClientsIncluded_UntilAcknowledged()
    {
        var losing = 0;
        var dropped = false;
        var droppedBy = -1;

        // Either worker's reply is lost: only n1's clock moves, but a call n2 still had in flight may replace the marker.
        Func<RedisKey[], RedisResult, Task> LoseReplyOf(int node) => (keys, reply) =>
        {
            if (keys.Contains(Scope.GenerationKey()) && RedisGenerationRead.From(((RedisResult[])reply!)[0]).Reset && Interlocked.Exchange(ref losing, 0) == 1)
            {
                dropped = true;
                droppedBy = node;
                throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown);
            }

            return Task.CompletedTask;
        };

        var hooked1 = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), afterReply: LoseReplyOf(0));
        var hooked2 = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), afterReply: LoseReplyOf(1));
        await using var n1 = WorkerHost(b => b.UseRedis(hooked1, StoreOptions));
        await using var n2 = WorkerHost(b => b.UseRedis(hooked2, StoreOptions));
        await using var n3 = RedisHost.Create(b =>
        {
            b.UseRedis(Scope.ConnectionString(), StoreOptions).AddClient();
            b.Services.AddHealthChecks().AddBellhopHealthCheck();
        });
        RedisHost[] hosts = [n1, n2, n3];
        foreach (var host in hosts)
        {
            await host.StartAsync();
        }

        var stores = hosts.Select(h => (RedisJobStore)h.Store).ToList();
        await Pacing.HostsUntilAsync(hosts, () => stores[0].Generation.LastSeen is not null && stores[1].Generation.LastSeen is not null, "the workers saw the marker");
        await Task.Delay(100, Ct);
        Volatile.Write(ref losing, 1);
        await Scope.RemoveGenerationAsync();
        await Pacing.HostsUntilAsync([n1], async () => !(await Scope.GenerationAsync()).IsMissing, "a worker's script replaced the marker");
        await ReconciledAsync(hosts, stores[0]);
        await Pacing.HostsUntilAsync(hosts, () => stores[1].Readiness.State == RedisStoreState.Ready, "n2's reconciliation ended");
        var marker = await Scope.GenerationAsync();
        var record = await Scope.ResetAsync();
        var unacknowledged = new List<HealthReportEntry>();
        foreach (var host in hosts)
        {
            unacknowledged.AddRange(await RunsAsync(host, 3));
        }

        (await stores[2].AcknowledgeResetAsync((await stores[2].ReadResetAsync(Ct))!.ResetAt, Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
        var acknowledged = new List<HealthReportEntry>();
        foreach (var host in hosts)
        {
            acknowledged.Add((await RunsAsync(host, 3))[^1]);
        }

        dropped.Should().BeTrue("the reply of the script that replaced the marker was lost");
        record.Should().Be(ResetHash.Unacknowledged(marker.LastReset!.Value), "the script wrote the record with the replacement");
        hosts.SelectMany(h => h.Logs.Entries).Where(e => e.EventId.Id is 4315 or 4320).Should().BeEmpty("no node logged StoreWasReset or the state it lost");
        stores.Should().AllSatisfy(s => s.Generation.RememberedReset.Should().BeNull("no node remembers the reset"));
        hosts[droppedBy].Logged("StoreReconciliationJoined").Should().NotBeEmpty("the node joined the value its own lost call wrote");
        unacknowledged.Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(HealthStatus.Degraded, "the record alone keeps every node Degraded");
            r.Description.Should().Contain(_resetReason);
        });
        acknowledged.Select(r => r.Status).Should().AllBeEquivalentTo(HealthStatus.Healthy, "once acknowledged every node recovers");
    }

    private RedisHost WorkerHost(Action<BellhopBuilder>? store = null, int healthyAfterPasses = 3) =>
        RedisHost.Create(
            b =>
            {
                if (store is null)
                {
                    b.UseRedis(Scope.ConnectionString(), StoreOptions);
                }
                else
                {
                    store(b);
                }

                b.AddWorker();
                b.Services.AddHealthChecks().AddBellhopHealthCheck();
            },
            new Dictionary<string, string?>
            {
                ["Bellhop:LeaseDuration"] = "00:00:01",
                ["Bellhop:HealthyAfterPasses"] = healthyAfterPasses.ToString(CultureInfo.InvariantCulture),
            });

    private void StoreOptions(RedisStoreOptions options)
    {
        options.KeyPrefix = Scope.Prefix;
        options.StaleNodeAge = _staleNodeAge;
    }

    private static Task HealthyAsync(RedisHost host) =>
        Pacing.HostsUntilAsync(
            [host],
            async () => ((RedisJobStore)host.Store).Generation.LastSeen is not null && (await CheckAsync(host)).Status == HealthStatus.Healthy,
            "the node saw the marker and is Healthy");

    /// <summary>Drives the hosts until <paramref name="store"/> reconciled after the marker went and is Ready again.</summary>
    private static async Task ReconciledAsync(IReadOnlyList<RedisHost> hosts, RedisJobStore store)
    {
        await Pacing.HostsUntilAsync(hosts, () => store.Readiness.State == RedisStoreState.Reconciling || store.Generation.Reconciling is not null, "the node reconciles");
        await Pacing.HostsUntilAsync(hosts, () => store.Readiness.State == RedisStoreState.Ready, "the reconciliation ended");
    }

    /// <summary>Drives the hosts until every running node has sent more than <paramref name="count"/> heartbeats.</summary>
    private static async Task HeartbeatsAsync(IReadOnlyList<RedisHost> hosts, RedisJobStore store, int count)
    {
        var seen = new Dictionary<string, HashSet<DateTimeOffset>>(StringComparer.Ordinal);
        await Pacing.HostsUntilAsync(
            hosts,
            async () =>
            {
                var running = (await store.GetNodesAsync(TestContext.Current.CancellationToken)).Where(n => n.StoppedAt is null).ToList();
                foreach (var node in running)
                {
                    (seen.TryGetValue(node.Node, out var times) ? times : seen[node.Node] = []).Add(node.LastHeartbeatAt);
                }

                return running.Count == hosts.Count && running.All(n => seen[n.Node].Count > count);
            },
            "the running nodes sent their heartbeats");
    }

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
}
