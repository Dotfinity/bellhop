using Bellhop.Benchmarks.Tests.Harness;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>
/// Schedule-to-start lag: jobs scheduled for known instants, each one's lag its handler's start minus its due instant,
/// with PostgreSQL's LISTEN/NOTIFY, without notifications, and with Redis pub/sub.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ScheduleToStartTests
{
    // Each job is scheduled this long before it is due, from a loop that keeps pace with the due instants, so few jobs
    // are stored at once and every one is stored as scheduled rather than enqueued.
    private static readonly TimeSpan _scheduleAhead = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan _firstDueAfter = TimeSpan.FromSeconds(2);

    private static readonly Variant _withNotify = new(
        new MeasureName("NFR-6-postgres-notify", "NFR-6", "Schedule-to-start lag, PostgreSQL with LISTEN/NOTIFY"),
        "PostgreSQL, UsePostgres with LISTEN/NOTIFY",
        "LISTEN/NOTIFY");

    private static readonly Variant _withPolling = new(
        new MeasureName("NFR-6-postgres-poll", "NFR-6", "Schedule-to-start lag, PostgreSQL without notifications"),
        "PostgreSQL through UseStore, its wait for work never ending and PushNotifications not reported",
        "none");

    private static readonly Variant _withPubSub = new(
        new MeasureName("NFR-6-redis-pubsub", "NFR-6", "Schedule-to-start lag, Redis with pub/sub wake-ups"),
        "Redis, UseRedis with pub/sub wake-ups",
        "Redis pub/sub");

    [Fact]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-123")]
    public async Task DueJobOnPostgresWithNotifications_StartsWithin100MsAtTheMedian()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_withNotify.Name, () => PostgresWithNotificationsAsync(run, BenchmarkRun.Ct));
    }

    [Fact]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-123")]
    public async Task DueJobOnPostgresWithoutNotifications_StartsWithinPollIntervalAtTheMedian()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_withPolling.Name, () => PostgresWithoutNotificationsAsync(run, BenchmarkRun.Ct));
    }

    [Fact]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-123")]
    public async Task DueJobOnRedisWithPubSub_StartsWithin100MsAtTheMedian()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_withPubSub.Name, () => RedisWithPubSubAsync(run, BenchmarkRun.Ct));
    }

    private static async Task<MeasureResult> PostgresWithNotificationsAsync(BenchmarkRun run, CancellationToken ct)
    {
        await using var postgres = await PostgresScope.OpenAsync(run.Settings.RequirePostgres(), "lagnotify", ct);
        var server = run.UsingServer(postgres.Server(run.Settings));
        var recorder = new ExecutionRecorder(BenchmarkRun.Time);
        await using var node = await BenchNode.StartAsync(
            b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);
        await node.ProbeAsync(recorder, BenchNode.ProbeWait, ct);

        return await MeasureAsync(run, node, recorder, _withNotify, Bound.Below(100, "ms"), server, ct);
    }

    private static async Task<MeasureResult> PostgresWithoutNotificationsAsync(BenchmarkRun run, CancellationToken ct)
    {
        await using var postgres = await PostgresScope.OpenAsync(run.Settings.RequirePostgres(), "lagpoll", ct);
        var server = run.UsingServer(postgres.Server(run.Settings));

        // The store comes from the public API on services of its own, which own and dispose it after the node stopped.
        var storeServices = new ServiceCollection();
        storeServices.AddLogging(BenchNode.ConfigureLogging);
        storeServices.AddBellhop(b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema));
        await using var storeProvider = storeServices.BuildServiceProvider();
        var store = NotificationlessStore.Wrap(storeProvider.GetRequiredService<IJobStore>());

        var recorder = new ExecutionRecorder(BenchmarkRun.Time);
        await using var node = await BenchNode.StartAsync(
            b => b.UseStore(store).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);
        await node.ProbeAsync(recorder, BenchNode.ProbeWait, ct);

        return await MeasureAsync(run, node, recorder, _withPolling, Bound.Below(node.Options.PollInterval.TotalMilliseconds, "ms"), server, ct);
    }

    private static async Task<MeasureResult> RedisWithPubSubAsync(BenchmarkRun run, CancellationToken ct)
    {
        await using var redis = await RedisScope.OpenAsync(run.Settings.RequireRedis(), ct);
        var server = run.UsingServer(redis.Server(run.Settings));
        var recorder = new ExecutionRecorder(BenchmarkRun.Time);
        await using var node = await BenchNode.StartAsync(
            b => b.UseRedis(redis.ConnectionString, o => o.KeyPrefix = redis.KeyPrefix).AddWorker().AddJob<BenchJob, BenchJobHandler>(),
            recorder,
            cronRecorder: null,
            ct);

        // The first worker on a new key prefix holds claims for one LeaseDuration while it seeds the store's generation
        // marker, so the probe may wait that long before it can run.
        await node.ProbeAsync(recorder, BenchNode.ProbeWait + node.Options.LeaseDuration, ct);

        return await MeasureAsync(run, node, recorder, _withPubSub, Bound.Below(100, "ms"), server, ct);
    }

    private static async Task<MeasureResult> MeasureAsync(
        BenchmarkRun run, BenchNode node, ExecutionRecorder recorder, Variant variant, Bound bound, ServerInfo server, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var sizes = run.Sizes;
        var count = sizes.ScheduleJobs;
        var start = time.GetUtcNow();
        var due = Enumerable.Range(0, count).Select(i => start + _firstDueAfter + (i * sizes.ScheduleSpacing)).ToArray();

        var leads = await ScheduleAllAsync(node.Client, due, ct);
        await recorder.WaitForExecutedAsync(0, count, Until(due[^1]) + sizes.OutstandingWait, ct);
        var options = node.OptionsInForce(variant.Store);
        var storeClock = await node.StoreClockOffsetAsync(ct);
        await node.StopAsync(ct);

        var executions = recorder.Executions(0, count);
        var lags = Enumerable.Range(sizes.ScheduleWarmUp, count - sizes.ScheduleWarmUp)
            .Where(i => executions.ContainsKey(i))
            .Select(i => (executions[i].StartedAt - due[i]).TotalMilliseconds)
            .ToList();
        var distribution = lags.Count > 0 ? Distribution.Of(lags) : null;
        var minimumLead = ScheduleLeads.MinimumMeasured(leads, sizes.ScheduleWarmUp);
        var noValueReason = Reasons(storeClock.Disagreement, ScheduleLeads.LateScheduling(leads, sizes.ScheduleWarmUp));

        return new MeasureResult
        {
            MeasureId = variant.Name.MeasureId,
            Requirement = variant.Name.Requirement,
            Title = variant.Name.Title,
            Mode = run.ModeName,
            StartedAt = run.StartedAt,
            EndedAt = time.GetUtcNow(),
            Statistic = "p50 schedule-to-start lag",
            Value = noValueReason is null ? distribution?.P50 : null,
            NoValueReason = noValueReason,
            Unit = "ms",
            Bound = bound,
            Distribution = distribution,
            DistributionUnit = "ms",
            Jobs = recorder.Tally(0, count),
            WarmUp = sizes.ScheduleWarmUp,
            Samples = lags.Count,
            Options = options,
            Details = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["notifications"] = variant.Notifications,
                ["dueSpacingMs"] = sizes.ScheduleSpacing.TotalMilliseconds,
                ["scheduledAheadMs"] = _scheduleAhead.TotalMilliseconds,
                ["minimumScheduleLeadMs"] = minimumLead is { } lead ? lead.TotalMilliseconds : "none",
                ["storeClockAheadMs"] = storeClock.Offset.TotalMilliseconds,
                ["storeClockRoundTripMs"] = storeClock.RoundTrip.TotalMilliseconds,
            },
            Machine = run.Machine,
            Server = server,
        };
    }

    /// <summary>
    /// Schedules job i for <paramref name="due"/>[i], each <see cref="_scheduleAhead"/> before it is due; returns each
    /// job's time left between its schedule call's return and its due instant.
    /// </summary>
    private static async Task<TimeSpan[]> ScheduleAllAsync(IJobClient client, DateTimeOffset[] due, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var leads = new TimeSpan[due.Length];
        for (var i = 0; i < due.Length; i++)
        {
            await Task.Delay(Until(due[i] - _scheduleAhead), time, ct);
            await client.ScheduleAsync(new BenchJob(i), due[i], ct: ct);
            leads[i] = due[i] - time.GetUtcNow();
        }

        return leads;
    }

    private static string? Reasons(params string?[] reasons)
    {
        var given = reasons.OfType<string>().ToList();
        return given.Count == 0 ? null : string.Join("; ", given);
    }

    private static TimeSpan Until(DateTimeOffset instant)
    {
        var left = instant - BenchmarkRun.Time.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private sealed record Variant(MeasureName Name, string Store, string Notifications);
}
