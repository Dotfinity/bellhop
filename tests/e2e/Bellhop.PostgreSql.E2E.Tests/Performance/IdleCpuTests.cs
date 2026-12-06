using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The CPU an idle worker node uses on PostgreSQL with the default PollInterval and no jobs: the node's process CPU time
/// over a window on the real clock, divided by the window. The node runs in a process of its own, sized as the
/// reference machine (2 vCPUs), and connects as a login role of its own, so the statements it ran are reported too.
/// </summary>
[Collection(Measurements.Name)]
public sealed class IdleCpuTests(PostgresServer server)
{
    public const string MeasureVariable = "BELLHOP_MEASURE_IDLE_CPU";

    private static readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-12")]
    public async Task AnIdleWorkerNode_UsesAtMostOnePercentOfOneCore_OverTenMinutes()
    {
        if (Environment.GetEnvironmentVariable(MeasureVariable) != "1")
        {
            Assert.Skip(
                $"The idle CPU measurement takes 10 minutes. Run it with {MeasureVariable}=1 dotnet test --project tests/e2e/Bellhop.PostgreSql.E2E.Tests -- --filter-trait \"Req=NFR-12\".");
        }

        var share = await MeasureAsync(TimeSpan.FromMinutes(10));

        share.Should().BeLessThanOrEqualTo(0.01, "an idle node uses at most 1% of one core, averaged over 10 minutes");
    }

    // A window this short is not the measure: tiered JIT recompiles the once-per-second code in the first minutes. So the
    // bound only catches an idle node that spins or polls in a loop, which uses most of a core; the opt-in test above is
    // the measure itself.
    [Fact]
    [Trait("Req", "NFR-12")]
    public async Task AnIdleWorkerNode_DoesNotSpin_OverHalfAMinute()
    {
        var share = await MeasureAsync(TimeSpan.FromSeconds(30));

        share.Should().BeLessThanOrEqualTo(0.10, "an idle node that neither spins nor polls in a loop uses a small part of one core");
    }

    /// <returns>The node's CPU time over the window, as a share of one core.</returns>
    private async Task<double> MeasureAsync(TimeSpan window)
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var role = await StatementStatistics.CreateLoginRoleAsync(db, "cpu");
        try
        {
            await using var node = await MeasuredNodeProcess.StartAsync(StatementStatistics.ConnectionStringOf(db, role));
            await Polling.UntilAsync(
                async () => (await StatementStatistics.ReadAsync(db, role)).Where(s => StatementStatistics.IsPoll(s.Query)).Sum(s => s.Calls) >= 2,
                "the node is idle and polling",
                TimeSpan.FromSeconds(60));
            var evictions = await StatementStatistics.ResetAsync(db, role);

            var cpuBefore = node.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            await Task.Delay(window, Ct);
            var cpu = node.TotalProcessorTime - cpuBefore;
            var elapsed = clock.Elapsed;
            var statements = await StatementStatistics.ReadAsync(db, role, evictions);
            var exitCode = await node.StopAsync();

            var share = cpu / elapsed;
            var polls = elapsed / _pollInterval;
            var output = TestContext.Current.TestOutputHelper;
            output?.WriteLine(FormattableString.Invariant(
                $"CPU {share * 100:F3}% of one core: {cpu.TotalMilliseconds:F0} ms in {elapsed.TotalSeconds:F1} s."));
            output?.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Statements per PollInterval of {_pollInterval.TotalSeconds:F0} s: {statements.Sum(s => s.Calls) / polls:F2} in all, " +
                $"{statements.Where(s => StatementStatistics.IsPoll(s.Query)).Sum(s => s.Calls) / polls:F2} polls for work; " +
                $"server execution time {statements.Sum(s => s.TotalMilliseconds) / elapsed.TotalSeconds:F3} ms per second."));
            foreach (var (query, calls, total) in statements.OrderByDescending(s => s.Calls))
            {
                output?.WriteLine(FormattableString.Invariant($"  {calls,5} x {total / calls,8:F3} ms  {StatementStatistics.OneLine(query)}"));
            }

            output?.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Machine: {Environment.ProcessorCount} processors seen by the test process (the node sees {MeasuredNodeProcess.ReferenceProcessorCount}), " +
                $"{RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, PostgreSQL {server.MajorVersion}."));

            exitCode.Should().Be(0, "the node stops cleanly when asked");
            return share;
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }
}
