using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests.Continuations;

/// <summary>
/// A client node on one store, and worker nodes, started on demand, each on a store of its own, as separate processes
/// would be; every node registers the step job and records its events, and a further store reads what they wrote.
/// </summary>
internal sealed class ContinuationNodes : IAsyncDisposable
{
    private readonly PostgreSqlJobStore _clientStore;
    private readonly DateTimeOffset _now;
    private readonly Action<BellhopBuilder>? _jobs;
    private readonly List<(JobNode Node, PostgreSqlJobStore Store)> _workers = [];

    private ContinuationNodes(TestDatabase db, PostgreSqlJobStore clientStore, PostgreSqlJobStore reader, DateTimeOffset now, Action<BellhopBuilder>? jobs)
    {
        Db = db;
        _clientStore = clientStore;
        Reader = reader;
        _now = now;
        _jobs = jobs;
        ClientEvents = new CommittedEventLog(reader);
        WorkerEvents = new CommittedEventLog(reader);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TestDatabase Db { get; }

    public PostgreSqlJobStore Reader { get; }

    public ContinuationRuns Runs { get; } = new();

    public CommittedEventLog ClientEvents { get; }

    /// <summary>The events of every worker node, each with the id of the node that raised it.</summary>
    public CommittedEventLog WorkerEvents { get; }

    public JobNode Client { get; private set; } = null!;

    /// <param name="server">The suite's server, on which the nodes get a database of their own.</param>
    /// <param name="jobs">More jobs every node registers, besides the step job.</param>
    public static async Task<ContinuationNodes> CreateAsync(PostgresServer server, Action<BellhopBuilder>? jobs = null)
    {
        var db = await server.CreateDatabaseAsync();
        var nodes = new ContinuationNodes(db, await db.CreateMigratedStoreAsync(), db.CreateStore(), await db.NowAsync(), jobs);
        nodes.Client = await JobNode.StartAsync(nodes._clientStore, configure: nodes.Jobs(nodes.ClientEvents), clock: nodes._now);
        return nodes;
    }

    /// <param name="concurrency">How many jobs the worker runs at once; the default when null.</param>
    public async Task<JobNode> StartWorkerAsync(int? concurrency = null)
    {
        var store = Db.CreateStore();
        var configuration = concurrency is { } slots
            ? new Dictionary<string, string?> { ["Bellhop:Worker:Concurrency"] = slots.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : null;
        var worker = await JobNode.StartAsync(store, worker: true, configure: Jobs(WorkerEvents), configuration: configuration, clock: _now);
        _workers.Add((worker, store));
        return worker;
    }

    /// <summary>
    /// Moves every worker's clock on by <paramref name="step"/>, its PollInterval when none is given, until the
    /// condition holds.
    /// </summary>
    public Task RunUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? step = null) =>
        Polling.UntilAsync(
            async () =>
            {
                foreach (var (worker, _) in _workers)
                {
                    worker.Clock.Advance(step ?? worker.PollInterval);
                }

                return await condition();
            },
            what);

    public async Task<JobInfo> JobAsync(JobId id) => (await Reader.GetJobAsync(id, Ct))!;

    public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) => (await Reader.GetJobHistoryAsync(id, Ct))!;

    public async ValueTask DisposeAsync()
    {
        foreach (var (worker, _) in _workers)
        {
            await worker.DisposeAsync();
        }

        await Client.DisposeAsync();
        foreach (var (_, store) in _workers)
        {
            await store.DisposeAsync();
        }

        await _clientStore.DisposeAsync();
        await Reader.DisposeAsync();
        await Db.DisposeAsync();
    }

    private Action<BellhopBuilder> Jobs(CommittedEventLog events) => bellhop =>
    {
        bellhop.Services.AddSingleton(Runs);
        bellhop.Services.AddSingleton(events);
        bellhop.Services.AddSingleton<IJobEvents, CommittedEventRecorder>();
        bellhop.AddJob<ContinuationStepJob, ContinuationStepJobHandler>();
        _jobs?.Invoke(bellhop);
    };
}
