using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.EntityFrameworkCore.Tests;

/// <summary>
/// An application host on one test database, its DbContext registered with AddDbContext (or a factory) beside AddBellhop
/// with the client, and worker nodes on stores of their own that ship orders; a further store reads what they wrote.
/// </summary>
internal sealed class ShopNodes : IAsyncDisposable
{
    private readonly List<PostgreSqlJobStore> _stores = [];
    private readonly List<JobNode> _workers = [];

    private ShopNodes(TestDatabase db, PostgreSqlJobStore reader)
    {
        Db = db;
        Reader = reader;
        _stores.Add(reader);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TestDatabase Db { get; }

    public PostgreSqlJobStore Reader { get; }

    public IHost App { get; private set; } = null!;

    public CapturingLoggerProvider AppLogs { get; } = new();

    public ShippedOrders Shipped { get; } = new();

    /// <param name="contextConnectionString">The DbContext's database; the store's when null.</param>
    /// <param name="store">The application's store; <c>UsePostgres</c> on the test database when null.</param>
    /// <param name="registration">How the context is registered: "context" (AddDbContext), "factory" or "pooled factory".</param>
    public static async Task<ShopNodes> StartAsync(
        PostgresServer server,
        int workers,
        string? contextConnectionString = null,
        Action<BellhopBuilder>? store = null,
        string registration = "context")
    {
        var db = await server.CreateDatabaseAsync();
        var nodes = new ShopNodes(db, await db.CreateMigratedStoreAsync());
        await CreateOrdersTableAsync(db.ConnectionString);
        var now = await db.NowAsync();
        for (var i = 0; i < workers; i++)
        {
            var workerStore = db.CreateStore();
            nodes._stores.Add(workerStore);
            nodes._workers.Add(await JobNode.StartAsync(
                workerStore,
                worker: true,
                configure: bellhop =>
                {
                    bellhop.Services.AddSingleton(nodes.Shipped);
                    bellhop.AddJob<ShipOrder, ShipOrderHandler>();
                },
                clock: now));
        }

        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(nodes.AppLogs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        builder.Services.AddSingleton(nodes.Shipped);
        void Options(DbContextOptionsBuilder o) => o.UseNpgsql(contextConnectionString ?? db.ConnectionString);
        _ = registration switch
        {
            "context" => builder.Services.AddDbContext<ShopContext>(Options),
            "factory" => builder.Services.AddDbContextFactory<ShopContext>(Options),
            "pooled factory" => builder.Services.AddPooledDbContextFactory<ShopContext>(Options),
            _ => throw new ArgumentOutOfRangeException(nameof(registration), registration, "No such registration."),
        };
        builder.Services.AddBellhop(bellhop =>
        {
            (store ?? (b => b.UsePostgres(db.ConnectionString)))(bellhop);
            bellhop.AddClient().AddJob<ShipOrder, ShipOrderHandler>();
        });
        nodes.App = builder.Build();
        await nodes.App.StartAsync(Ct);
        return nodes;
    }

    /// <summary>Creates the context's tables in the database at <paramref name="connectionString"/>.</summary>
    public static async Task CreateOrdersTableAsync(string connectionString)
    {
        await using var context = new ShopContext(new DbContextOptionsBuilder<ShopContext>().UseNpgsql(connectionString).Options);
        await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(Ct);
    }

    /// <summary>A scope of the application, as a request's, with its DbContext.</summary>
    public AsyncServiceScope Scope(out ShopContext context)
    {
        var scope = App.Services.CreateAsyncScope();
        context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        return scope;
    }

    /// <summary>The ids of the orders stored in the test database.</summary>
    public async Task<IReadOnlyList<int>> OrdersAsync()
    {
        await using var connection = await Db.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT \"Id\" FROM \"Orders\" ORDER BY \"Id\"", connection);
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    public Task<long> JobCountAsync() => Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs");

    /// <summary>Moves each worker's clock on until two more of its claims have answered.</summary>
    public Task RunClaimPassesAsync()
    {
        var before = _workers.Select(w => w.Store.ClaimsAnsweredBy(w.Id)).ToList();
        return Eventually.Async(
            () => _workers.Select((w, i) => w.Store.ClaimsAnsweredBy(w.Id) >= before[i] + 2).All(done => done),
            "every worker claimed twice more",
            AdvanceWorkers);
    }

    /// <summary>Moves the workers' clocks on until they have shipped <paramref name="count"/> orders.</summary>
    public Task RunUntilShippedAsync(int count) =>
        Eventually.Async(() => Shipped.Orders.Count >= count, $"the workers shipped {count} orders", AdvanceWorkers, TimeSpan.FromSeconds(60));

    /// <summary>
    /// Moves the workers' clocks on until the job is stored as succeeded, which a worker writes after its handler ran.
    /// </summary>
    public Task RunUntilSucceededAsync(JobId id) =>
        Polling.UntilAsync(
            async () =>
            {
                AdvanceWorkers();
                return (await Reader.GetJobAsync(id, Ct))?.State == JobState.Succeeded;
            },
            $"job {id} succeeded",
            TimeSpan.FromSeconds(60));

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.DisposeAsync();
        }

        if (App is not null)
        {
            await App.StopAsync(CancellationToken.None);
            App.Dispose();
        }

        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        await Db.DisposeAsync();
    }

    private void AdvanceWorkers()
    {
        foreach (var worker in _workers)
        {
            worker.Clock.Advance(worker.PollInterval);
        }
    }
}
