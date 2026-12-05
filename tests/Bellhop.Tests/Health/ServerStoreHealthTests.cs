using Bellhop.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Tests.Health;

/// <summary>
/// The health check on a store that checks its server (<see cref="IServerStore"/>): each run's result carries what the
/// store read about the server, the store's reason makes the node Degraded from Healthy and from Unhealthy, a check that
/// reports Unhealthy wins on the same run, and a store that refuses its server is Unhealthy without its message.
/// </summary>
public sealed class ServerStoreHealthTests
{
    private const string _nearMaxMemory = "the server uses 900 of its maxmemory of 1000 bytes";

    [Fact]
    [Trait("Req", "REQ-506")]
    public async Task EveryRun_CarriesTheStoresReadingOfItsServer_AsTheResultsData()
    {
        var store = Store();
        await using var node = await StartAsync(store);
        store.Reading = Reading(degraded: null, ("redis.persistence", "aof"), ("redis.used_memory", 5L));

        var first = await node.CheckHealthAsync();
        store.Reading = Reading(degraded: null, ("redis.persistence", "snapshot-or-none"));
        var second = await node.CheckHealthAsync();

        first.Data.Should().BeEquivalentTo(new Dictionary<string, object> { ["redis.persistence"] = "aof", ["redis.used_memory"] = 5L });
        second.Data.Should().BeEquivalentTo(new Dictionary<string, object> { ["redis.persistence"] = "snapshot-or-none" }, "each run reads the server again");
        store.Readings.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-519")]
    public async Task StoresReason_ReportsAHealthyNodeDegraded_AndOnlyPassingRunsInARowMakeItHealthyAgain()
    {
        var store = Store();
        await using var node = await StartAsync(store);
        await node.BecomeHealthyAsync();

        store.Reading = Reading(_nearMaxMemory, ("redis.used_memory", 900L));
        var degraded = await node.CheckHealthAsync();
        store.Reading = Reading(degraded: null);
        var after = await node.CheckHealthAsync(3);

        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded.Description.Should().Contain(_nearMaxMemory);
        degraded.Data.Should().ContainKey("redis.used_memory", "a Degraded result still carries the reading");
        after.Should().Equal([HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy], "the node needs HealthyAfterPasses passing runs in a row");
    }

    [Fact]
    [Trait("Req", "REQ-519")]
    public async Task StoresReason_OnARecoveringUnhealthyNode_ReportsItDegraded()
    {
        var store = Store();
        await using var node = await StartAsync(store);
        store.Observed.ClockFailure = new IOException("The server did not answer.");
        (await node.CheckHealthAsync()).Status.Should().Be(HealthStatus.Unhealthy);

        store.Observed.ClockFailure = null;
        store.Reading = Reading(_nearMaxMemory);
        var recovering = await node.CheckHealthAsync();

        recovering.Status.Should().Be(HealthStatus.Degraded, "a node recovering from Unhealthy drops to Degraded while the reason holds");
        recovering.Description.Should().Contain(_nearMaxMemory);
    }

    [Theory]
    [Trait("Req", "REQ-519")]
    [Trait("Req", "REQ-31")]
    [InlineData("store unreachable")]
    [InlineData("schema not accepted")]
    public async Task StoresReason_WithACheckThatReportsUnhealthyFailing_OnTheSameRun_ReportsUnhealthy(string failing)
    {
        var store = Store();
        await using var node = await StartAsync(store);
        await node.BecomeHealthyAsync();
        store.Reading = Reading(_nearMaxMemory);
        if (failing == "store unreachable")
        {
            store.Observed.ClockFailure = new IOException("The server did not answer.");
        }
        else
        {
            store.Observed.Schema = new StoreSchema(5, 1);
        }

        var result = await node.CheckHealthAsync();

        result.Status.Should().Be(HealthStatus.Unhealthy, "Unhealthy takes precedence over Degraded on the same run");
        result.Description.Should().NotContain(_nearMaxMemory, "the description gives the reasons of the status it reports");
    }

    [Theory]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-502")]
    [InlineData(true, "the store refuses its server")]
    [InlineData(false, "the store could not be reached (IOException)")]
    public async Task ReadingThatFails_ReportsUnhealthy_NamingARefusalAsOne_WithoutTheFailuresMessage(bool refused, string reason)
    {
        var store = Store();
        await using var node = await StartAsync(store);
        Exception failure = refused
            ? new StoreServerRefusedException("The server refused the trivial script: start it with --lua.")
            : new IOException("The server did not answer.");
        store.ReadingFailure = failure;

        var result = await node.CheckHealthAsync();

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain(reason);
        result.Description.Should().NotContain(failure.Message, "the description never carries the failure's message");
        result.Exception.Should().BeSameAs(failure);
        result.Data.Should().BeEmpty("a run that could not read the server has no reading");
    }

    [Fact]
    [Trait("Req", "REQ-506")]
    public async Task StoreWithoutAServer_GivesNoData()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new ManualClock(JobNode.Start)), configure: b => b.AddHealthCheck());

        var result = await node.CheckHealthAsync();

        result.Data.Should().BeEmpty();
    }

    private static ServerStore Store() => new(new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))));

    private static Task<JobNode> StartAsync(ServerStore store) =>
        JobNode.StartAsync(store.Observed, configure: b => b.AddHealthCheck(), present: _ => store);

    private static StoreServerReading Reading(string? degraded, params (string Key, object Value)[] data) =>
        new(data.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal), degraded);
}
