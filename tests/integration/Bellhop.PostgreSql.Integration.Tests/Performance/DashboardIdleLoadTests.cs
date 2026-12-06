using Npgsql;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The load the dashboard puts on the PostgreSQL store while nobody views it, counted at the server with
/// pg_stat_statements over a window of many PollIntervals on the real clock, against the same host without the
/// dashboard mapped. Each host connects as a login role of its own, since the server counts statements per role.
/// </summary>
public sealed class DashboardIdleLoadTests(PostgresServer server)
{
    private const int _pollIntervalsInTheWindow = 15;

    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(200);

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

        var mappedRole = await StatementStatistics.CreateLoginRoleAsync(db, "dash");
        var unmappedRole = await StatementStatistics.CreateLoginRoleAsync(db, "dash");
        try
        {
            await using var mapped = await DashboardHost.StartAsync(StatementStatistics.ConnectionStringOf(db, mappedRole), bellhop: b => b.AddClient(), pollInterval: _pollInterval);
            await using var unmapped = await DashboardHost.StartAsync(StatementStatistics.ConnectionStringOf(db, unmappedRole), mapped: false, bellhop: b => b.AddClient(), pollInterval: _pollInterval);
            await StatementStatistics.ResetAsync(db, mappedRole);
            var evictions = await StatementStatistics.ResetAsync(db, unmappedRole);

            // Nobody views the dashboard: the window is a measurement on the real clock, as the store's is.
            await Task.Delay(_pollInterval * _pollIntervalsInTheWindow, Ct);
            var idle = await DashboardQueriesAsync(db, mappedRole, evictions);
            var baseline = await DashboardQueriesAsync(db, unmappedRole, evictions);

            idle.Counts.Should().Be(0, "no dashboard page or stream is open");
            idle.Nodes.Should().Be(baseline.Nodes, "the dashboard reads no node records of its own");
            baseline.Counts.Should().Be(0);
            (idle.Jobs, baseline.Jobs).Should().Be((0, 0), "no jobs list or job detail is requested");

            var stream = await mapped.OpenStreamAsync();
            await stream.NextOverviewAsync();
            await Polling.UntilAsync(async () => (await DashboardQueriesAsync(db, mappedRole, evictions)).Counts >= 3, "the open stream reads the store each PollInterval");

            await stream.DisposeAsync();
            await Polling.UntilAsync(() => Task.FromResult(mapped.InFlight == 0), "the server sees the stream closed");
            await StatementStatistics.ResetAsync(db, mappedRole);
            await Task.Delay(_pollInterval * _pollIntervalsInTheWindow, Ct);

            (await DashboardQueriesAsync(db, mappedRole, evictions)).Counts.Should().Be(0, "every stream is closed again");

            // The jobs list reads the store for its request, and nothing reads it after.
            (await mapped.Client.GetAsync(DashboardHost.Path + "/api/jobs", Ct)).EnsureSuccessStatusCode();
            await Polling.UntilAsync(async () => (await DashboardQueriesAsync(db, mappedRole, evictions)).Jobs == 1, "the list's statement is counted");
            await Task.Delay(_pollInterval * _pollIntervalsInTheWindow, Ct);

            (await DashboardQueriesAsync(db, mappedRole, evictions)).Should().Be((0, 0, 1), "nothing reads the store after the request");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await StatementStatistics.DropRoleAsync(db, mappedRole);
            await StatementStatistics.DropRoleAsync(db, unmappedRole);
        }
    }

    /// <summary>
    /// The dashboard's statements as <paramref name="role"/> ran them: the overview's job counts and node records, and the
    /// jobs list's read, which the job detail's children read too.
    /// </summary>
    private static async Task<(long Counts, long Nodes, long Jobs)> DashboardQueriesAsync(TestDatabase db, string role, long evictionsAtReset)
    {
        var statements = await StatementStatistics.ReadAsync(db, role, evictionsAtReset);
        return (
            statements.Where(s => s.Query.Contains("recent.failed_attempts", StringComparison.Ordinal)).Sum(s => s.Calls),
            statements.Where(s => s.Query.StartsWith("SELECT node, names", StringComparison.Ordinal)).Sum(s => s.Calls),
            statements.Where(s => s.Query.Contains("ORDER BY j.id DESC", StringComparison.Ordinal)).Sum(s => s.Calls));
    }
}
