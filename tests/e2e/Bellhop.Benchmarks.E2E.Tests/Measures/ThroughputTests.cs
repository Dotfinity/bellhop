using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>
/// Throughput on PostgreSQL: a queue filled with no-op jobs beforehand, drained by one node with the default options,
/// counted by handler completions over the steady part of the run.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ThroughputTests
{
    private const string _store = "PostgreSQL, UsePostgres with LISTEN/NOTIFY";
    private static readonly MeasureName _name = new("NFR-7-postgres-throughput", "NFR-7", "Throughput of no-op jobs, PostgreSQL");
    private const int _fillChunk = 1_000;

    // How long the drain may take: a run slower than this ends incomplete rather than holding the machine for hours.
    private const double _slowestRateWaitedFor = 100;

    [Fact]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-123")]
    public async Task NoOpJobsOnPostgres_RunAtLeast1000PerSecond()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_name, () => MeasureAsync(run, BenchmarkRun.Ct));
    }

    private static async Task<MeasureResult> MeasureAsync(BenchmarkRun run, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var count = run.Sizes.ThroughputJobs;
        await using var postgres = await PostgresScope.OpenAsync(run.Settings.RequirePostgres(), "throughput", ct);
        var server = run.UsingServer(postgres.Server(run.Settings));
        var recorder = new ExecutionRecorder(time);

        // A node without the worker fills the queue, the probe first, so the measured node starts with all of it waiting
        // and its first job proves it runs.
        var fillStarted = time.GetTimestamp();
        await using (var filler = await BenchNode.StartAsync(
            b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema).AddClient().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct))
        {
            await filler.Client.EnqueueAsync(new BenchJob(BenchJob.ProbeSequence), ct: ct);
            for (var first = 0; first < count; first += _fillChunk)
            {
                var size = Math.Min(_fillChunk, count - first);
                await filler.Client.EnqueueManyAsync(Enumerable.Range(first, size).Select(i => new BenchJob(i)), ct: ct);
            }

            await filler.StopAsync(ct);
        }

        var fill = time.GetElapsedTime(fillStarted);

        var runStarted = time.GetTimestamp();
        await using var node = await BenchNode.StartAsync(
            b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);
        await BenchNode.WaitForProbeAsync(recorder, BenchNode.ProbeWait, ct);
        await recorder.WaitForExecutedAsync(0, count, TimeSpan.FromSeconds(count / _slowestRateWaitedFor) + run.Sizes.OutstandingWait, ct);
        var options = node.OptionsInForce(_store);
        await node.StopAsync(ct);

        var ends = recorder.Executions(0, count).Values
            .Where(e => e.EndTimestamp is not null)
            .Select(e => time.GetElapsedTime(runStarted, e.EndTimestamp!.Value))
            .ToList();
        var steady = SteadyRate.TryOf(ends, out var noRate);

        return new MeasureResult
        {
            MeasureId = _name.MeasureId,
            Requirement = _name.Requirement,
            Title = _name.Title,
            Mode = run.ModeName,
            StartedAt = run.StartedAt,
            EndedAt = time.GetUtcNow(),
            Statistic = "steady completion rate",
            Value = steady?.JobsPerSecond,
            NoValueReason = noRate,
            Unit = "jobs/s",
            Bound = Bound.NotBelow(1_000, "jobs/s"),
            Distribution = null,
            DistributionUnit = null,
            Jobs = recorder.Tally(0, count),
            WarmUp = 0,
            Samples = ends.Count,
            Options = options,
            Details = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["jobs"] = count,
                ["fillMs"] = fill.TotalMilliseconds,
                ["steadyWindowMs"] = steady?.Window.TotalMilliseconds ?? 0,
                ["steadyCount"] = steady?.Count ?? 0,
                ["nodeStartToFirstEndMs"] = ends.Count > 0 ? ends.Min().TotalMilliseconds : 0,
                ["nodeStartToLastEndMs"] = ends.Count > 0 ? ends.Max().TotalMilliseconds : 0,
                ["processorCount"] = Environment.ProcessorCount,
            },
            Machine = run.Machine,
            Server = server,
        };
    }
}
