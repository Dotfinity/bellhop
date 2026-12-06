using Bellhop.Jobs;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing.Tests;

/// <summary>
/// The harness on a FakeTimeProvider: every time Bellhop reads is the fake's, so moving it, through the harness or
/// directly, is what makes scheduled jobs, retries and recurring runs due.
/// </summary>
public sealed class FakeTimeTests
{
    private static readonly DateTimeOffset _start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync(Script script, FakeTimeProvider? time = null, Action<BellhopBuilder>? configure = null) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<ScriptedJob, ScriptedJobHandler>();
                configure?.Invoke(bellhop);
            },
            services => services.AddSingleton(script),
            time,
            Ct);

    [Fact]
    [Trait("Req", "TECH-103")]
    public async Task TheHarness_UsesTheTestsFakeTimeProvider_ForEveryTimeItStores()
    {
        var time = new FakeTimeProvider(_start);
        await using var harness = await StartAsync(new Script(), time);

        var id = (await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromMinutes(5), ct: Ct)).JobId;

        harness.Time.Should().BeSameAs(time);
        var job = (await harness.Client.GetAsync(id, Ct))!;
        (job.CreatedAt, job.ScheduledAt).Should().Be((_start, _start + TimeSpan.FromMinutes(5)));
        (await harness.Store.GetUtcNowAsync(Ct)).Should().Be(_start, "the store's clock is the fake");
    }

    [Fact]
    [Trait("Req", "TECH-103")]
    public async Task AdvancingTheFakeTimeProviderItself_MakesAJobDueOnlyAtTheNewTime_DueForTheNextDrain()
    {
        var script = new Script();
        var time = new FakeTimeProvider(_start);
        await using var harness = await StartAsync(script, time);
        await harness.Client.ScheduleAsync(new ScriptedJob(1), _start + TimeSpan.FromMinutes(10), ct: Ct);

        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(0, "a tick before its time it is not due");

        time.Advance(TimeSpan.FromTicks(1));
        await harness.RunPendingAsync(Ct);
        script.Runs.Should().ContainSingle().Which.ScheduledAt.Should().Be(_start + TimeSpan.FromMinutes(10));
    }

    [Fact]
    [Trait("Req", "TECH-103")]
    public async Task Retries_AreJudgedAgainstTheFakeTime()
    {
        var script = new Script();
        var time = new FakeTimeProvider(_start);
        await using var harness = await StartAsync(script, time, bellhop => bellhop.Configure(o => o.RetryDelays = [TimeSpan.FromMinutes(1)]));
        script.Throw(1, new InvalidOperationException("try again"));
        var id = (await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);
        (await harness.Client.GetAsync(id, Ct))!.RetryAt.Should().Be(_start + TimeSpan.FromMinutes(1));

        time.Advance(TimeSpan.FromSeconds(59));
        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(1));
        await harness.RunPendingAsync(Ct);
        script.Runs.Select(run => run.Attempt).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "TECH-103")]
    public async Task ARecurringJobsNextRun_IsJudgedAgainstTheFakeTime_AndAdvancingTheHarnessRunsEachInstantOnTime()
    {
        var script = new Script();
        var time = new FakeTimeProvider(_start);
        await using var harness = await StartAsync(script, time, bellhop => bellhop.AddRecurring("hourly-report", Cron.Hourly(), new ScriptedJob(1)));
        var manager = harness.Services.GetRequiredService<IRecurringJobManager>();
        (await manager.ListAsync(Ct)).Should().ContainSingle().Which.NextRunAt.Should().Be(_start + TimeSpan.FromHours(1), "the harness stores code-defined recurring jobs when it starts");

        time.Advance(TimeSpan.FromMinutes(59));
        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(0);

        time.Advance(TimeSpan.FromMinutes(1));
        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(1, "its next run became due at the new time");

        await harness.AdvanceTimeAsync(TimeSpan.FromHours(3), Ct);

        script.Runs.Select(run => run.RanAt).Should().Equal(
            [_start.AddHours(1), _start.AddHours(2), _start.AddHours(3), _start.AddHours(4)],
            "the harness stops the clock at each instant, so none is missed");
        (await manager.ListAsync(Ct)).Should().ContainSingle().Which.NextRunAt.Should().Be(_start + TimeSpan.FromHours(5));
    }
}
