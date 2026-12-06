using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Inline execution: an enqueue runs its job before it returns and rethrows the handler's exception, a job runs once
/// and is never retried, and a schedule call stores the job without running it.
/// </summary>
public sealed class InlineExecutionTests
{
    private static readonly DateTimeOffset _start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartInlineAsync(Script script, Action<BellhopBuilder>? configure = null) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.UseInlineExecution().AddJob<ScriptedJob, ScriptedJobHandler>();
                configure?.Invoke(bellhop);
            },
            services => services.AddSingleton(script),
            new FakeTimeProvider(_start),
            Ct);

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task Enqueue_RunsTheHandlerFromWithinTheCall_ToCompletion_BeforeItReturnsTheId_AndTheJobIsSucceeded()
    {
        var script = new Script();
        var finished = false;
        script.On(1, async (_, _, _, ct) =>
        {
            await Task.Yield();
            finished = true;
        });
        await using var harness = await StartInlineAsync(script);
        var caller = Environment.CurrentManagedThreadId;

        var result = await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct);

        finished.Should().BeTrue("the handler ran to completion before the call returned");
        var run = script.Runs.Should().ContainSingle().Subject;
        run.JobId.Should().Be(result.JobId);
        // Holds while every step before the handler completes at once, as on the in-memory store with no observer: with
        // a store that really awaits, the handler would still run in the call, on whichever thread resumed it.
        run.ThreadId.Should().Be(caller, "the handler started on the caller's thread, with no task of its own");
        (await harness.Client.GetAsync(result.JobId, Ct))!.State.Should().Be(JobState.Succeeded);
        var history = await harness.Store.GetJobHistoryAsync(result.JobId, Ct);
        history!.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task Enqueue_ThrowsTheExceptionTheHandlerThrew_AfterTheHandlerRan_AndTheJobIsWrittenFirst()
    {
        var script = new Script();
        var thrown = new InvalidOperationException("the handler failed");
        script.Throw(1, thrown);
        await using var harness = await StartInlineAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(thrown, "the caller gets the very exception the handler threw");
        script.RunsOf(1).Should().Be(1);
        harness.Jobs<ScriptedJob>().Should().ContainSingle().Which.State.Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AJobAHandlerEnqueues_RunsBeforeTheInnerEnqueueReturns_SoBothHaveRunWhenTheOuterCallReturns()
    {
        var script = new Script();
        var innerRanFirst = false;
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new ScriptedJob(2), ct: ct);
            innerRanFirst = script.RunsOf(2) == 1;
        });
        await using var harness = await StartInlineAsync(script);

        var outer = (await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct)).JobId;

        innerRanFirst.Should().BeTrue();
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        var jobs = harness.Jobs<ScriptedJob>();
        jobs.Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
        jobs.Should().ContainSingle(job => job.ParentId == outer, "the inner job is the outer one's child");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AnInnerHandlersException_ReachesTheOuterHandler_ThroughItsEnqueueCall()
    {
        var script = new Script();
        var innerFailure = new InvalidOperationException("the inner job failed");
        Exception? seenByOuter = null;
        script.Throw(2, innerFailure);
        script.On(1, async (_, _, client, ct) =>
        {
            try
            {
                await client.EnqueueAsync(new ScriptedJob(2), ct: ct);
            }
            catch (InvalidOperationException exception)
            {
                seenByOuter = exception;
                throw;
            }
        });
        await using var harness = await StartInlineAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        seenByOuter.Should().BeSameAs(innerFailure);
        caught.Which.Should().BeSameAs(innerFailure, "the outer handler rethrew it, so its own enqueue call threw it too");
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(JobState.DeadLettered, JobState.DeadLettered);
    }

    public static TheoryData<string, int> Failures => new()
    {
        { nameof(InvalidOperationException), 5 },
        { nameof(InvalidOperationException), 1 },
        { nameof(OperationCanceledException), 5 },
        { nameof(PermanentJobFailureException), 5 },
        { nameof(TimeoutException), 100 },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    [Trait("Req", "INV-131")]
    [Trait("Req", "REQ-146")]
    public async Task AThrowingHandler_RunsOnce_AndNeverAgain_EvenAfterTheClockPassesEveryBackoff(string exceptionType, int maxAttempts)
    {
        Exception thrown = exceptionType switch
        {
            nameof(OperationCanceledException) => new OperationCanceledException("cancelled by the handler"),
            nameof(PermanentJobFailureException) => new PermanentJobFailureException("never works"),
            nameof(TimeoutException) => new TimeoutException("too slow"),
            _ => new InvalidOperationException("broken"),
        };
        var script = new Script();
        script.Throw(1, thrown);
        await using var harness = await StartInlineAsync(script, bellhop => bellhop.Configure(o => o.RetryDelays = [TimeSpan.Zero]));

        var caught = await FluentActions.Awaiting(
            () => harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = maxAttempts }, Ct)).Should().ThrowAsync<Exception>();
        await harness.RunPendingAsync(Ct);
        await harness.AdvanceTimeAsync(TimeSpan.FromDays(31), Ct);

        caught.Which.Should().BeSameAs(thrown);
        script.RunsOf(1).Should().Be(1, "Inline execution never retries, whatever the job's attempts and retry delays");
        var job = harness.Jobs<ScriptedJob>().Should().ContainSingle().Subject;
        (job.State, job.Attempt).Should().Be((JobState.DeadLettered, 1));
        var expected = thrown is PermanentJobFailureException ? JobTransitionReason.PermanentFailure
            : maxAttempts == 1 ? JobTransitionReason.AttemptsExhausted
            : JobTransitionReason.InlineFailure;
        (await harness.Store.GetJobHistoryAsync(job.Id, Ct))![^1].Reason.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "INV-131")]
    public async Task ARetryPolicyThatAllowsEveryRetry_StillGetsNoRetry_UnderInlineExecution()
    {
        var script = new Script();
        script.Throw(1, new InvalidOperationException("broken"));
        var policy = new AlwaysRetry();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.UseInlineExecution().AddJob<ScriptedJob, ScriptedJobHandler>(),
            services => services.AddSingleton(script).AddSingleton<IRetryPolicy>(policy),
            ct: Ct);

        await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();
        await harness.AdvanceTimeAsync(TimeSpan.FromDays(1), Ct);

        script.RunsOf(1).Should().Be(1);
        policy.Asked.Should().Be(0, "no retry is decided, so the policy is not asked");
    }

    [Fact]
    [Trait("Req", "INV-133")]
    [Trait("Req", "REQ-121")]
    public async Task ScheduleForAFutureTime_OrAfterAPositiveDelay_ReturnsWithoutRunning_AndStoresTheJobScheduled()
    {
        var script = new Script();
        await using var harness = await StartInlineAsync(script);

        var at = (await harness.Client.ScheduleAsync(new ScriptedJob(1), _start + TimeSpan.FromHours(2), ct: Ct)).JobId;
        var after = (await harness.Client.ScheduleAsync(new ScriptedJob(2), TimeSpan.FromMinutes(30), ct: Ct)).JobId;

        script.Runs.Should().BeEmpty();
        var first = (await harness.Client.GetAsync(at, Ct))!;
        var second = (await harness.Client.GetAsync(after, Ct))!;
        (first.State, first.ScheduledAt).Should().Be((JobState.Scheduled, _start + TimeSpan.FromHours(2)));
        (second.State, second.ScheduledAt).Should().Be((JobState.Scheduled, _start + TimeSpan.FromMinutes(30)));
    }

    [Fact]
    [Trait("Req", "INV-133")]
    public async Task AScheduledJob_DoesNotRunBeforeItsTime_HoweverMuchRealTimePasses_AndRunsOnceTheFakeTimePassesIt()
    {
        var script = new Script();
        await using var harness = await StartInlineAsync(script);
        await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromMinutes(30), ct: Ct);

        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        await harness.RunPendingAsync(Ct);
        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1), Ct);
        script.Runs.Should().BeEmpty("its time has not come on the fake clock");

        await harness.AdvanceTimeAsync(TimeSpan.FromTicks(1), Ct);
        await harness.AdvanceTimeAsync(TimeSpan.FromDays(1), Ct);

        script.Runs.Should().ContainSingle().Which.RanAt.Should().Be(_start + TimeSpan.FromMinutes(30));
        harness.Jobs<ScriptedJob>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-133")]
    [Trait("Req", "REQ-146")]
    public async Task AScheduleForATimeNotInTheFuture_IsStoredEnqueued_WithoutRunning_AndRunsOnTheNextDrain()
    {
        var script = new Script();
        await using var harness = await StartInlineAsync(script);

        var past = (await harness.Client.ScheduleAsync(new ScriptedJob(1), _start - TimeSpan.FromMinutes(1), ct: Ct)).JobId;
        var now = (await harness.Client.ScheduleAsync(new ScriptedJob(2), TimeSpan.Zero, ct: Ct)).JobId;

        script.Runs.Should().BeEmpty("a schedule call never runs its job, whatever its time");
        (await harness.Client.GetAsync(past, Ct))!.State.Should().Be(JobState.Enqueued);
        (await harness.Client.GetAsync(now, Ct))!.State.Should().Be(JobState.Enqueued);

        await harness.RunPendingAsync(Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AnEnqueueIntoAPausedQueue_StoresTheJob_ButThrowsThatItCouldNotRunIt()
    {
        var script = new Script();
        await using var harness = await StartInlineAsync(script);
        var queues = harness.Services.GetRequiredService<IQueueManager>();
        await queues.PauseAsync("held", Ct);

        var thrown = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { Queue = "held" }, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("could not claim it").And.Contain("\"held\"");
        script.Runs.Should().BeEmpty();
        harness.Jobs<ScriptedJob>().Should().ContainSingle().Which.State.Should().Be(JobState.Enqueued, "the job is stored, and runs once its queue resumes");

        await queues.ResumeAsync("held", Ct);
        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ADuplicateUnderAUniqueKey_RunsNothing_AsInTheNormalMode()
    {
        var script = new Script();
        await using var harness = await StartInlineAsync(script);
        await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromHours(1), new EnqueueOptions { UniqueKey = "report" }, Ct);

        var duplicate = await harness.Client.EnqueueAsync(new ScriptedJob(2), new EnqueueOptions { UniqueKey = "report" }, Ct);

        duplicate.WasDuplicate.Should().BeTrue();
        script.Runs.Should().BeEmpty("the scheduled job holds the key, and it does not run before its time");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task TheCallersToken_IsTheHandlersToken()
    {
        var script = new Script();
        using var cancel = new CancellationTokenSource();
        script.On(1, async (_, _, _, ct) =>
        {
            await cancel.CancelAsync();
            ct.ThrowIfCancellationRequested();
        });
        await using var harness = await StartInlineAsync(script);

        await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: cancel.Token)).Should().ThrowAsync<OperationCanceledException>();

        script.RunsOf(1).Should().Be(1);
        harness.Jobs<ScriptedJob>().Should().ContainSingle().Which.State.Should().Be(JobState.DeadLettered, "its outcome is written although the caller gave up");
    }

    private sealed class AlwaysRetry : IRetryPolicy
    {
        public int Asked { get; private set; }

        public bool ShouldRetry(RetryContext context)
        {
            Asked++;
            return true;
        }
    }
}
