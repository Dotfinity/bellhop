using Bellhop.Dashboard.Tests.TestSupport;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The operate API of a <see cref="DashboardHost"/> on a database of its own, whose jobs the checks write through a
/// store of their own on the same database, with the welcome job type registered.
/// </summary>
internal sealed class PostgresOperateApi : OperateApi
{
    private readonly PostgresConformanceStore _postgres;
    private readonly DashboardHost _host;

    private PostgresOperateApi(PostgresConformanceStore postgres, ConformanceQueryStore jobs, DashboardHost host)
        : base(jobs, host.Client)
    {
        _postgres = postgres;
        _host = host;
    }

    public override IRecurringJobManager Manager => _host.App.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>The database, for what a check writes or reads by SQL.</summary>
    public TestDatabase Db => _postgres.Db;

    /// <summary>The dashboard's host.</summary>
    public DashboardHost Host => _host;

    public static async Task<PostgresOperateApi> StartAsync(PostgresServer server)
    {
        var postgres = await PostgresConformanceStore.CreateAsync(server);
        var jobs = new ConformanceQueryStore(postgres);
        try
        {
            var host = await DashboardHost.StartAsync(
                postgres.Db.ConnectionString,
                bellhop: b => b.AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
                map: a => Map(a));
            return new PostgresOperateApi(postgres, jobs, host);
        }
        catch
        {
            await postgres.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs <paramref name="check"/> on a new database and host of its own.</summary>
    public static async Task RunAsync(PostgresServer server, Func<OperateApi, Task> check)
    {
        await using var api = await StartAsync(server);
        await check(api);
    }

    // The database's clock cannot be moved; it moves on by itself between statements. Well past a few milliseconds,
    // since a database in a VM (Docker Desktop) has had its wall clock stepped back by tens of them between statements.
    public override Task TickAsync() => Task.Delay(TimeSpan.FromMilliseconds(250), Ct);

    protected override async ValueTask DisposeHostAsync()
    {
        await _host.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
