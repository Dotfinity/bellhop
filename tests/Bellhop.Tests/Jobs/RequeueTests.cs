using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// <see cref="IJobClient.RequeueAsync"/>: a succeeded, dead-lettered or cancelled job is enqueued again as a fresh start,
/// anything else is refused with the job unchanged, and the requeued job's next run is attempt 1 with no cancellation
/// request left over. Hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class RequeueTests
{
    private const string _key = KeyTest.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> FinishedStates => KeyHolders.FinishedStates;

    public static TheoryData<JobState> ActiveStates => KeyHolders.ActiveStates;

    [Theory]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(FinishedStates))]
    public async Task RequeueAsync_OfAFinishedJob_EnqueuesItAgain_KeepingItsHistory_AndLogsTheRequeue(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var id = await DeadLetters.FinishedAsync(test.Store, state);
        var history = test.Store.History(id);
        test.Clock.Now = JobNode.Start.AddHours(2);

        (await test.Node.Client.RequeueAsync(id, Ct)).Should().BeTrue();

        var job = test.Store.Job(id);
        (job.Id, job.State, job.Attempt, job.CancellationRequested).Should().Be((id, JobState.Enqueued, 0, false));
        var after = test.Store.History(id);
        after.Take(history.Count).Should().BeEquivalentTo(history, o => o.WithStrictOrdering());
        var requeued = after.Should().HaveCount(history.Count + 1).And.Subject.Last();
        (requeued.From, requeued.To, requeued.Reason, requeued.Node, requeued.At)
            .Should().Be((state, JobState.Enqueued, JobTransitionReason.Requeued, test.Node.Id, test.Clock.Now));
        var logged = test.Node.Logged("JobRequeued").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("JobId"), logged.Value("JobName"), logged.Value("FromState"), logged.Value("Node"))
            .Should().Be((2007, LogLevel.Information, (object?)id, (object?)"PlainJob", (object?)state, (object?)test.Node.Id));
        test.Events.All.Should().BeEmpty("a requeue creates no job, so no OnEnqueued is raised");
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(ActiveStates))]
    public async Task RequeueAsync_OfAJobThatIsNotFinished_FailsWithAnError_AndLeavesItUnchanged(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var id = await test.HolderAsync(state);
        var before = test.Snapshot(id);

        var refused = await FluentActions.Awaiting(() => test.Node.Client.RequeueAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain(id.Value).And.Contain($"is {state}").And.Contain("only a succeeded, dead-lettered or cancelled job can be requeued");
        test.Snapshot(id).Should().BeEquivalentTo(before, "every attribute of the job is unchanged");
        var logged = test.Node.Logged("JobRequeueRefused").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("JobId"), logged.Value("Outcome"))
            .Should().Be((2008, LogLevel.Debug, (object?)id, (object?)JobRequeueOutcome.StateRefused));
        test.Node.Logged("JobRequeued").Should().BeEmpty();
        test.Node.Logged("JobRequeueFailed").Should().BeEmpty("a refusal is not a store failure");
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [MemberData(nameof(FinishedStates))]
    public async Task RequeueAsync_OfAFinishedJobWhoseKeyAnotherActiveJobHolds_FailsNamingTheHolder_NotTheKey(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var id = await DeadLetters.FinishedAsync(test.Store, state, DeadLetters.Plain(_key));
        var holder = await test.HolderAsync(JobState.Enqueued);
        var before = test.Snapshot(id);

        var refused = await FluentActions.Awaiting(() => test.Node.Client.RequeueAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain(id.Value).And.Contain(holder.Value).And.Contain("unique key");
        refused.Which.Message.Should().NotContain(_key, "a key can carry application data");
        test.Snapshot(id).Should().BeEquivalentTo(before, "the job is unchanged, still finished");
        test.Store.Job(id).State.Should().Be(state);
        var logged = test.Node.Logged("JobRequeueRefused").Should().ContainSingle().Subject;
        (logged.Value("Outcome"), logged.Message.Contains(_key, StringComparison.Ordinal)).Should().Be(((object?)JobRequeueOutcome.KeyHeld, false));
        (await test.JobCountAsync()).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-19")]
    public async Task RequeueAsync_ForAnIdNoJobHas_ReturnsFalse_AndThrowsNothing()
    {
        await using var test = await KeyTest.StartAsync();
        var id = await DeadLetters.CreateAsync(test.Store);
        test.Store.RemoveForTest(id);

        (await test.Node.Client.RequeueAsync(id, Ct)).Should().BeFalse("a job removed meanwhile is not an error");
        (await test.Node.Client.RequeueAsync(new JobId("no-such-job"), Ct)).Should().BeFalse();

        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2007 && e.EventId.Id <= 2009);
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task RequeueAsync_StoreFailure_IsLoggedWithTheJobId_AndThrown()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { RequeueFailure = failure };
        await using var node = await JobNode.StartAsync(store);

        (await FluentActions.Awaiting(() => node.Client.RequeueAsync(new JobId("job-7"), Ct)).Should().ThrowAsync<IOException>())
            .Which.Should().BeSameAs(failure);

        var entry = node.Logged("JobRequeueFailed").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level, entry.Value("JobId"), entry.Exception).Should().Be((2009, LogLevel.Error, (object?)new JobId("job-7"), (Exception?)failure));
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task RequeueAsync_RejectsANullId_HonoursCancellation_AndNeedsARunningNode()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = await DeadLetters.CreateAsync(store);
        await using var stopped = JobNode.Create(store);
        await using var node = await JobNode.StartAsync(store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => node.Client.RequeueAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.RequeueAsync(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => stopped.Client.RequeueAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        store.Job(id).State.Should().Be(JobState.DeadLettered);
        node.Logged("JobRequeueFailed").Should().BeEmpty("the caller's own cancellation is not the store's failure");
    }

    [Fact]
    [Trait("Req", "SCN-112")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-123")]
    public async Task DeadLetterAfterFiveAttempts_RequeuedByAnOperator_IsClaimedByAWorker_AndRunsAsAttemptOne()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = await DeadLetters.CreateAsync(store, "WaitJob", attempts: 5, payload: "{\"Number\":1,\"Throw\":false}");
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            (await node.Client.RequeueAsync(id, Ct)).Should().BeTrue();
            await node.RunUntilAsync(() => gate.Running == 1, "the worker started the requeued job");

            var job = store.Job(id);
            (job.State, job.Attempt, job.LeaseOwner, job.CancellationRequested).Should().Be((JobState.Processing, 1, node.Id, false));
            gate.Contexts[1].Attempt.Should().Be(1, "the handler sees the fresh start");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-190")]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public async Task RequeuedJob_WhoseCancellationWasRequestedInItsLastRun_IsFailedByARetryableFailure_NotCancelled(JobState state)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var failing = new NewJob("FailingJob", "{}", "default");
        var id = state == JobState.DeadLettered
            ? await DeadLetters.CreateAsync(store, "FailingJob", payload: "{}")
            : await DeadLetters.CancelledWhileProcessingAsync(store, failing);
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()));

        (await node.Client.RequeueAsync(id, Ct)).Should().BeTrue();
        await node.RunUntilAsync(() => store.Job(id).State != JobState.Enqueued && store.Job(id).State != JobState.Processing, "the requeued run ended");

        var job = store.Job(id);
        (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Failed, 1, false), "the request was cleared, so a retryable failure is retried");
        job.RetryAt.Should().NotBeNull();
        var ended = store.History(id)[^1];
        (ended.From, ended.To, ended.Reason, ended.Node).Should().Be((JobState.Processing, JobState.Failed, JobTransitionReason.Failed, node.Id));
        node.Logged("RequestedCancellationDone").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-127")]
    public async Task RequeuedJob_WhoseSuccessWriteLostItsAnswer_IsSeenAsSucceeded_NotJudgedByItsEarlierLife()
    {
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = await DeadLetters.CreateAsync(shared, attempts: 1);
        var store = new ObservedStore(shared);
        var lost = 1;
        store.OnCompleted = (_, _) =>
        {
            if (Interlocked.Exchange(ref lost, 0) == 1)
            {
                throw new IOException("The answer to the success write was lost.");
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true);

        (await node.Client.RequeueAsync(id, Ct)).Should().BeTrue();
        await node.RunUntilAsync(
            () => node.Logged("JobSucceeded").Count + node.Logged("JobCompletionRefused").Count > 0, "the worker tried its success write again");

        shared.Job(id).State.Should().Be(JobState.Succeeded);
        store.CompletionCalls.Should().Be(2, "the first write's answer was lost");
        node.Logged("JobCompletionRefused").Should().BeEmpty("this run's own claim is the one after the requeue, not the first life's");
        node.Logged("JobSucceeded").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    public async Task RequeuesOfTwoFinishedJobsWithOneKeyAtOnce_OneSucceeds_AndTheOtherFailsUnchanged()
    {
        for (var round = 0; round < 50; round++)
        {
            await using var test = await KeyTest.StartAsync();
            JobId[] ids =
            [
                await DeadLetters.CreateAsync(test.Store, key: _key),
                await DeadLetters.CancelledWhileProcessingAsync(test.Store, DeadLetters.Plain(_key)),
            ];
            var before = ids.Select(test.Snapshot).ToList();
            using var start = new Barrier(2);

            var calls = ids.Select(id => Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    try
                    {
                        return await test.Node.Client.RequeueAsync(id, Ct);
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }
                },
                Ct)).ToList();
            var results = await Task.WhenAll(calls);

            results.Count(requeued => requeued).Should().Be(1, $"round {round}: every losing requeue fails");
            var loser = Array.IndexOf(results, false);
            test.Snapshot(ids[loser]).Should().BeEquivalentTo(before[loser], $"round {round}: the losing job is unchanged");
            ids.Count(id => KeyHolders.IsActive(test.Store.Job(id).State)).Should().Be(1, $"round {round}");
        }
    }
}
