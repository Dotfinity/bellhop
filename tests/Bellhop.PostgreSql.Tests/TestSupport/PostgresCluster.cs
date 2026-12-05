using Bellhop.Hosting;
using Bellhop.PostgreSql.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Nodes on one PostgreSQL database, each with a store of its own, as separate processes would have: their own
/// connection pools, sessions and migration locks. Each store's log is captured, and scanned for the canary secrets.
/// </summary>
internal sealed class PostgresCluster : IAsyncDisposable
{
    private readonly List<ILoggerFactory> _loggerFactories;
    private readonly List<PostgreSqlJobStore> _stores;

    private PostgresCluster(List<JobNode> nodes, List<CapturingLoggerProvider> storeLogs, List<PostgreSqlJobStore> stores, List<ILoggerFactory> loggerFactories)
    {
        Nodes = nodes;
        StoreLogs = storeLogs;
        _stores = stores;
        _loggerFactories = loggerFactories;
    }

    public IReadOnlyList<JobNode> Nodes { get; }

    /// <summary>What each node's store logged, by the node's position.</summary>
    public IReadOnlyList<CapturingLoggerProvider> StoreLogs { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<PostgresCluster> CreateAsync(
        TestDatabase database,
        int count,
        string schema = "bellhop",
        bool worker = false,
        Action<BellhopBuilder>? configure = null)
    {
        var now = await database.NowAsync();
        var storeLogs = new List<CapturingLoggerProvider>();
        var loggerFactories = new List<ILoggerFactory>();
        var stores = new List<PostgreSqlJobStore>();
        var nodes = new List<JobNode>();
        for (var i = 0; i < count; i++)
        {
            var logs = new CapturingLoggerProvider();
            var loggerFactory = LoggerFactory.Create(logging => logging
                .AddProvider(logs)
                .AddProvider(new SecretScanningLoggerProvider())
                .SetMinimumLevel(LogLevel.Trace));
            var store = database.CreateStore(schema, loggerFactory);
            storeLogs.Add(logs);
            loggerFactories.Add(loggerFactory);
            stores.Add(store);
            nodes.Add(JobNode.Create(store, worker: worker, claims: false, configure: configure, clock: now));
        }

        return new PostgresCluster(nodes, storeLogs, stores, loggerFactories);
    }

    /// <summary>The node's store log entries named <paramref name="eventName"/>.</summary>
    public IReadOnlyList<LogEntry> StoreLogged(int node, string eventName) =>
        [.. StoreLogs[node].Entries.Where(e => e.EventId.Name == eventName)];

    /// <summary>Starts one node; the outcome is null when the start completed, or what it threw.</summary>
    public Task<Exception?> TryStartAsync(int node, CancellationToken? ct = null) =>
        Task.Run(async () =>
        {
            try
            {
                await Nodes[node].Host.StartAsync(ct ?? Ct);
                return null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
            {
                SecretScan.Scan(exception);
                return (Exception?)exception;
            }
        });

    /// <summary>Starts every node at once.</summary>
    public async Task<Exception?[]> TryStartAllAsync() =>
        await Task.WhenAll(Enumerable.Range(0, Nodes.Count).Select(i => TryStartAsync(i)));

    public NodeState StateOf(int node) => Nodes[node].Host.Node().State;

    public async ValueTask DisposeAsync()
    {
        foreach (var node in Nodes)
        {
            await node.DisposeAsync();
        }

        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _loggerFactories.ForEach(f => f.Dispose());
    }
}
