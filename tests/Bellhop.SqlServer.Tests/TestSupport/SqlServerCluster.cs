using System.Globalization;
using Bellhop.Hosting;
using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// Nodes on one SQL Server database, each with a store of its own, as separate processes would have: their own
/// connections, sessions and migration locks. Each store's log is captured, and scanned for the canary secrets. Each
/// store's sessions carry its node's position as their application name (<see cref="NodeOf"/>), so a session found at
/// the server can be told apart by node.
/// </summary>
internal sealed class SqlServerCluster : IAsyncDisposable
{
    private readonly List<ILoggerFactory> _loggerFactories;
    private readonly List<SqlServerJobStore> _stores;

    private SqlServerCluster(List<JobNode> nodes, List<CapturingLoggerProvider> storeLogs, List<SqlServerJobStore> stores, List<ILoggerFactory> loggerFactories)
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

    public static async Task<SqlServerCluster> CreateAsync(
        TestDatabase database,
        int count,
        string schema = "bellhop",
        bool worker = false,
        Action<BellhopBuilder>? configure = null)
    {
        var now = await database.NowAsync();
        var storeLogs = new List<CapturingLoggerProvider>();
        var loggerFactories = new List<ILoggerFactory>();
        var stores = new List<SqlServerJobStore>();
        var nodes = new List<JobNode>();
        for (var i = 0; i < count; i++)
        {
            var logs = new CapturingLoggerProvider();
            var loggerFactory = LoggerFactory.Create(logging => logging
                .AddProvider(logs)
                .AddProvider(new SecretScanningLoggerProvider())
                .SetMinimumLevel(LogLevel.Trace));
            var connectionString = new SqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = ApplicationName(i) }.ConnectionString;
            var store = new SqlServerJobStore(connectionString, new SqlServerStoreOptions { Schema = schema }, loggerFactory);
            storeLogs.Add(logs);
            loggerFactories.Add(loggerFactory);
            stores.Add(store);
            nodes.Add(JobNode.Create(store, worker: worker, claims: false, configure: configure, clock: now));
        }

        return new SqlServerCluster(nodes, storeLogs, stores, loggerFactories);
    }

    /// <summary>The position of the node whose store's sessions carry <paramref name="applicationName"/>.</summary>
    public static int NodeOf(string applicationName) =>
        int.Parse(applicationName.AsSpan(ApplicationName(0).Length - 1), CultureInfo.InvariantCulture);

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

    private static string ApplicationName(int node) => string.Create(CultureInfo.InvariantCulture, $"bellhop-node-{node}");
}
