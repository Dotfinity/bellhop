using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Inline execution defers a job whose concurrency key is held by as many running jobs as its Max: its call returns
/// without running it, failing or blocking, and it runs on the holder's call once the holder ends. A job the call
/// created that the processing controls refuse makes the call throw, after its other work.
/// </summary>
public sealed class InlineDeferralTests
{
    private const string _tenantReport = "tenant-report";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<JobTransitionReason>> ReasonsAsync(BellhopTestHarness harness, JobId id) =>
        [.. (await harness.Store.GetJobHistoryAsync(id, Ct))!.Select(t => t.Reason)];

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task AHandlerThatEnqueuesAJobWithItsOwnHeldKey_GetsTheJobStoredButNotRun_AndTheJobRunsRightAfterIt_BeforeTheOuterCallReturns()
    {
        var script = new Script();
        EnqueueResult? inner = null;
        var ranWhenItsCallReturned = true;
        JobState? storedAs = null;
        script.On(1, async (_, _, client, ct) =>
        {
            inner = await client.EnqueueAsync(new TenantJob(2), ct: ct);
            ranWhenItsCallReturned = script.RunsOf(2) == 1;
            storedAs = (await client.GetAsync(inner.JobId, ct))!.State;
        });
        var log = new RecordingLoggerFactory();
        await using var harness = await InlineHarness.StartAsync(script, log);
        var caller = Environment.CurrentManagedThreadId;

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        (inner!.WasDuplicate, ranWhenItsCallReturned, storedAs).Should().Be((false, false, JobState.Enqueued), "B's own call stored it and returned");
        script.Runs.Select(run => run.Key).Should().Equal([1, 2], "B ran after A ended, before the outer call returned");
        script.Runs.Should().AllSatisfy(run => run.ThreadId.Should().Be(caller, "B ran in the call that started A"));
        harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
        (await ReasonsAsync(harness, inner.JobId)).Should().Equal(
            [JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded], "a deferred job is never failed or retried for waiting");
        var logged = log.Logged(2250).Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Name, logged.Value("JobId"), logged.Value("ConcurrencyKey"))
            .Should().Be((LogLevel.Information, "InlineJobDeferred", (object?)inner.JobId, (object?)TenantJob.Key7));
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task SeveralJobsDeferredBehindOneHolder_AllRunInTheOrderTheyWereDeferred_BeforeTheHoldersCallReturns()
    {
        var script = new Script();
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
            await client.EnqueueAsync(new TenantJob(3), ct: ct);
            await client.EnqueueAsync(new TenantJob(4), ct: ct);
        });
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3, 4);
        harness.Jobs<TenantJob>().Should().HaveCount(4).And.AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    public static TheoryData<string> CreatingCalls =>
        new(nameof(IJobClient.EnqueueManyAsync), nameof(IJobClient.ContinueWithAsync), "ReleasedContinuation",
            nameof(IJobClient.ChainAsync), nameof(IJobClient.CreateBatchAsync), nameof(IRecurringJobManager.TriggerAsync));

    [Theory]
    [Trait("Req", "INV-137")]
    [MemberData(nameof(CreatingCalls))]
    public async Task AJobWithAHeldKey_IsDeferredTheSameWay_WhicheverCallCreatesIt(string call)
    {
        var script = new Script();
        var ranInItsCall = new List<int>();
        BellhopTestHarness? started = null;
        JobId? finished = null;

        // A job without the key, run nested in the holder, that the released continuation follows.
        script.On(20, (_, ctx, client, ct) => client.ContinueWithAsync(ctx.JobId, new TenantJob(2), ContinuationCondition.OnSuccess, ct: ct));
        script.On(1, async (_, _, client, ct) =>
        {
            switch (call)
            {
                case nameof(IJobClient.EnqueueManyAsync):
                    await client.EnqueueManyAsync(new[] { new TenantJob(2), new TenantJob(3) }, ct: ct);
                    break;
                case nameof(IJobClient.ContinueWithAsync):
                    await client.ContinueWithAsync(finished!, new TenantJob(2), ContinuationCondition.OnSuccess, ct: ct);
                    break;
                case "ReleasedContinuation":
                    await client.EnqueueAsync(new ScriptedJob(20), ct: ct);
                    break;
                case nameof(IJobClient.ChainAsync):
                    await client.ChainAsync([new ChainStep(new TenantJob(2)), new ChainStep(new TenantJob(3))], ct);
                    break;
                case nameof(IJobClient.CreateBatchAsync):
                    await client.CreateBatchAsync("tenant-batch", [new BatchJob(new TenantJob(2)), new BatchJob(new TenantJob(3))], ct: ct);
                    break;
                default:
                    var occurrence = await started!.Services.GetRequiredService<IRecurringJobManager>().TriggerAsync(_tenantReport, ct: ct);
                    occurrence.State.Should().Be(RecurringOccurrenceState.Started);
                    break;
            }

            ranInItsCall.AddRange(script.Runs.Select(run => run.Key).Where(key => key is 2 or 3));
        });
        await using var harness = started = await InlineHarness.StartAsync(script);
        finished = (await harness.Client.EnqueueAsync(new ScriptedJob(10), ct: Ct)).JobId;
        await harness.Services.GetRequiredService<IRecurringJobManager>().AddAsync(_tenantReport, "0 0 1 1 *", new TenantJob(2), ct: Ct);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        ranInItsCall.Should().BeEmpty("the key was held, so the call stored its jobs without running them");
        var expected = call is nameof(IJobClient.EnqueueManyAsync) or nameof(IJobClient.ChainAsync) or nameof(IJobClient.CreateBatchAsync)
            ? new[] { 2, 3 }
            : [2];
        script.Runs.Select(run => run.Key).Where(key => key is not (10 or 20)).Should().Equal([1, .. expected], "they ran after the holder, in order");
        harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task WhenAnotherThreadEnqueuesAJobWithAKeyAJobOnTheFirstThreadHolds_ItsCallReturnsFirst_AndTheJobRunsOnTheFirstThreadAfterTheHolder()
    {
        const int Rounds = 10;
        for (var round = 0; round < Rounds; round++)
        {
            var script = new Script();
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task<EnqueueResult>? first = null;
            var firstReturnedBeforeTheJobRan = true;

            // Blocks the thread itself, so the holder ends, and runs what was deferred behind it, on the first thread.
            script.On(1, (_, _, _, ct) =>
            {
                started.Set();
                release.Wait(ct);
                return Task.CompletedTask;
            });
            script.On(2, (_, _, _, _) =>
            {
                firstReturnedBeforeTheJobRan = first!.IsCompleted;
                return Task.CompletedTask;
            });
            await using var harness = await InlineHarness.StartAsync(script);

            first = Task.Factory.StartNew(
                () => harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            try
            {
                started.Wait(InlineHarness.Deadline, Ct).Should().BeTrue($"round {round}: the holder started");

                var second = await Task.Run(() => harness.Client.EnqueueAsync(new TenantJob(2), ct: Ct), Ct).WaitAsync(InlineHarness.Deadline, Ct);

                script.RunsOf(2).Should().Be(0, $"round {round}: the second thread's call returned before its job ran");
                (await harness.Client.GetAsync(second.JobId, Ct))!.State.Should().Be(JobState.Enqueued, $"round {round}");
            }
            finally
            {
                release.Set();
            }

            await first.WaitAsync(InlineHarness.Deadline, Ct);

            script.Runs.Select(run => run.Key).Should().Equal([1, 2], $"round {round}");
            script.Runs[1].ThreadId.Should().Be(script.Runs[0].ThreadId, $"round {round}: the job ran on the holder's thread");
            firstReturnedBeforeTheJobRan.Should().BeFalse($"round {round}: it ran before the first thread's call returned");
            harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
        }
    }

    [Fact]
    [Trait("Req", "INV-137")]
    [Trait("Req", "INV-132")]
    public async Task WhenAKeyedJobEnds_TheJobsDeferredBehindItRunFirst_ThenItsReleasedContinuations_ThenTheCallsNextJob()
    {
        var script = new Script();
        script.On(1, async (_, ctx, client, ct) =>
        {
            await client.ContinueWithAsync(ctx.JobId, new ScriptedJob(3), ContinuationCondition.OnSuccess, ct: ct);
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
        });
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueManyAsync(new object[] { new TenantJob(1), new ScriptedJob(4) }, ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    [Trait("Req", "INV-137")]
    [Trait("Req", "REQ-146")]
    public async Task ADeferredJobsException_ReachesTheHoldersCall_ThoughTheHolderSucceeded_AndTheDeferredJobsOwnCallDidNotThrow()
    {
        var script = new Script();
        var thrown = new InvalidOperationException("the deferred job failed");
        var innerReturned = false;
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
            innerReturned = true;
        });
        script.Throw(2, thrown);
        await using var harness = await InlineHarness.StartAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(thrown);
        innerReturned.Should().BeTrue();
        harness.Jobs<TenantJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.DeadLettered);
        script.RunsOf(2).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task ADeferredJobWhoseQueueIsPausedBeforeTheHolderEnds_StaysEnqueued_WithoutFailingTheHoldersCall()
    {
        var script = new Script();
        BellhopTestHarness? started = null;
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), new EnqueueOptions { Queue = "held" }, ct);
            await started!.Services.GetRequiredService<IQueueManager>().PauseAsync("held", ct);
        });
        var log = new RecordingLoggerFactory();
        await using var harness = started = await InlineHarness.StartAsync(script, log);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1);
        var deferred = harness.Jobs<TenantJob>()[1];
        deferred.State.Should().Be(JobState.Enqueued);
        log.Logged(2252).Should().ContainSingle().Which.Value("JobId").Should().Be(deferred.Id);

        await harness.Services.GetRequiredService<IQueueManager>().ResumeAsync("held", Ct);
        await harness.RunPendingAsync(Ct);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task AKeyedJobThatCancelsTheCallersToken_WithNothingDeferredBehindIt_EndsTheCallNormally()
    {
        var script = new Script();
        using var cancel = new CancellationTokenSource();
        script.On(1, (_, _, _, _) => cancel.CancelAsync());
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: cancel.Token);

        harness.Jobs<TenantJob>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task AKeyedJobThatCancelsTheCallersToken_LeavesTheJobDeferredBehindItEnqueued_AndTheCallerGetsOperationCanceled()
    {
        var script = new Script();
        using var cancel = new CancellationTokenSource();
        script.On(1, async (_, _, client, ct) =>
        {
            await client.EnqueueAsync(new TenantJob(2), ct: ct);
            await cancel.CancelAsync();
        });
        await using var harness = await InlineHarness.StartAsync(script);

        await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new TenantJob(1), ct: cancel.Token)).Should().ThrowAsync<OperationCanceledException>();

        script.Runs.Select(run => run.Key).Should().Equal(1);
        harness.Jobs<TenantJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.Enqueued);

        await harness.RunPendingAsync(Ct);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-132")]
    public async Task ABulkEnqueueWithAJobItCannotClaim_RunsItsOtherJobs_ThenThrows_AndTheRefusalIsTheFirstException()
    {
        var script = new Script();
        script.Throw(2, new TimeoutException("a later job failed"));
        var log = new RecordingLoggerFactory();
        await using var harness = await InlineHarness.StartAsync(script, log);
        await harness.Services.GetRequiredService<IQueueManager>().PauseAsync("held", Ct);

        var thrown = await FluentActions.Awaiting(() => harness.Client.EnqueueManyAsync(
                new[] { new ScriptedJob(1), new ScriptedJob(2), new ScriptedJob(3) }, job => job.Key == 1 ? new EnqueueOptions { Queue = "held" } : null, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("could not claim it").And.Contain("\"held\"");
        script.Runs.Select(run => run.Key).Should().Equal([2, 3], "the call ran its other jobs before it threw");
        harness.Jobs<ScriptedJob>().Select(job => job.State).Should().Equal(JobState.Enqueued, JobState.DeadLettered, JobState.Succeeded);
        var logged = log.Logged(2150).Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Name, logged.Value("JobId"), logged.Value("Queue"), logged.Value("Reason"))
            .Should().Be((LogLevel.Warning, "InlineJobNotClaimed", (object?)harness.Jobs<ScriptedJob>()[0].Id, (object?)"held",
                (object?)"the maintenance pause is on, the queue is paused or at its concurrency limit, or the store pauses claims, as a Redis store does while it reconciles after a reset or until a worker node has initialised it"));
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-132")]
    public async Task ABulkEnqueueWhoseJobsBothThrow_ThrowsTheFirst_AfterRunningBoth()
    {
        var script = new Script();
        var first = new InvalidOperationException("the first failed");
        script.Throw(1, first);
        script.Throw(2, new TimeoutException("the second failed"));
        await using var harness = await InlineHarness.StartAsync(script);

        var caught = await FluentActions.Awaiting(() => harness.Client.EnqueueManyAsync(new[] { new ScriptedJob(1), new ScriptedJob(2) }, ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        caught.Which.Should().BeSameAs(first);
        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        harness.Jobs<ScriptedJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.DeadLettered));
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AJobItsCallCreatedThatIsNoLongerEnqueuedWhenClaimed_MakesTheCallThrow_AndIsLoggedWithTheReason()
    {
        var script = new Script();
        var hook = new CancelOnEnqueued();
        var log = new RecordingLoggerFactory();
        await using var harness = await InlineHarness.StartAsync(script, log, services => services.AddSingleton<IJobEvents>(hook));
        hook.Client = harness.Client;

        var thrown = await FluentActions.Awaiting(() => harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("no longer enqueued");
        script.Runs.Should().BeEmpty();
        var job = harness.Jobs<ScriptedJob>().Should().ContainSingle().Subject;
        job.State.Should().Be(JobState.Cancelled);
        log.Logged(2150).Should().ContainSingle().Which.Value("Reason")
            .Should().Be("it is no longer enqueued, as another node claimed it first or it was cancelled or deleted");
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task ADeferredJobThatCancelsTheCallersToken_AsTheLastOneBehindItsKey_EndsTheCallNormally()
    {
        var script = new Script();
        using var cancel = new CancellationTokenSource();
        script.On(1, async (_, _, client, ct) => await client.EnqueueAsync(new TenantJob(2), ct: ct));
        script.On(2, (_, _, _, _) => cancel.CancelAsync());
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: cancel.Token);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2);
        harness.Jobs<TenantJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded), "nothing was left to stop");
    }

    [Fact]
    [Trait("Req", "INV-137")]
    public async Task ADeferredJobCancelledBeforeItsHolderEnds_IsPassedOver_AndTheNextOneBehindTheKeyRuns()
    {
        var script = new Script();
        script.On(1, async (_, _, client, ct) =>
        {
            var cancelled = await client.EnqueueAsync(new TenantJob(2), ct: ct);
            await client.EnqueueAsync(new TenantJob(3), ct: ct);
            await client.CancelAsync(cancelled.JobId, ct);
        });
        await using var harness = await InlineHarness.StartAsync(script);

        await harness.Client.EnqueueAsync(new TenantJob(1), ct: Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 3);
        harness.Jobs<TenantJob>().Select(job => job.State).Should().Equal(JobState.Succeeded, JobState.Cancelled, JobState.Succeeded);
    }

    /// <summary>Cancels each job as soon as it is enqueued, before Inline execution claims it.</summary>
    private sealed class CancelOnEnqueued : IJobEvents
    {
        public IJobClient? Client { get; set; }

        public async Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => await Client!.CancelAsync(jobEvent.JobId, ct);
    }
}
