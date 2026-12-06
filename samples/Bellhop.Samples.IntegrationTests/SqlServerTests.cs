using Bellhop.Jobs;
using Bellhop.Samples.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bellhop.Samples.IntegrationTests;

/// <summary>
/// Bellhop on SQL Server, in a host set up as an application's: each test starts its own host with a worker, on the
/// class's server.
/// </summary>
public sealed class SqlServerTests(SqlServerFixture sqlServer) : IClassFixture<SqlServerFixture>, IAsyncLifetime
{
    private static readonly TimeSpan _completionTimeout = TimeSpan.FromSeconds(30);

    private readonly RecordingOrderNotifier _notifier = new();
    private IHost? _host;

    private IJobClient Jobs => _host!.Services.GetRequiredService<IJobClient>();

    public async ValueTask InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UseSqlServer(sqlServer.ConnectionString);
            bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>();
            bellhop.AddWorker();
        });
        builder.Services.AddSingleton<IOrderNotifier>(_notifier);
        _host = builder.Build();
        await _host.StartAsync(TestContext.Current.CancellationToken);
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
        await using var connection = new SqlConnection(sqlServer.ConnectionString);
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
        await using var connection = new SqlConnection(sqlServer.ConnectionString);
        await connection.OpenAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var enqueued = await Jobs.EnqueueAsync(
            new SendOrderConfirmation(Guid.NewGuid()), new EnqueueOptions { Transaction = transaction }, ct);
        await transaction.RollbackAsync(ct);

        // No job, so no worker can ever claim it.
        (await Jobs.GetAsync(enqueued.JobId, ct)).Should().BeNull();
    }
}
