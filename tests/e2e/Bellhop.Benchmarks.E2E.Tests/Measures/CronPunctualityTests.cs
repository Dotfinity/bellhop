using Bellhop.Benchmarks.Tests.Harness;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Benchmarks.Tests.Measures;

/// <summary>
/// Cron punctuality on PostgreSQL: a recurring job on a 1-second schedule, each whole UTC second of a window a due
/// instant, on time when its occurrence's handler started less than 1 s after it.
/// </summary>
[Collection(Measurements.Name)]
public sealed class CronPunctualityTests
{
    private const string _store = "PostgreSQL, UsePostgres with LISTEN/NOTIFY";
    private const string _recurringName = "bench-cron";
    private static readonly MeasureName _name = new("NFR-8-postgres-cron", "NFR-8", "Punctuality of a 1-second cron schedule, PostgreSQL");
    private static readonly TimeSpan _onTimeBound = TimeSpan.FromSeconds(1);

    // The node keeps running this long past the window, so the window's last occurrences can start.
    private static readonly TimeSpan _pastTheWindow = TimeSpan.FromSeconds(3);

    [Fact]
    [Trait("Req", "NFR-8")]
    [Trait("Req", "TECH-123")]
    public async Task OneSecondCronOnPostgres_StartsAtLeast99PercentOfOccurrencesWithin1S()
    {
        var run = BenchmarkRun.Begin();
        await run.RunAsync(_name, () => MeasureAsync(run, BenchmarkRun.Ct));
    }

    private static async Task<MeasureResult> MeasureAsync(BenchmarkRun run, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var sizes = run.Sizes;
        await using var postgres = await PostgresScope.OpenAsync(run.Settings.RequirePostgres(), "cron", ct);
        var server = run.UsingServer(postgres.Server(run.Settings));
        var recorder = new ExecutionRecorder(time);
        var ticks = new CronTickRecorder(time);
        await using var node = await BenchNode.StartAsync(
            b => b.UsePostgres(postgres.ConnectionString, o => o.Schema = postgres.Schema)
                .AddWorker()
                .AddJob<BenchJob, BenchJobHandler>()
                .AddJob<CronTick, CronTickHandler>()
                .AddRecurring<CronTick>(_recurringName, "* * * * * *"),
            recorder,
            ticks,
            ct);
        await node.ProbeAsync(recorder, BenchNode.ProbeWait, ct);

        await Task.Delay(sizes.CronWarmUp, time, ct);
        var windowStart = time.GetUtcNow();
        var windowEnd = windowStart + sizes.CronWindow;
        await Task.Delay(sizes.CronWindow + _pastTheWindow, time, ct);

        var store = node.Services.GetRequiredService<IJobStore>();
        var occurrences = (await store.GetOccurrencesAsync(_recurringName, int.MaxValue, ct)).Select(run => run.Occurrence).ToList();
        var windowJobs = occurrences
            .Where(o => o.JobId is not null && o.ScheduledFor >= windowStart && o.ScheduledFor < windowEnd)
            .Select(o => o.JobId!)
            .Distinct()
            .ToList();
        await WaitForStartsAsync(ticks, windowJobs, sizes.OutstandingWait, ct);
        var options = node.OptionsInForce(_store);
        var storeClock = await node.StoreClockOffsetAsync(ct);
        await node.StopAsync(ct);

        var accounting = CronAccounting.Account(windowStart, windowEnd, occurrences, ticks.Starts(), _onTimeBound);
        var distribution = accounting.LagsMilliseconds.Count > 0 ? Distribution.Of(accounting.LagsMilliseconds) : null;
        var noValueReason = storeClock.Disagreement;

        return new MeasureResult
        {
            MeasureId = _name.MeasureId,
            Requirement = _name.Requirement,
            Title = _name.Title,
            Mode = run.ModeName,
            StartedAt = run.StartedAt,
            EndedAt = time.GetUtcNow(),
            Statistic = "occurrences started less than 1 s after their due instant",
            Value = accounting.Due > 0 && noValueReason is null ? accounting.OnTimePercent : null,
            NoValueReason = noValueReason,
            Unit = "%",
            Bound = Bound.NotBelow(99, "%"),
            Distribution = distribution,
            DistributionUnit = "ms after the due instant",
            Jobs = new JobTally(accounting.Enqueued, accounting.Executed, ticks.DuplicatesAmong(windowJobs)),
            WarmUp = 0,
            Samples = accounting.Due,
            Options = options,
            Details = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["schedule"] = "* * * * * *",
                ["warmUpMs"] = sizes.CronWarmUp.TotalMilliseconds,
                ["windowMs"] = sizes.CronWindow.TotalMilliseconds,
                ["windowStart"] = windowStart,
                ["due"] = accounting.Due,
                ["onTime"] = accounting.OnTime,
                ["late"] = accounting.Late,
                ["missing"] = accounting.Missing,
                ["notRun"] = accounting.NotRun,
                ["storeClockAheadMs"] = storeClock.Offset.TotalMilliseconds,
                ["storeClockRoundTripMs"] = storeClock.RoundTrip.TotalMilliseconds,
            },
            Machine = run.Machine,
            Server = server,
        };
    }

    private static async Task WaitForStartsAsync(CronTickRecorder ticks, IReadOnlyList<JobId> jobs, TimeSpan timeout, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var waitStarted = time.GetTimestamp();
        while (time.GetElapsedTime(waitStarted) < timeout)
        {
            var starts = ticks.Starts();
            if (jobs.All(starts.ContainsKey))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), time, ct);
        }
    }
}
