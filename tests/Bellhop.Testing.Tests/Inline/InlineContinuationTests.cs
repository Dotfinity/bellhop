using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Inline execution with continuations, chains and batches: what a job's outcome releases runs in the same call, depth
/// first and without deepening the stack, and the call throws the first exception once its other work is done.
/// </summary>
public sealed class InlineContinuationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync(Script script, RecordingLoggerFactory? log = null) =>
        InlineHarness.StartAsync(script, log);

    private static async Task<JobInfo> JobAsync(BellhopTestHarness harness, JobId id) => (await harness.Client.GetAsync(id, Ct))!;

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task AChain_RunsEveryStepInOrder_OnTheCallersThread_BeforeChainAsyncReturns()
    {
        var script = new Script();
        await using var harness = await StartAsync(script);
        var caller = Environment.CurrentManagedThreadId;

        var steps = await harness.Client.ChainAsync(
            [new ChainStep(new ScriptedJob(1)), new ChainStep(new ScriptedJob(2)), new ChainStep(new ScriptedJob(3))], Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3);
        script.Runs.Select(run => run.JobId).Should().Equal(steps.Select(step => step.JobId));
        script.Runs.Should().AllSatisfy(run => run.ThreadId.Should().Be(caller, "every step ran in the caller's own call"));
        harness.Jobs<ScriptedJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-174")]
    public async Task AJobThatContinuesItself_ItsOnSuccessContinuationRunsBeforeTheOuterEnqueueReturns_AndItsOnFailureOneIsCancelled()
    {
        var script = new Script();
        JobState? successStoredAs = null;
        script.On(1, async (_, ctx, client, ct) =>
        {
            var success = await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnSuccess, ct: ct);
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(3), ContinuationCondition.OnFailure, ct: ct);
            successStoredAs = (await client.GetAsync(success.JobId, ct))!.State;
        });
        await using var harness = await StartAsync(script);

        await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct);

        successStoredAs.Should().Be(JobState.Awaiting, "the parent was still running when the continuation was added");
        script.Runs.Select(run => run.Key).Should().Equal([1, 2], "the success released the OnSuccess continuation, and only it");
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.Succeeded, JobState.Cancelled);
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-146")]
    public async Task WhenTheFirstStepOfAChainThrows_TheLaterStepsDoNotRun_AndTheCallerGetsTheStepsException()
    {
        var script = new Script();
        var thrown = new InvalidOperationException("the first step failed");
        script.Throw(1, thrown);
        await using var harness = await StartAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.ChainAsync(
                [new ChainStep(new ScriptedJob(1)), new ChainStep(new ScriptedJob(2)), new ChainStep(new ScriptedJob(3))], Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(thrown);
        script.Runs.Select(run => run.Key).Should().Equal(1);
        harness.Jobs<ScriptedJob>().Select(job => job.State)
            .Should().Equal([JobState.DeadLettered, JobState.Awaiting, JobState.Awaiting], "a dead-lettered step leaves the rest of the chain awaiting");
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-131")]
    public async Task AThrowingJob_IsDeadLettered_SoItsOnFailureAndOnCompletionContinuationsRun_BeforeItsExceptionReachesTheCaller()
    {
        var script = new Script();
        var thrown = new InvalidOperationException("the parent failed");
        script.On(1, async (_, ctx, client, ct) =>
        {
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnFailure, ct: ct);
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(3), ContinuationCondition.OnCompletion, ct: ct);
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(4), ContinuationCondition.OnSuccess, ct: ct);
            throw thrown;
        });
        await using var harness = await StartAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = 5 }, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(thrown);
        script.Runs.Select(run => run.Key).Should().Equal([1, 2, 3], "the failure released the continuations in the order they were added");
        harness.Jobs<ScriptedJob>().Select(job => job.State)
            .Should().Equal([JobState.DeadLettered, JobState.Succeeded, JobState.Succeeded, JobState.Awaiting], "a requeue of the parent can still succeed");
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task AChainOf200Steps_RunsInOneCall_WithoutNestingTheStepsInsideOneAnother()
    {
        const int Steps = 200;
        var script = new Script();
        EnqueueResult? nested = null;
        script.On(Steps, async (_, _, client, ct) => nested = await client.EnqueueAsync(new ScriptedJob(Steps + 1), ct: ct));
        await using var harness = await StartAsync(script);

        await harness.Client.ChainAsync([.. Enumerable.Range(1, Steps).Select(key => new ChainStep(new ScriptedJob(key)))], Ct);

        script.Runs.Select(run => run.Key).Should().Equal(Enumerable.Range(1, Steps + 1));
        nested.Should().NotBeNull(
            "the last step's own enqueue ran, which it could not past 32 nested runs, so a step released by the one before it does not nest in it");
        harness.Jobs<ScriptedJob>().Should().HaveCount(Steps + 1).And.AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task ABatch_RunsItsMembersInOrder_ThenTheBatchContinuationsTheLastMemberReleases_BeforeCreateBatchReturns()
    {
        var script = new Script();
        await using var harness = await StartAsync(script);

        var batch = await harness.Client.CreateBatchAsync(
            "nightly",
            [new BatchJob(new ScriptedJob(1)), new BatchJob(new ScriptedJob(2)), new BatchJob(new ScriptedJob(3))],
            [new BatchContinuation(new ScriptedJob(4), ContinuationCondition.OnBatchSucceeded), new BatchContinuation(new ScriptedJob(5), ContinuationCondition.OnBatchCompleted)],
            Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3, 4, 5);
        (await harness.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
        harness.Jobs<ScriptedJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-146")]
    public async Task ABatchWhoseMemberThrows_RunsItsOtherMembers_AndItsOnBatchCompletedContinuation_ThenThrowsTheMembersException()
    {
        var script = new Script();
        var thrown = new InvalidOperationException("a member failed");
        script.Throw(2, thrown);
        await using var harness = await StartAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.CreateBatchAsync(
                "nightly",
                [new BatchJob(new ScriptedJob(1)), new BatchJob(new ScriptedJob(2)), new BatchJob(new ScriptedJob(3))],
                [new BatchContinuation(new ScriptedJob(4), ContinuationCondition.OnBatchSucceeded), new BatchContinuation(new ScriptedJob(5), ContinuationCondition.OnBatchCompleted)],
                Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(thrown);
        script.Runs.Select(run => run.Key).Should().Equal([1, 2, 3, 5], "the batch completed with a dead-lettered member, so it can still succeed later");
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(
            JobState.Succeeded, JobState.DeadLettered, JobState.Succeeded, JobState.Awaiting, JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-181")]
    public async Task ABatchThatCreatesNoMember_RunsItsContinuationsInTheCall_AsTheBatchSucceededAtOnce()
    {
        var script = new Script();
        await using var harness = await StartAsync(script);
        var unique = new EnqueueOptions { UniqueKey = "report" };
        var holder = await harness.Client.ScheduleAsync(new ScriptedJob(1), TimeSpan.FromHours(1), unique, Ct);

        var batch = await harness.Client.CreateBatchAsync(
            "nightly", [new BatchJob(new ScriptedJob(2), unique)], [new BatchContinuation(new ScriptedJob(3), ContinuationCondition.OnBatchSucceeded)], Ct);

        batch.Jobs.Should().ContainSingle().Which.Should().Be(new EnqueueResult(holder.JobId, WasDuplicate: true));
        script.Runs.Select(run => run.Key).Should().Equal([3], "the batch had no member to wait for");
        (await JobAsync(harness, batch.Continuations[0].JobId)).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "REQ-175")]
    public async Task AContinuationAddedToAParentThatHasSucceeded_RunsInItsOwnCall_UnlessItsConditionCancelsIt()
    {
        var script = new Script();
        await using var harness = await StartAsync(script);
        var parent = (await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct)).JobId;
        var caller = Environment.CurrentManagedThreadId;

        var success = await harness.Client.ContinueWithAsync(parent, new ScriptedJob(2), ContinuationCondition.OnSuccess, ct: Ct);
        var completion = await harness.Client.ContinueWithAsync(parent, new ScriptedJob(3), ContinuationCondition.OnCompletion, ct: Ct);
        var failure = await harness.Client.ContinueWithAsync(parent, new ScriptedJob(4), ContinuationCondition.OnFailure, ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3);
        script.Runs[1].ThreadId.Should().Be(caller);
        (await JobAsync(harness, success.JobId)).State.Should().Be(JobState.Succeeded);
        (await JobAsync(harness, completion.JobId)).State.Should().Be(JobState.Succeeded);
        (await JobAsync(harness, failure.JobId)).State.Should().Be(JobState.Cancelled, "its parent's success never releases it");
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task WorkReleasedOrEnqueuedInsideReleasedWork_RunsDepthFirst_EachJobsFollowUpsBeforeTheWorkWaitingBehindIt()
    {
        var script = new Script();
        script.On(1, async (_, ctx, client, ct) =>
        {
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnSuccess, ct: ct);
            await client.EnqueueAsync(new ScriptedJob(3), ct: ct);
        });
        script.On(2, async (_, ctx, client, ct) =>
        {
            await client.EnqueueAsync(new ScriptedJob(4), ct: ct);
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(5), ContinuationCondition.OnSuccess, ct: ct);
        });
        await using var harness = await StartAsync(script);

        await harness.Client.EnqueueManyAsync(new[] { new ScriptedJob(1), new ScriptedJob(6) }, ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(
            [1, 3, 2, 4, 5, 6], "a handler's enqueue runs nested, and what a job's end releases runs before the call's next job");
    }

    [Fact]
    [Trait("Req", "INV-132")]
    [Trait("Req", "INV-131")]
    public async Task WhenAJobAndTheContinuationItReleasesBothThrow_TheCallThrowsTheFirst_AndTheSecondIsStoredWithItsJob_WithoutARetry()
    {
        var script = new Script();
        var first = new InvalidOperationException("the parent failed");
        var second = new TimeoutException("the continuation failed");
        script.On(1, async (_, ctx, client, ct) =>
        {
            await client.ContinueWithAsync(
                ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnFailure, new EnqueueOptions { MaxAttempts = 5 }, ct);
            throw first;
        });
        script.Throw(2, second);
        var log = new RecordingLoggerFactory();
        await using var harness = await StartAsync(script, log);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(first, "the parent ran, and threw, first");
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        var continuation = harness.Jobs<ScriptedJob>()[1];
        (continuation.State, continuation.Attempt).Should().Be((JobState.DeadLettered, 1));
        var history = (await harness.Store.GetJobHistoryAsync(continuation.Id, Ct))!;
        history[^1].Failure!.ExceptionType.Should().Be(typeof(TimeoutException).FullName, "the later exception is kept with its job");
        history[^1].Reason.Should().Be(JobTransitionReason.InlineFailure);

        await harness.AdvanceTimeAsync(TimeSpan.FromDays(31), Ct);
        script.RunsOf(2).Should().Be(1, "Inline execution never retries a continuation either");
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task AReleasedContinuationInAPausedQueue_StaysEnqueued_WithoutFailingTheCall_AndRunsOnceTheQueueResumes()
    {
        var script = new Script();
        script.On(1, (_, ctx, client, ct) => client.ContinueWithAsync(
            ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnSuccess, new EnqueueOptions { Queue = "held" }, ct));
        var log = new RecordingLoggerFactory();
        await using var harness = await StartAsync(script, log);
        var queues = harness.Services.GetRequiredService<IQueueManager>();
        await queues.PauseAsync("held", Ct);

        await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1);
        var released = harness.Jobs<ScriptedJob>()[1];
        released.State.Should().Be(JobState.Enqueued, "it waits for its queue, as it would in production");
        var logged = log.Logged(2252).Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Name, logged.Value("JobId"), logged.Value("Queue"))
            .Should().Be((LogLevel.Warning, "InlineReleasedJobNotClaimed", (object?)released.Id, (object?)"held"));
        log.Logged(2150).Should().BeEmpty("the call did not create the job, so its refusal is not the call's failure");

        await queues.ResumeAsync("held", Ct);
        await harness.RunPendingAsync(Ct);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task ACallerWhoseTokenIsCancelledDuringAJob_GetsOperationCanceled_AndTheContinuationTheJobReleasedStaysEnqueued()
    {
        var script = new Script();
        using var cancel = new CancellationTokenSource();
        script.On(1, async (_, ctx, client, ct) =>
        {
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(2), ContinuationCondition.OnSuccess, ct: ct);
            await cancel.CancelAsync();
        });
        var log = new RecordingLoggerFactory();
        await using var harness = await StartAsync(script, log);

        await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        script.Runs.Select(run => run.Key).Should().Equal([1], "no job is claimed once the caller has given up");
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.Enqueued);
        log.Logged(2151).Should().BeEmpty("the job's outcome was written before the call gave up");

        await harness.RunPendingAsync(Ct);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "INV-132")]
    public async Task ACallNested32InlineRunsDeep_ThrowsBeforeItClaims_AndLeavesItsJobEnqueued_AndTheOuterCallsGetThatException()
    {
        var script = new Script();
        script.On(1, async (_, _, client, ct) => await client.EnqueueAsync(new ScriptedJob(1), ct: ct));
        var log = new RecordingLoggerFactory();
        await using var harness = await StartAsync(script, log);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Message.Should().Contain("nested in 32 inline runs").And.Contain("stay enqueued");
        script.RunsOf(1).Should().Be(32, "the 33rd call, nested in 32 runs, ran nothing");
        var jobs = harness.Jobs<ScriptedJob>();
        jobs.Should().HaveCount(33);
        jobs.Should().ContainSingle(job => job.State == JobState.Enqueued).Which.Id.Should().Be(jobs[^1].Id);
        jobs.Take(32).Should().AllSatisfy(job => job.State.Should().Be(JobState.DeadLettered, "each handler threw what its own enqueue threw"));
        var logged = log.Logged(2253).Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Name, logged.Value("Count"), logged.Value("JobId"), logged.Value("Depth"))
            .Should().Be((LogLevel.Warning, "InlineRunsTooDeep", (object?)1, (object?)jobs[^1].Id, (object?)32));
    }
}
