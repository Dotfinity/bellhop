using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>Enqueue latency on PostgreSQL: how long IJobClient.EnqueueAsync takes to return, one call at a time.</summary>
[Collection(Measurements.Name)]
public sealed class EnqueueLatencyTests
{
    private const string Store = "PostgreSQL, UsePostgres with LISTEN/NOTIFY";

    [Fact]
    [Trait("Req", "NFR-5")]
    [Trait("Req", "TECH-123")]
    public async Task EnqueueOnPostgres_ReturnsWithin2MsAtTheMedian()
    {
        var run = BenchmarkRun.Begin();
        var ct = BenchmarkRun.Ct;
        var time = BenchmarkRun.Time;
        var sizes = run.Sizes;
        var total = sizes.EnqueueWarmUp + sizes.EnqueueSamples;

        await using var postgres = await PostgresScope.OpenAsync(run.Settings.RequirePostgres(), "enqueue", ct);
        var recorder = new ExecutionRecorder(time);
        await using var node = await BenchNode.StartAsync(
            b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);
        await node.ProbeAsync(recorder, BenchNode.ProbeWait, ct);

        var samples = new List<double>(sizes.EnqueueSamples);
        for (var i = 0; i < total; i++)
        {
            var called = time.GetTimestamp();
            await node.Client.EnqueueAsync(new BenchJob(i), ct: ct);
            var latency = time.GetElapsedTime(called);
            if (i >= sizes.EnqueueWarmUp)
            {
                samples.Add(latency.TotalMilliseconds);
            }
        }

        await recorder.WaitForExecutedAsync(0, total, sizes.OutstandingWait, ct);
        var options = node.OptionsInForce(Store);
        await node.StopAsync(ct);

        var distribution = Distribution.Of(samples);
        await run.CompleteAsync(
            new MeasureResult
            {
                MeasureId = "NFR-5-postgres-enqueue",
                Requirement = "NFR-5",
                Title = "Enqueue latency, PostgreSQL",
                Mode = run.ModeName,
                StartedAt = run.StartedAt,
                EndedAt = time.GetUtcNow(),
                Statistic = "p50 enqueue latency",
                Value = distribution.P50,
                Unit = "ms",
                Bound = Bound.Below(2, "ms"),
                Distribution = distribution,
                DistributionUnit = "ms",
                Jobs = recorder.Tally(0, total),
                WarmUp = sizes.EnqueueWarmUp,
                Samples = samples.Count,
                Options = options,
                Details = new Dictionary<string, object>(StringComparer.Ordinal),
                Machine = run.Machine,
                Server = postgres.Server(run.Settings),
            },
            ct);
    }
}
