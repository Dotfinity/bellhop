using Bellhop.EntityFrameworkCore;
using Bellhop.Jobs;
using Bellhop.Samples.Jobs;
using Bellhop.Samples.TransactionalEnqueue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Bellhop.Samples.IntegrationTests;

/// <summary>
/// Bellhop on PostgreSQL, in a host set up as an application's: each test starts its own host with a worker, on the
/// class's server.
/// </summary>
public sealed class PostgreSqlTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>, IAsyncLifetime
{
    private static readonly TimeSpan _completionTimeout = TimeSpan.FromSeconds(30);

    private readonly RecordingOrderNotifier _notifier = new();
    private IHost? _host;

    private IJobClient Jobs => _host!.Services.GetRequiredService<IJobClient>();

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder();
        // As the transactional-enqueue sample's Program.cs: one database for the orders and the jobs.
        builder.Services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(postgres.ConnectionString));
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UsePostgres(postgres.ConnectionString);
            bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>();
            bellhop.AddJobsFromAssemblyContaining<ShipOrder>();
            bellhop.AddWorker();
        });
        builder.Services.AddSingleton<IOrderNotifier>(_notifier);
        _host = builder.Build();
        await _host.StartAsync(ct);

        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().CreateOrdersTableAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
    }

    [Fact]
    [Trait("Req", "TECH-106")]
    public async Task AnEnqueuedJob_IsRunByTheWorker_ToSucceeded()
    {
        var ct = TestContext.Current.CancellationToken;
        var orderId = Guid.NewGuid();

        var enqueued = await Jobs.EnqueueAsync(new SendOrderConfirmation(orderId), ct: ct);
        var job = await Jobs.WaitForCompletionAsync(enqueued.JobId, _completionTimeout, ct);

        job!.State.Should().Be(JobState.Succeeded);
        _notifier.Confirmations.Should().Contain(orderId);
    }

    [Fact]
    [Trait("Req", "TECH-106")]
    public async Task AJobEnqueuedInACommittedTransaction_Runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var orderId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var enqueued = await Jobs.EnqueueAsync(
            new SendOrderConfirmation(orderId), new EnqueueOptions { Transaction = transaction }, ct);
        await transaction.CommitAsync(ct);
        var job = await Jobs.WaitForCompletionAsync(enqueued.JobId, _completionTimeout, ct);

        job!.State.Should().Be(JobState.Succeeded);
        _notifier.Confirmations.Should().Contain(orderId);
    }

    [Fact]
    [Trait("Req", "TECH-106")]
    public async Task AJobEnqueuedInARolledBackTransaction_IsNeverStored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var enqueued = await Jobs.EnqueueAsync(
            new SendOrderConfirmation(Guid.NewGuid()), new EnqueueOptions { Transaction = transaction }, ct);
        await transaction.RollbackAsync(ct);

        // No job, so no worker can ever claim it.
        (await Jobs.GetAsync(enqueued.JobId, ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-106")]
    public async Task AnOrderAndItsJob_SavedThroughEfCoreInOneTransaction_AreCommittedTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        var order = new Order { Id = Guid.NewGuid(), Customer = "Ada Lovelace" };

        JobId jobId;
        await using (var scope = _host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            jobId = (await db.EnqueueAsync(new ShipOrder(order.Id), ct: ct)).JobId;
            await transaction.CommitAsync(ct);
        }

        var job = await Jobs.WaitForCompletionAsync(jobId, _completionTimeout, ct);

        job!.State.Should().Be(JobState.Succeeded);
        (await FindOrderAsync(order.Id, ct))!.ShippedAt.Should().NotBeNull("the job shipped the order it was saved with");
    }

    [Fact]
    [Trait("Req", "TECH-106")]
    public async Task AnOrderAndItsJob_SavedThroughEfCoreInOneTransaction_AreRolledBackTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        var order = new Order { Id = Guid.NewGuid(), Customer = "Ada Lovelace" };

        JobId jobId;
        await using (var scope = _host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            jobId = (await db.EnqueueAsync(new ShipOrder(order.Id), ct: ct)).JobId;
            await transaction.RollbackAsync(ct);
        }

        (await FindOrderAsync(order.Id, ct)).Should().BeNull();
        (await Jobs.GetAsync(jobId, ct)).Should().BeNull();
    }

    // A new scope's context, so the order is read from the database rather than from the context that saved it.
    private async Task<Order?> FindOrderAsync(Guid orderId, CancellationToken ct)
    {
        await using var scope = _host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        return await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId, ct);
    }
}
