using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The load an idle worker node puts on the PostgreSQL store, counted at the server with pg_stat_statements over a
/// window of many PollIntervals on the real clock: the poll for work is at most one statement per PollInterval, for
/// each idle node separately, at the default and at another PollInterval. Every statement the node ran is reported.
/// Each node connects as a login role of its own, since the server counts statements per role and database.
/// </summary>
public sealed class IdleLoadTests(PostgresServer server)
{
    private const int PollIntervalsInTheWindow = 8;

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
        var roles = Enumerable.Range(0, nodeCount).Select(_ => $"idle_{Guid.NewGuid():N}"[..24]).ToList();
        var hosts = new List<IHost>();
        try
        {
            foreach (var role in roles)
            {
                await db.ExecuteAsync($"CREATE ROLE {role} LOGIN SUPERUSER PASSWORD '{SecretScan.CanaryPassword}'");
                var connectionString = new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = role, Password = SecretScan.CanaryPassword }.ConnectionString;
                var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = pollInterval.ToString("c", CultureInfo.InvariantCulture) });
                builder.Services.AddBellhop(bellhop => bellhop.UsePostgres(connectionString).AddWorker().AddJob<PlainJob, PlainJobHandler>());
                var host = builder.Build();
                hosts.Add(host);
                await host.StartAsync(Ct);
            }

            foreach (var role in roles)
            {
                await Polling.UntilAsync(async () => (await StatementStatistics.OfRoleAsync(db, role)).Where(s => IsPoll(s.Query)).Sum(s => s.Calls) >= 2, $"{role} is idle and polling");
                await StatementStatistics.ResetAsync(db, role);
            }

            var window = Stopwatch.StartNew();
            await Task.Delay(pollInterval * PollIntervalsInTheWindow, Ct);
            var counts = new List<IReadOnlyList<(string Query, long Calls)>>();
            foreach (var role in roles)
            {
                counts.Add(await StatementStatistics.OfRoleAsync(db, role));
            }

            var elapsed = window.Elapsed;
            var bound = (long)(elapsed / pollInterval) + 1;
            var output = TestContext.Current.TestOutputHelper;
            for (var n = 0; n < roles.Count; n++)
            {
                var statements = counts[n];
                var polls = statements.Where(s => IsPoll(s.Query)).Sum(s => s.Calls);
                output?.WriteLine(FormattableString.Invariant(
                    $"Node {n + 1} of {roles.Count}, PollInterval {pollInterval}, window {elapsed.TotalSeconds:F1} s: {polls} poll statements (bound {bound}), {statements.Sum(s => s.Calls)} statements in all."));
                foreach (var (query, calls) in statements.OrderByDescending(s => s.Calls))
                {
                    output?.WriteLine(FormattableString.Invariant($"  {calls,4} x {OneLine(query)}"));
                }

                polls.Should().BeGreaterThan(0, $"node {n + 1} polls while idle, so the measurement counts something");
                polls.Should().BeLessThanOrEqualTo(bound, $"node {n + 1} is idle: its poll for work is at most one statement per PollInterval of {pollInterval}");
                statements.Where(s => IsClaim(s.Query)).Sum(s => s.Calls).Should().Be(0, $"node {n + 1} found no job waiting, so it never ran the claim itself");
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
                await db.ExecuteAsync($"DROP ROLE IF EXISTS {role}");
            }
        }
    }

    /// <summary>The probe an idle node's claim runs, and the claim it runs when a job may wait.</summary>
    private static bool IsPoll(string query) => IsProbe(query) || IsClaim(query);

    private static bool IsProbe(string query) =>
        query.StartsWith("SELECT EXISTS (", StringComparison.Ordinal) && query.Contains("queue = ANY(", StringComparison.Ordinal);

    private static bool IsClaim(string query) => query.Contains("admitted AS", StringComparison.Ordinal);

    private static string OneLine(string query)
    {
        var line = string.Join(' ', query.Split((char[])['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 140 ? line[..140] + "..." : line;
    }
}
