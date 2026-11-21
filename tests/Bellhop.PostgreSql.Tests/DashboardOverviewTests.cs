using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The dashboard's overview on the PostgreSQL store, through the JSON API of a web application in a test server: the
/// counts by state equal the table's, and the no-worker condition judged by the database's clock.
/// </summary>
public sealed class DashboardOverviewTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "NFR-41")]
    public async Task JobsInEveryState_AreShownWithTheStoresCountForEachState()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var states = Enum.GetValues<JobState>();
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                await PostgresJobs.InStateAsync(db, store, states[i]);
            }
        }

        await using var host = await DashboardHost.StartAsync(db.ConnectionString, bellhop: b => b.AddClient());
        var counts = (await host.OverviewAsync()).GetProperty("counts");

        foreach (var state in states)
        {
            var name = char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..];
            var stored = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)state}");
            counts.GetProperty(name).GetInt64().Should().Be(stored, "the table holds {0} {1} jobs", stored, state);
            stored.Should().Be(Array.IndexOf(states, state) + 1);
        }
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "TECH-37")]
    public async Task NoWorkerEverConnected_IsNotRunning_WithNoTime()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var host = await DashboardHost.StartAsync(db.ConnectionString, bellhop: b => b.AddClient());

        var worker = (await host.OverviewAsync()).GetProperty("worker");

        worker.GetProperty("running").GetBoolean().Should().BeFalse();
        worker.GetProperty("lastSeenAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(299, true)]
    [InlineData(301, false)]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "TECH-37")]
    public async Task TheOnlyWorkersLastHeartbeat_RunsExactlyWhileWithinNodeLostAfter_ByTheDatabasesClock(int secondsAgo, bool running)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var store = await db.CreateMigratedStoreAsync())
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", ["PlainJob"]), Ct);
        }

        await db.ExecuteAsync($"UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '{secondsAgo} seconds'");
        var seen = await db.ScalarAsync<DateTimeOffset>("SELECT last_heartbeat_at FROM bellhop.nodes");
        await using var host = await DashboardHost.StartAsync(db.ConnectionString, bellhop: b => b.AddClient());

        var overview = await host.OverviewAsync();

        var worker = overview.GetProperty("worker");
        worker.GetProperty("running").GetBoolean().Should().Be(running, "the heartbeat is {0} s old and NodeLostAfter is 5 min", secondsAgo);
        worker.GetProperty("lastSeenAt").GetDateTimeOffset().Should().Be(seen);
        var node = overview.GetProperty("nodes").EnumerateArray().Should().ContainSingle().Subject;
        (node.GetProperty("node").GetString(), node.GetProperty("alive").GetBoolean()).Should().Be(("worker-1", running));
    }
}
