using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// <see cref="IJobClient.DeleteAsync"/>: a job in any state but processing is removed and the removal logged, a
/// processing one is refused with an error that says to cancel it first, and a job deleted before a worker claims it
/// never runs. Hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class DeleteTests
{
    private const string _key = KeyTest.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> Deletable => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled,
        JobState.Unroutable, JobState.Awaiting);

    [Theory]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(Deletable))]
    public async Task DeleteAsync_OfAJobInAnyStateButProcessing_RemovesIt_AndLogsTheRemovalWithItsIdAndName(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var (id, ran) = await HolderWithLogAsync(test, state);
        await test.Store.AddAsync(id, IJobIndex.TagIndex, "team:billing", Ct);
        (await CapturedLog.MessagesAsync(test.Store, id)).Should().Equal(ran ? ["a captured line"] : []);

        (await test.Node.Client.DeleteAsync(id, Ct)).Should().BeTrue();

        (await test.Node.Client.GetAsync(id, Ct)).Should().BeNull();
        (await test.Store.GetJobHistoryAsync(id, Ct)).Should().BeNull();
        (await test.Store.GetJobLogAsync(id, Ct)).Should().BeNull("the captured log goes with the job");
        (await test.Store.CountAsync(IJobIndex.TagIndex, "team:billing", Ct)).Should().Be(0);
        var logged = test.Node.Logged("JobDeleted").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Category, logged.Value("JobId"), logged.Value("JobName"), logged.Value("State"), logged.Value("Node"))
            .Should().Be((2016, LogLevel.Information, "Bellhop.Jobs.JobClient", (object?)id, (object?)"PlainJob", (object?)state, (object?)test.Node.Id));
        logged.Message.Should().Contain(id.Value).And.Contain("PlainJob");
        logged.Message.Should().NotContain(_key);
        test.Events.All.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-107")]
    [MemberData(nameof(Deletable))]
    public async Task DeletedJobThatHeldAKey_LeavesItFree_SoANewJobWithTheKeyIsCreated(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var id = await test.HolderAsync(state);

        await test.Node.Client.DeleteAsync(id, Ct);
        var result = await test.Node.Client.EnqueueAsync(new PlainJob("p2", 2), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.Error }, Ct);

        result.WasDuplicate.Should().BeFalse("the deleted job no longer holds the key");
        result.JobId.Should().NotBe(id, "a deleted job's id is never given to another job");
        (test.Store.Job(result.JobId).State, test.Store.Job(result.JobId).UniqueKey).Should().Be((JobState.Enqueued, _key));
        (await test.Node.Client.GetAsync(id, Ct)).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-19")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_OfAProcessingJob_FailsSayingToCancelItFirst_AndLeavesItUnchanged(bool requested)
    {
        await using var test = await KeyTest.StartAsync();
        var id = await test.HolderAsync(JobState.Processing);
        if (requested)
        {
            await test.Node.Client.CancelAsync(id, Ct);
        }

        var before = test.Snapshot(id);

        var refused = await FluentActions.Awaiting(() => test.Node.Client.DeleteAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain(id.Value).And.Contain("Cancel it first");
        test.Snapshot(id).Should().BeEquivalentTo(before, "still processing, with its lease, attempt and history");
        var logged = test.Node.Logged("JobDeleteRefused").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("JobId")).Should().Be((2017, LogLevel.Debug, (object?)id));
        test.Node.Logged("JobDeleted").Should().BeEmpty();
        test.Node.Logged("JobDeleteFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-19")]
    public async Task DeleteAsync_ForAnIdNoJobHas_ReturnsFalse_SoARepeatedDeleteIsSafe()
    {
        await using var test = await KeyTest.StartAsync();
        var id = await test.HolderAsync(JobState.Succeeded);
        await test.Node.Client.DeleteAsync(id, Ct);

        (await test.Node.Client.DeleteAsync(id, Ct)).Should().BeFalse();
        (await test.Node.Client.DeleteAsync(new JobId("no-such-job"), Ct)).Should().BeFalse();

        test.Node.Logged("JobDeleted").Should().ContainSingle("only the call that removed the job logs it");
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2017 || e.EventId.Id == 2018);
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-19")]
    public async Task DeleteAsync_StoreFailure_IsLoggedWithTheJobId_AndThrown()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { DeleteFailure = failure };
        await using var node = await JobNode.StartAsync(store);

        (await FluentActions.Awaiting(() => node.Client.DeleteAsync(new JobId("job-7"), Ct)).Should().ThrowAsync<IOException>())
            .Which.Should().BeSameAs(failure);

        var entry = node.Logged("JobDeleteFailed").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level, entry.Value("JobId"), entry.Exception).Should().Be((2018, LogLevel.Error, (object?)new JobId("job-7"), (Exception?)failure));
        node.Logged("JobDeleted").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task DeleteAsync_RejectsANullId_HonoursCancellation_AndNeedsARunningNode()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = store.InsertForTest(DeadLetters.Plain(), JobState.Enqueued);
        await using var stopped = JobNode.Create(store);
        await using var node = await JobNode.StartAsync(store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => node.Client.DeleteAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.DeleteAsync(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => stopped.Client.DeleteAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        store.Job(id).State.Should().Be(JobState.Enqueued);
        node.Logged("JobDeleteFailed").Should().BeEmpty("the caller's own cancellation is not the store's failure");
    }

    [Fact]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-127")]
    public async Task DeleteAsync_OfAJobRunningOnAWorker_IsRefused_ItsHandlersOutcomeIsWrittenAsUsual_ThenItCanBeDeleted()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the worker started the job");

            await FluentActions.Awaiting(() => node.Client.DeleteAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();
            gate.Release(1);
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the handler's outcome was written");

            (await node.Client.DeleteAsync(id, Ct)).Should().BeTrue("it has left processing");
            (await node.Client.GetAsync(id, Ct)).Should().BeNull();
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-190")]
    public async Task RequestedJobStillProcessing_IsNotDeleted_UntilItHasLeftProcessingAsCancelled()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await node.Client.EnqueueAsync(new WaitJob(1, Throw: true), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the worker started the job");
            (await node.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing);

            await FluentActions.Awaiting(() => node.Client.DeleteAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();
            store.Job(id).State.Should().Be(JobState.Processing);
            gate.Release(1);
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Cancelled, "the requested run ended cancelled");

            (await node.Client.DeleteAsync(id, Ct)).Should().BeTrue();
            (await node.Client.GetAsync(id, Ct)).Should().BeNull();
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-123")]
    public async Task JobDeletedBeforeAWorkerClaimsIt_NeverRuns()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            await Eventually.Async(() => node.Store.ClaimsAnsweredBy(node.Id) >= 1, "the worker made its first claim");
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            var next = (await node.Client.EnqueueAsync(new WaitJob(2), ct: Ct)).JobId;

            (await node.Client.DeleteAsync(id, Ct)).Should().BeTrue();
            await node.RunUntilAsync(() => gate.Started.Contains(2), "the worker ran the job behind it");

            gate.Started.Should().NotContain(1, "no handler runs for a job removed before its claim");
            store.Job(next).State.Should().Be(JobState.Processing);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    public async Task DeleteAsyncRacingAClaim_RemovesTheJobBeforeItIsClaimed_OrIsRefusedForTheClaimedJob()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);
        var claim = new JobClaim("node-b", ["default"], ["PlainJob"], DeadLetters.Lease);
        for (var round = 0; round < 200; round++)
        {
            var id = (await node.Client.EnqueueAsync(new PlainJob("p", round), ct: Ct)).JobId;
            var spin = new Random(round).Next(4000);
            using var start = new Barrier(2);

            var claiming = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(spin);
                    return store.ClaimJobAsync(claim, Ct);
                },
                Ct);
            var deleting = Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    try
                    {
                        return await node.Client.DeleteAsync(id, Ct);
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }
                },
                Ct);
            var (claimed, deleted) = (await claiming, await deleting);

            if (deleted)
            {
                claimed.Should().BeNull($"round {round}: a removed job is never claimed");
                (await store.GetJobAsync(id, Ct)).Should().BeNull($"round {round}");
            }
            else
            {
                claimed!.Job.Id.Should().Be(id, $"round {round}: the delete is refused only for the claimed job");
                store.Job(id).State.Should().Be(JobState.Processing, $"round {round}");
                (await store.EndRunAsync(id, claimed.LeaseToken, "node-b", RunOutcome.Succeeded(), Ct)).Should().NotBeNull($"round {round}");
            }
        }
    }

    /// <summary>
    /// A holder of <see cref="_key"/> in <paramref name="state"/>, with a captured line from a run when a run can lead to that
    /// state: it is claimed, logs, and its run ends in the state, or, for an enqueued or unroutable holder, is released
    /// back to the queue first. A scheduled or awaiting holder never ran, so it has no line. Whether it has one.
    /// </summary>
    private static async Task<(JobId Id, bool Logged)> HolderWithLogAsync(KeyTest test, JobState state)
    {
        if (state is JobState.Scheduled or JobState.Awaiting)
        {
            return (await test.HolderAsync(state), false);
        }

        var store = test.Store;
        var id = await test.HolderAsync(JobState.Enqueued);
        var token = (await store.ClaimJobByIdAsync(id, "node-a", KeyHolders.Lease, Ct)).Claimed!.LeaseToken;
        await CapturedLog.AppendAsync(store, id, token, "a captured line");
        var failure = new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()");
        var ended = state switch
        {
            JobState.Enqueued or JobState.Unroutable => await store.EndRunAsync(id, token, "node-a", RunOutcome.HandedBack, Ct) is not null,
            JobState.Succeeded => await store.EndRunAsync(id, token, "node-a", RunOutcome.Succeeded(), Ct) is not null,
            JobState.Failed => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct) is not null,
            JobState.DeadLettered => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(failure, null, JobTransitionReason.AttemptsExhausted), Ct) is not null,
            JobState.Cancelled => await store.CancelJobAsync(id, "operator", Ct) is not null
                && await store.EndRunAsync(id, token, "node-a", RunOutcome.Cancelled(), Ct) is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run leads to this state."),
        };
        ended.Should().BeTrue();
        if (state == JobState.Unroutable)
        {
            test.Clock.Now += TimeSpan.FromMinutes(2);
            (await store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "node-a", Ct))
                .Select(job => job.Id).Should().Contain(id);
        }

        store.Job(id).State.Should().Be(state);
        return (id, true);
    }
}
