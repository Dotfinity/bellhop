namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>How many samples and how long each measure runs in a mode.</summary>
public sealed record MeasureSizes
{
    public required int EnqueueWarmUp { get; init; }

    public required int EnqueueSamples { get; init; }

    /// <summary>The jobs each schedule-to-start variant schedules, warm-up included.</summary>
    public required int ScheduleJobs { get; init; }

    public required int ScheduleWarmUp { get; init; }

    /// <summary>
    /// The time between due instants: not a divisor of a second, so the instants fall at every phase of the node's
    /// one-second poll rather than at a few.
    /// </summary>
    public required TimeSpan ScheduleSpacing { get; init; }

    public required int ThroughputJobs { get; init; }

    public required TimeSpan CronWarmUp { get; init; }

    public required TimeSpan CronWindow { get; init; }

    public required int RedisWarmUp { get; init; }

    public required int RedisSamples { get; init; }

    /// <summary>How long a measure waits, after its sampling, for the executions still outstanding.</summary>
    public required TimeSpan OutstandingWait { get; init; }

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is neither short nor full.</exception>
    public static MeasureSizes For(BenchmarkMode mode) => mode switch
    {
        BenchmarkMode.Short => new MeasureSizes
        {
            EnqueueWarmUp = 50,
            EnqueueSamples = 200,
            ScheduleJobs = 15,
            ScheduleWarmUp = 3,
            ScheduleSpacing = TimeSpan.FromMilliseconds(137),
            ThroughputJobs = 2_000,
            CronWarmUp = TimeSpan.FromSeconds(3),
            CronWindow = TimeSpan.FromSeconds(5),
            RedisWarmUp = 10,
            RedisSamples = 50,
            OutstandingWait = TimeSpan.FromSeconds(20),
        },
        BenchmarkMode.Full => new MeasureSizes
        {
            EnqueueWarmUp = 500,
            EnqueueSamples = 10_000,
            ScheduleJobs = 420,
            ScheduleWarmUp = 20,
            ScheduleSpacing = TimeSpan.FromMilliseconds(137),
            ThroughputJobs = 60_000,
            CronWarmUp = TimeSpan.FromSeconds(10),
            CronWindow = TimeSpan.FromSeconds(600),
            RedisWarmUp = 100,
            RedisSamples = 2_000,
            OutstandingWait = TimeSpan.FromSeconds(60),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only the short and full modes have sizes."),
    };
}
