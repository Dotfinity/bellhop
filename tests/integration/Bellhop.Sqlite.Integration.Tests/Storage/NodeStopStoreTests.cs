using Bellhop.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// A node's clean stop on the SQLite store: it marks the node's record with the store's time, leaves its last heartbeat
/// as it was, and the node's next heartbeat clears the mark.
/// </summary>
public sealed class NodeStopStoreTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    public async Task AStop_MarksOnlyThatNodeWithTheStoresTime_AndItsNextHeartbeatClearsTheMark()
    {
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_start);
        var store = db.CreateStore(clock: clock);
        await store.MigrateAsync(Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node-a", ["PlainJob"]), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node-b", ["PlainJob"]), Ct);

        clock.Advance(TimeSpan.FromSeconds(5));
        await store.RecordNodeStoppedAsync("node-a", Ct);
        var stopped = await store.GetNodesAsync(Ct);

        clock.Advance(TimeSpan.FromSeconds(5));
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node-a", ["PlainJob"]), Ct);
        var restarted = await store.GetNodesAsync(Ct);

        stopped.Select(n => (n.Node, n.LastHeartbeatAt, n.StoppedAt)).Should().Equal(
            ("node-a", _start, (DateTimeOffset?)_start.AddSeconds(5)),
            ("node-b", _start, (DateTimeOffset?)null));
        restarted.Select(n => (n.Node, n.LastHeartbeatAt, n.StoppedAt)).Should().Equal(
            ("node-a", _start.AddSeconds(10), (DateTimeOffset?)null),
            ("node-b", _start, (DateTimeOffset?)null));
    }

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    public async Task AStopOfANodeWithNoRecord_StoresNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(clock: new FakeTimeProvider(_start));
        await store.MigrateAsync(Ct);

        await store.RecordNodeStoppedAsync("node-a", Ct);

        (await store.GetNodesAsync(Ct)).Should().BeEmpty();
    }
}
