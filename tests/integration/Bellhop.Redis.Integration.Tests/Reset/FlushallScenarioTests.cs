using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// A FLUSHALL a worker host detects, with LeaseDuration lowered to a few seconds: its code-defined recurring job comes back
/// Active although it was paused, its claims wait for the reconciliation, and its reset keeps the node Degraded until it is
/// acknowledged. The host's clock is a fake the test moves to drive its loops; the reconciliation's wait passes in real
/// time on the server's clock.
/// </summary>
/// <remarks>
/// The health checks after the drive run in real time while no clock moves, so no heartbeat is sent between them.
/// StaleNodeAge is NodeLostAfter here: at its default, LeaseDuration, a slow series of runs would find no worker node
/// registered and report Unhealthy on MinNodesAlive.
/// </remarks>
public sealed class FlushallScenarioTests(RedisServer server) : RedisTest(server)
{
    private const string _nightly = "nightly-cleanup";
    private const string _resetReason = "was reset at";

    private static readonly TimeSpan _staleNodeAge = TimeSpan.FromMinutes(5);

    [Fact]
    [Trait("Req", "SCN-500")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-508")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "TECH-101")]
    public async Task Scn500_FlushallIsDetected_AndRecurringJobsComeBack()
    {
        var leaseDuration = TimeSpan.FromSeconds(3);
        await using var host = WorkerHost(leaseDuration, b => b.AddRecurring(_nightly, "0 3 * * *", new PlainJob("ada@example.com", 1)));
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var recurring = host.Host.Services.GetRequiredService<IRecurringJobManager>();
        await Pacing.HostsUntilAsync(
            [host],
            async () => store.Generation.LastSeen is not null && (await recurring.ListAsync(Ct)).Count == 1 && (await CheckAsync(host)).Status == HealthStatus.Healthy,
            "n1 saw the marker, stored nightly-cleanup and is Healthy");
        (await recurring.PauseAsync(_nightly, Ct)).Should().BeTrue();

        await Scope.FlushAsync();
        var job = (await host.Client.EnqueueAsync(new PlainJob("bob@example.com", 2), ct: Ct)).JobId;
        HealthReportEntry? reconciling = null;
        await Pacing.HostsUntilAsync(
            [host],
            async () =>
            {
                var marker = await Scope.GenerationAsync();
                var state = (await store.GetJobAsync(job, Ct))!.State;
                if (state != JobState.Enqueued)
                {
                    (marker.IsMissing || marker.IsFlagged).Should().BeFalse("no job is claimed while the marker is missing or flagged");
                }

                // A flush erases the node's registration too, which reports it Unhealthy until its next heartbeat.
                if (reconciling is null && store.Readiness.State == RedisStoreState.Reconciling && (await store.GetNodesAsync(Ct)).Count == 1)
                {
                    reconciling = await CheckAsync(host);
                }

                // The node logs StoreReconciled after it becomes Ready, so another loop can claim and run the job first.
                return state == JobState.Succeeded && host.Logged("StoreReconciled").Count > 0;
            },
            "the job ran after the reconciliation, which the node logged");

        var generation = await Scope.GenerationAsync();
        (generation.IsMissing, generation.IsFlagged).Should().Be((false, false), "the marker is present without the reconciling flag");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        var record = await Scope.ResetAsync();
        record.Should().Be(ResetHash.Unacknowledged(generation.LastReset!.Value), "the reset is recorded as unacknowledged");
        var claimed = (await store.GetJobHistoryAsync(job, Ct))!.First(t => t.To == JobState.Processing);
        claimed.At.Should().BeOnOrAfter(RedisText.Time(record.Reset!.Value) + leaseDuration, "claims resume only once the reconciliation's wait has passed");
        var nightly = (await recurring.ListAsync(Ct)).Should().ContainSingle().Which;
        (nightly.Name, nightly.State).Should().Be((_nightly, RecurringJobState.Active), "the code-defined job exists again, Active although it was paused before the flush");
        var wasReset = host.Logged("StoreWasReset").Should().ContainSingle().Which;
        wasReset.Level.Should().Be(LogLevel.Error);
        var lost = host.Logged("StoreResetStateLost").Should().ContainSingle().Which;
        (lost.EventId.Id, lost.Level).Should().Be((4320, LogLevel.Error));
        host.Logs.Entries.Where(e => e.EventId.Id is 4315 or 4320).Select(e => e.EventId.Id).Should().Equal([4315, 4320]);
        host.Logged("StoreReconciled").Should().ContainSingle();
        reconciling.Should().NotBeNull();
        reconciling!.Value.Status.Should().Be(HealthStatus.Degraded, reconciling.Value.Description);
        reconciling.Value.Description.Should().Contain("reconciling after a reset").And.Contain(_resetReason);

        var unacknowledged = await RunsAsync(host, 3);
        var resetAt = RedisText.Time(record.Reset!.Value);
        unacknowledged.Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(HealthStatus.Degraded, "the reset stays unacknowledged after the reconciliation");
            r.Description.Should().Contain(_resetReason).And.NotContain("reconciling after a reset");
            r.Data[RedisJobStore.UnacknowledgedResetKey].Should().Be(resetAt.ToString("O", CultureInfo.InvariantCulture));
        });
        var named = DateTimeOffset.Parse((string)unacknowledged[^1].Data[RedisJobStore.UnacknowledgedResetKey], CultureInfo.InvariantCulture);
        (await store.AcknowledgeResetAsync(named, Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged, "the health data names the reset");
        var acknowledged = await RunsAsync(host, 3);

        acknowledged.Select(r => r.Status).Should().Equal([HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy], "the node recovers through HealthyAfterPasses passing runs");
        acknowledged.Should().AllSatisfy(r => r.Description.Should().NotContain(_resetReason));
    }

    private RedisHost WorkerHost(TimeSpan leaseDuration, Action<BellhopBuilder>? configure = null) =>
        RedisHost.Create(
            b =>
            {
                b.UseRedis(Scope.ConnectionString(), o =>
                {
                    o.KeyPrefix = Scope.Prefix;
                    o.StaleNodeAge = _staleNodeAge;
                }).AddWorker();
                b.Services.AddHealthChecks().AddBellhopHealthCheck();
                configure?.Invoke(b);
            },
            new Dictionary<string, string?>
            {
                ["Bellhop:LeaseDuration"] = leaseDuration.ToString("c", CultureInfo.InvariantCulture),
                ["Bellhop:DefaultJobTimeout"] = "01:00:00",
            });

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
