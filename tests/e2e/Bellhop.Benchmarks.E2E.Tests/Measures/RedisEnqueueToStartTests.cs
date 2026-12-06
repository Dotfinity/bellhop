using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>
/// Enqueue-to-start latency on Redis: one job at a time, each one's lag its handler's start minus the start of its
/// enqueue call.
/// </summary>
[Collection(Measurements.Name)]
public sealed class RedisEnqueueToStartTests
{
    private const string _store = "Redis, UseRedis with pub/sub wake-ups";
    private static readonly TimeSpan _startWait = TimeSpan.FromSeconds(5);
    private static readonly MeasureName _name = new("NFR-9-redis-enqueue-to-start", "NFR-9", "Enqueue-to-start latency, Redis with pub/sub wake-ups");

    // A random pause between jobs, so enqueues do not fall at one phase of anything periodic in the node.
    private const int _maxPauseMs = 20;

    [Fact]
    [Trait("Req", "NFR-9")]
    [Trait("Req", "TECH-123")]
    public async Task EnqueueOnRedis_StartsWithin20MsAtTheMedian()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_name, () => MeasureAsync(run, BenchmarkRun.Ct));
    }

    private static async Task<MeasureResult> MeasureAsync(BenchmarkRun run, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var sizes = run.Sizes;
        var total = sizes.RedisWarmUp + sizes.RedisSamples;
        await using var redis = await RedisScope.OpenAsync(run.Settings.RequireRedis(), ct);
        var server = run.UsingServer(redis.Server(run.Settings));
        var recorder = new ExecutionRecorder(time);
        await using var node = await BenchNode.StartAsync(
            b => b.UseRedis(redis.ConnectionString, o => o.KeyPrefix = redis.KeyPrefix).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);

        // The first worker on a new key prefix holds claims for one LeaseDuration while it seeds the store's generation
        // marker, so the probe may wait that long before it can run.
        await node.ProbeAsync(recorder, BenchNode.ProbeWait + node.Options.LeaseDuration, ct);

        var enqueueStarts = new long[total];
        var startWaitsExceeded = 0;
        for (var i = 0; i < total; i++)
        {
            enqueueStarts[i] = time.GetTimestamp();
            await node.Client.EnqueueAsync(new BenchJob(i), ct: ct);
            if (!await recorder.WaitForStartAsync(i, _startWait, ct))
            {
                startWaitsExceeded++;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(0, _maxPauseMs + 1)), time, ct);
        }

        await recorder.WaitForExecutedAsync(0, total, sizes.OutstandingWait, ct);
        var options = node.OptionsInForce(_store);
        await node.StopAsync(ct);

        var executions = recorder.Executions(0, total);
        var lags = Enumerable.Range(sizes.RedisWarmUp, sizes.RedisSamples)
            .Where(i => executions.ContainsKey(i))
            .Select(i => time.GetElapsedTime(enqueueStarts[i], executions[i].StartTimestamp).TotalMilliseconds)
            .ToList();
        var distribution = lags.Count > 0 ? Distribution.Of(lags) : null;

        return new MeasureResult
        {
            MeasureId = _name.MeasureId,
            Requirement = _name.Requirement,
            Title = _name.Title,
            Mode = run.ModeName,
            StartedAt = run.StartedAt,
            EndedAt = time.GetUtcNow(),
            Statistic = "p50 enqueue-to-start latency",
            Value = distribution?.P50,
            Unit = "ms",
            Bound = Bound.Below(20, "ms"),
            Distribution = distribution,
            DistributionUnit = "ms",
            Jobs = recorder.Tally(0, total),
            WarmUp = sizes.RedisWarmUp,
            Samples = lags.Count,
            Options = options,
            Details = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["pauseBetweenJobsMs"] = $"0 to {_maxPauseMs}, random",
                ["startWaitMs"] = _startWait.TotalMilliseconds,
                ["startWaitsExceeded"] = startWaitsExceeded,
            },
            Machine = run.Machine,
            Server = server,
        };
    }
}
