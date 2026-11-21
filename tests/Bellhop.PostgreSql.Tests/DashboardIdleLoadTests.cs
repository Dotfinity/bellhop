using Npgsql;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The load the dashboard puts on the PostgreSQL store while nobody views it, counted at the server with
/// pg_stat_statements over a window of many PollIntervals on the real clock, against the same host without the
/// dashboard mapped. Each host connects as a login role of its own, since the server counts statements per role.
/// </summary>
public sealed class DashboardIdleLoadTests(PostgresServer server)
{
    private const int PollIntervalsInTheWindow = 15;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "TECH-37")]
    public async Task NothingOpen_NoDashboardQuery_AStreamOpen_Queries_AndOnceItIsClosed_NoneAgain()
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var mappedRole = await CreateRoleAsync(db);
        var unmappedRole = await CreateRoleAsync(db);
        try
        {
            await using var mapped = await DashboardHost.StartAsync(As(db, mappedRole), bellhop: b => b.AddClient(), pollInterval: PollInterval);
            await using var unmapped = await DashboardHost.StartAsync(As(db, unmappedRole), mapped: false, bellhop: b => b.AddClient(), pollInterval: PollInterval);
            await StatementStatistics.ResetAsync(db, mappedRole);
            await StatementStatistics.ResetAsync(db, unmappedRole);

            // Nobody views the dashboard: the window is a measurement on the real clock, as the store's is.
            await Task.Delay(PollInterval * PollIntervalsInTheWindow, Ct);
            var idle = await DashboardQueriesAsync(db, mappedRole);
            var baseline = await DashboardQueriesAsync(db, unmappedRole);

            idle.Counts.Should().Be(0, "no dashboard page or stream is open");
            idle.Nodes.Should().Be(baseline.Nodes, "the dashboard reads no node records of its own");
            baseline.Counts.Should().Be(0);

            var stream = await mapped.OpenStreamAsync();
            await stream.NextOverviewAsync();
            await Polling.UntilAsync(async () => (await DashboardQueriesAsync(db, mappedRole)).Counts >= 3, "the open stream reads the store each PollInterval");

            await stream.DisposeAsync();
            await Polling.UntilAsync(() => Task.FromResult(mapped.InFlight == 0), "the server sees the stream closed");
            await StatementStatistics.ResetAsync(db, mappedRole);
            await Task.Delay(PollInterval * PollIntervalsInTheWindow, Ct);

            (await DashboardQueriesAsync(db, mappedRole)).Counts.Should().Be(0, "every stream is closed again");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await db.ExecuteAsync($"DROP ROLE IF EXISTS {mappedRole}");
            await db.ExecuteAsync($"DROP ROLE IF EXISTS {unmappedRole}");
        }
    }

    private static async Task<string> CreateRoleAsync(TestDatabase db)
    {
        var role = $"dash_{Guid.NewGuid():N}"[..24];
        await db.ExecuteAsync($"CREATE ROLE {role} LOGIN SUPERUSER PASSWORD '{SecretScan.CanaryPassword}'");
        return role;
    }

    private static string As(TestDatabase db, string role) =>
        new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = role, Password = SecretScan.CanaryPassword }.ConnectionString;

    /// <summary>The overview's two statements as <paramref name="role"/> ran them: the job counts, and the node records.</summary>
    private static async Task<(long Counts, long Nodes)> DashboardQueriesAsync(TestDatabase db, string role)
    {
        var statements = await StatementStatistics.OfRoleAsync(db, role);
        return (
            statements.Where(s => s.Query.Contains("WITH recent AS", StringComparison.Ordinal)).Sum(s => s.Calls),
            statements.Where(s => s.Query.StartsWith("SELECT node, names", StringComparison.Ordinal)).Sum(s => s.Calls));
    }
}
