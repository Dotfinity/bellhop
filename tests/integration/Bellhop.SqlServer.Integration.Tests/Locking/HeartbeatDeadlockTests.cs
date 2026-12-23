using Bellhop.Nodes;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// The heartbeats of nodes that are back after more than 31 days, sent at once, each beside the others' removal of the
/// records that old: none is chosen as a deadlock's victim. A heartbeat locks its node's row and then the row's index
/// entries, so a removal that locked an old record's index entry first would cross it.
/// </summary>
public sealed class HeartbeatDeadlockTests(SqlServerServer server)
{
    private const int _nodes = 12;
    private const int _rounds = 40;

    private static readonly string _gone = string.Join(
        ", ", Enumerable.Range(0, 40).Select(i => $"(N'gone-{i}', N'[]', N'[]', SYSUTCDATETIME(), N'default')"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-105")]
    public async Task HeartbeatsOfNodesBackAtOnce_BesideTheRemovalOfOldRecords_AreNeverADeadlocksVictim(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot: readCommittedSnapshot, durable: true);
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);

        for (var round = 0; round < _rounds; round++)
        {
            await db.ExecuteAsync(
                $"""
                INSERT INTO bellhop.nodes (node, names, recurring_jobs, last_heartbeat_at, namespace)
                VALUES {_gone};
                UPDATE bellhop.nodes SET last_heartbeat_at = DATEADD(day, -32, SYSUTCDATETIME());
                """);

            await RaceGate.RunAsync(
                _nodes,
                async c =>
                {
                    await store.RecordHeartbeatAsync(new NodeHeartbeat($"back-{c}", ["PlainJob"]), Ct);
                    return true;
                });

            DeadlockVictim.Retried(logs).Should().BeEmpty("round {0}: no heartbeat was chosen as a deadlock's victim", round);
            await store.RecordHeartbeatAsync(new NodeHeartbeat("back-0", ["PlainJob"]), Ct);
            (await store.GetNodesAsync(Ct)).Select(n => n.Node).Should().BeEquivalentTo(
                Enumerable.Range(0, _nodes).Select(c => $"back-{c}"), "round {0}: only the nodes that sent a heartbeat are left", round);
        }
    }
}
