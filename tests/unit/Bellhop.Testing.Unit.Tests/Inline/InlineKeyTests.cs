using Bellhop.Jobs;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Inline execution applies unique keys, concurrency keys and rate limits as the normal mode does: a duplicate runs
/// nothing, a key below its Max runs its job at once, and a rate-limited job waits for its window.
/// </summary>
public sealed class InlineKeyTests
{
    private const string _unique = "report";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnqueueOptions UniqueUnder(DuplicatePolicy policy) => new() { UniqueKey = _unique, DuplicatePolicy = policy };

    [Theory]
    [Trait("Req", "INV-134")]
    [Trait("Req", "REQ-150")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public async Task AnEnqueueWhoseUniqueKeyAScheduledJobHolds_CreatesAndRunsNothing_AndReturnsTheHoldersId(DuplicatePolicy policy)
    {
        var script = new Script();
        await using var harness = await InlineHarness.StartAsync(script);
        var due = InlineHarness.Start.AddHours(2);
        var holder = (await harness.Client.ScheduleAsync(new ScriptedJob(1), due, UniqueUnder(DuplicatePolicy.Ignore), Ct)).JobId;

        var result = await harness.Client.EnqueueAsync(new ScriptedJob(2), UniqueUnder(policy), Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        script.Runs.Should().BeEmpty();
        var job = harness.Jobs<ScriptedJob>().Should().ContainSingle().Subject;
        (job.State, job.ScheduledAt).Should().Be((JobState.Scheduled, due), "an enqueue call never moves the holder's time");
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "REQ-152")]
    public async Task AnEnqueueUnderErrorWhoseUniqueKeyAScheduledJobHolds_ThrowsDuplicateJob_AndCreatesAndRunsNothing()
    {
        var script = new Script();
        await using var harness = await InlineHarness.StartAsync(script);
        var holder = (await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromHours(2), UniqueUnder(DuplicatePolicy.Ignore), Ct)).JobId;

        var thrown = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(2), UniqueUnder(DuplicatePolicy.Error), Ct))
            .Should().ThrowAsync<DuplicateJobException>();

        (thrown.Which.ExistingJobId, thrown.Which.UniqueKey).Should().Be((holder, _unique));
        script.Runs.Should().BeEmpty();
        harness.Jobs<ScriptedJob>().Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "REQ-151")]
    public async Task AScheduleUnderReplaceScheduleWhoseUniqueKeyAScheduledJobHolds_MovesTheHoldersTime_AndRunsNothing()
    {
        var script = new Script();
        await using var harness = await InlineHarness.StartAsync(script);
        var holder = (await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromHours(2), UniqueUnder(DuplicatePolicy.Ignore), Ct)).JobId;
        var moved = InlineHarness.Start.AddHours(5);

        var result = await harness.Client.ScheduleAsync(new ScriptedJob(2), moved, UniqueUnder(DuplicatePolicy.ReplaceSchedule), Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        script.Runs.Should().BeEmpty();
        var job = harness.Jobs<ScriptedJob>().Should().ContainSingle().Subject;
        (job.State, job.ScheduledAt).Should().Be((JobState.Scheduled, moved));
    }

    [Theory]
    [Trait("Req", "INV-134")]
    [Trait("Req", "REQ-107")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    [InlineData(DuplicatePolicy.Error)]
    public async Task AJobThatHoldsAUniqueKeyWhileItRuns_IsTheDuplicateOfAnEnqueueItsHandlerMakesWithTheKey(DuplicatePolicy policy)
    {
        var script = new Script();
        EnqueueResult? answer = null;
        DuplicateJobException? refused = null;
        JobId? running = null;
        script.On(1, async (_, ctx, client, ct) =>
        {
            running = ctx.JobId;
            try
            {
                answer = await client.EnqueueAsync(new ScriptedJob(2), UniqueUnder(policy), ct);
            }
            catch (DuplicateJobException exception)
            {
                refused = exception;
            }
        });
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueAsync(new ScriptedJob(1), UniqueUnder(DuplicatePolicy.Ignore), Ct);

        if (policy == DuplicatePolicy.Error)
        {
            (answer, refused?.ExistingJobId).Should().Be((null, running));
        }
        else
        {
            (answer, refused).Should().Be((new EnqueueResult(running!, WasDuplicate: true), null));
        }

        script.Runs.Select(run => run.Key).Should().Equal(1);
        harness.Jobs<ScriptedJob>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-134")]
    public async Task OnceTheJobThatHeldAUniqueKeyHasFinished_AnEnqueueWithTheKeyCreatesAJob_AndRunsIt()
    {
        var script = new Script();
        script.Throw(2, new InvalidOperationException("the second holder failed"));
        await using var harness = await InlineHarness.StartAsync(script);
        var first = await harness.Client.EnqueueAsync(new ScriptedJob(1), UniqueUnder(DuplicatePolicy.Error), Ct);
        await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(2), UniqueUnder(DuplicatePolicy.Error), Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        var third = await harness.Client.EnqueueAsync(new ScriptedJob(3), UniqueUnder(DuplicatePolicy.Error), Ct);

        third.WasDuplicate.Should().BeFalse("a succeeded or dead-lettered job holds no key");
        third.JobId.Should().NotBe(first.JobId);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3);
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.DeadLettered, JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-100")]
    public async Task TwoThreadsEnqueueingOneUniqueKeyAtOnce_CreateOneJob_AndTheOtherCallGetsItAsADuplicate()
    {
        const int Rounds = 40;
        var script = new Script();
        var gates = new Dictionary<int, TaskCompletionSource>();
        for (var round = 0; round < Rounds; round++)
        {
            var gate = gates[round] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // The holder stays processing, so active, until both calls have answered.
            script.On(round, (_, _, _, ct) => gate.Task.WaitAsync(ct));
        }

        await using var harness = await InlineHarness.StartAsync(script);
        for (var round = 0; round < Rounds; round++)
        {
            using var barrier = new Barrier(2);
            var options = new EnqueueOptions { UniqueKey = $"u{round}" };
            var job = new ScriptedJob(round);
            var calls = Enumerable.Range(0, 2).Select(_ => Task.Run(
                async () =>
                {
                    barrier.SignalAndWait(Ct);
                    return await harness.Client.EnqueueAsync(job, options, Ct);
                },
                Ct)).ToArray();

            EnqueueResult answered;
            try
            {
                answered = await (await Task.WhenAny(calls).WaitAsync(InlineHarness.Deadline, Ct));
            }
            finally
            {
                gates[round].TrySetResult();
            }

            var results = await Task.WhenAll(calls).WaitAsync(InlineHarness.Deadline, Ct);

            answered.WasDuplicate.Should().BeTrue($"round {round}: the call that answered while the holder ran is the duplicate");
            results.Count(result => result.WasDuplicate).Should().Be(1, $"round {round}");
            results.Select(result => result.JobId).Distinct().Should().ContainSingle($"round {round}: the duplicate got the holder's id");
            script.RunsOf(round).Should().Be(1, $"round {round}");
        }

        harness.Jobs<ScriptedJob>().Should().HaveCount(Rounds).And.AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-137")]
    public async Task AJobWhoseConcurrencyKeyIsHeldByFewerThanItsMax_RunsAtOnce_InsideItsOwnEnqueueCall()
    {
        var script = new Script();
        var innerRanInItsCall = false;
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
            innerRanInItsCall = script.RunsOf(2) == 1;
        });
        await using var harness = await InlineHarness.StartAsync(script);
        await harness.Services.GetRequiredService<IThrottleManager>().SetConcurrencyKeyMaxAsync(TenantJob.Key7, 2, Ct);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        innerRanInItsCall.Should().BeTrue("one holder is below the Max of 2, so the job is not deferred");
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public async Task AJobWhoseConcurrencyKeyIsAtItsMax_IsDeferred_AndNeverRunsBesideTheHolders()
    {
        var script = new Script();
        var running = 0;
        var most = 0;
        var thirdRanInItsCall = true;
        var thirdRanInTheSecondsCall = false;

        Func<ScriptedJob, JobContext, IJobClient, CancellationToken, Task> Holding(Func<IJobClient, CancellationToken, Task> body) =>
            async (_, _, client, ct) =>
            {
                var now = Interlocked.Increment(ref running);
                most = Math.Max(most, now);
                try
                {
                    await body(client, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref running);
                }
            };

        script.On(1, Holding(async (client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
            thirdRanInTheSecondsCall = script.RunsOf(3) == 1;
        }));
        script.On(2, Holding(async (client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(3), ct: ct);
            thirdRanInItsCall = script.RunsOf(3) == 1;
        }));
        script.On(3, Holding((_, _) => Task.CompletedTask));
        await using var harness = await InlineHarness.StartAsync(script);
        await harness.Services.GetRequiredService<IThrottleManager>().SetConcurrencyKeyMaxAsync(TenantJob.Key7, 2, Ct);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        thirdRanInItsCall.Should().BeFalse("two jobs held the key, its Max, so the third was deferred");
        thirdRanInTheSecondsCall.Should().BeTrue("it ran once the second ended, before the call that ran the second returned");
        most.Should().Be(2, "no more jobs with the key ran at once than its Max");
        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3);
        harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-109")]
    public async Task AJobWhoseRateLimitIsReached_StaysEnqueued_AndItsCallReturns_AndItRunsOnceTheWindowAllows()
    {
        var script = new Script();
        var log = new RecordingLoggerFactory();
        await using var harness = await InlineHarness.StartAsync(script, log);
        await harness.Services.GetRequiredService<IThrottleManager>()
            .SetRateLimitAsync(RatedJob.RateKey, new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        await harness.Client.EnqueueAsync(new RatedJob(1), ct: Ct);

        var limited = (await harness.Client.EnqueueAsync(new RatedJob(2), ct: Ct)).JobId;

        script.Runs.Select(run => run.Key).Should().Equal([1], "the first run used the window's only start");
        (await harness.Client.GetAsync(limited, Ct))!.State.Should().Be(JobState.Enqueued);
        var logged = log.Logged(2251).Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Name, logged.Value("JobId")).Should().Be((LogLevel.Information, "InlineJobRateLimited", (object?)limited));

        await harness.RunPendingAsync(Ct);
        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(59), Ct);
        script.RunsOf(2).Should().Be(0, "the drain judges the rate as a worker does");

        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(2), Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        script.Runs[1].RanAt.Should().BeOnOrAfter(InlineHarness.Start.AddHours(1));
        (await harness.Client.GetAsync(limited, Ct))!.State.Should().Be(JobState.Succeeded);
    }
}
