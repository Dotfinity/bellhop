using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The load an idle worker node puts on the PostgreSQL store, counted at the server with pg_stat_statements over a
/// window of many PollIntervals on the real clock: the poll for work is at most one statement per PollInterval, for
/// each idle node separately, at the default and at another PollInterval. Every statement the node ran is reported.
/// Each node connects as a login role of its own, since the server counts statements per role and database.
/// </summary>
public sealed class IdleLoadTests(PostgresServer server)
{
    private const int _pollIntervalsInTheWindow = 8;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "NFR-10")]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public async Task AnIdleWorkerNode_PollsTheStoreAtMostOncePerPollInterval(int nodeCount, int pollSeconds)
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var pollInterval = TimeSpan.FromSeconds(pollSeconds);
        var roles = new List<string>();
        var hosts = new List<IHost>();
        var evictions = new List<long>();
        try
        {
            for (var n = 0; n < nodeCount; n++)
            {
                var role = await StatementStatistics.CreateLoginRoleAsync(db, "idle");
                roles.Add(role);
                var connectionString = StatementStatistics.ConnectionStringOf(db, role);
                var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = pollInterval.ToString("c", CultureInfo.InvariantCulture) });
                builder.Services.AddBellhop(bellhop => bellhop.UsePostgres(connectionString).AddWorker().AddJob<PlainJob, PlainJobHandler>());
                var host = builder.Build();
                hosts.Add(host);
                await host.StartAsync(Ct);
            }

            foreach (var role in roles)
            {
                await Polling.UntilAsync(
                    async () => (await StatementStatistics.ReadAsync(db, role)).Where(s => StatementStatistics.IsPoll(s.Query)).Sum(s => s.Calls) >= 2,
                    $"{role} is idle and polling");
                evictions.Add(await StatementStatistics.ResetAsync(db, role));
            }

            var window = Stopwatch.StartNew();
            await Task.Delay(pollInterval * _pollIntervalsInTheWindow, Ct);
            var counts = new List<IReadOnlyList<(string Query, long Calls, double TotalMilliseconds)>>();
            for (var n = 0; n < roles.Count; n++)
            {
                counts.Add(await StatementStatistics.ReadAsync(db, roles[n], evictions[n]));
            }

            var elapsed = window.Elapsed;
            var bound = (long)(elapsed / pollInterval) + 1;
            var output = TestContext.Current.TestOutputHelper;
            for (var n = 0; n < roles.Count; n++)
            {
                var statements = counts[n];
                var polls = statements.Where(s => StatementStatistics.IsPoll(s.Query)).Sum(s => s.Calls);
                output?.WriteLine(FormattableString.Invariant(
                    $"Node {n + 1} of {roles.Count}, PollInterval {pollInterval}, window {elapsed.TotalSeconds:F1} s: {polls} poll statements (bound {bound}), {statements.Sum(s => s.Calls)} statements in all."));
                foreach (var (query, calls, _) in statements.OrderByDescending(s => s.Calls))
                {
                    output?.WriteLine(FormattableString.Invariant($"  {calls,4} x {StatementStatistics.OneLine(query)}"));
                }

                polls.Should().BeGreaterThan(0, $"node {n + 1} polls while idle, so the measurement counts something");
                polls.Should().BeLessThanOrEqualTo(bound, $"node {n + 1} is idle: its poll for work is at most one statement per PollInterval of {pollInterval}");
                statements.Where(s => StatementStatistics.IsClaim(s.Query)).Sum(s => s.Calls).Should().Be(0, $"node {n + 1} found no job waiting, so it never ran the claim itself");
            }
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.StopAsync(CancellationToken.None);
                host.Dispose();
            }

            foreach (var role in roles)
            {
                await StatementStatistics.DropRoleAsync(db, role);
            }
        }
    }
}
