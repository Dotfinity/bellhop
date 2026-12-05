using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Execution;

/// <summary>
/// Inline execution on an ordinary host, without the test harness: the enqueue call runs the job and raises its events,
/// a worker on the same node is refused, and the failures Inline execution cannot get past are logged.
/// </summary>
public sealed class InlineHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<JobNode> StartInlineAsync(ObservedStore store, InlineLog log) =>
        JobNode.StartAsync(
            store,
            configure: bellhop =>
            {
                bellhop.Services.AddSingleton(log);
                bellhop.Services.AddSingleton<IJobEvents, InlineObserver>();
                bellhop.EnableInlineExecution().AddJob<InlineJob, InlineJobHandler>();
            });

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task InlineExecution_WithTheWorkerOnTheSameNode_FailsToStart()
    {
        using var node = TestNode.Create(bellhop => bellhop.EnableInlineExecution().AddWorker());

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Contain("both Inline execution and the worker").And.Contain("BellhopTestHarness");
        node.IsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-131")]
    public async Task OnAHostWithoutTheWorker_TheEnqueueCallRunsTheJob_AndRaisesItsEventsInOrder_BeforeItReturns()
    {
        var log = new InlineLog();
        await using var node = await StartInlineAsync(new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))), log);

        var succeeded = (await node.Client.EnqueueAsync(new InlineJob(Fail: false), ct: Ct)).JobId;
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new InlineJob(Fail: true), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("inline failure");

        log.Events.Where(e => e.JobId == succeeded).Select(e => e.Event).Should().Equal("enqueued", "started", "handled", "succeeded");
        var failed = log.Events.Where(e => e.JobId != succeeded).ToList();
        failed.Select(e => e.Event).Should().Equal("enqueued", "started", "handled", "dead-lettered");
        node.Store.Job(failed[0].JobId).State.Should().Be(JobState.DeadLettered);
        node.Logged("JobDeadLettered").Should().ContainSingle().Which.Message.Should().Contain(nameof(JobTransitionReason.InlineFailure));
        node.Logged("JobClaimed").Should().HaveCount(2);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AnInlineJobThatCannotBeClaimed_IsLoggedAsAWarning_AndTheCallThrows()
    {
        var log = new InlineLog();
        await using var node = await StartInlineAsync(new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))), log);
        await node.Store.SetMaintenanceAsync(true, Ct);

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new InlineJob(Fail: false), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();

        var logged = node.Logged("InlineJobNotClaimed").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id).Should().Be((LogLevel.Warning, 2150));
        log.Events.Select(e => e.Event).Should().Equal(["enqueued"], "the job was stored and never started");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task AnInlineOutcomeThatCannotBeWritten_IsLoggedAsAnError_AndTheCallThrowsTheStoresException()
    {
        var log = new InlineLog();
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var node = await StartInlineAsync(store, log);
        var outage = new TimeoutException("the store did not answer");
        store.CompletionFailure = outage;

        var thrown = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new InlineJob(Fail: false), ct: Ct)).Should().ThrowAsync<TimeoutException>();

        thrown.Which.Should().BeSameAs(outage);
        var logged = node.Logged("InlineOutcomeNotWritten").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id, logged.Exception).Should().Be((LogLevel.Error, 2151, outage));
        var id = log.Events.Should().Contain(e => e.Event == "handled").Which.JobId;
        node.Store.Job(id).State.Should().Be(JobState.Processing, "the job is left to its lease");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "INV-132")]
    public async Task UnderInlineExecution_AChainRunsEveryStepInTheCall_AndAContinuationOfAFinishedParentRunsInItsOwnCall_UnlessItsConditionCancelsIt()
    {
        var log = new InlineLog();
        await using var node = await StartInlineAsync(new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))), log);

        var steps = await node.Client.ChainAsync([new ChainStep(new InlineJob(Fail: false)), new ChainStep(new InlineJob(Fail: false))], Ct);
        var ofTheFirst = await node.Client.ContinueWithAsync(steps[0].JobId, new InlineJob(Fail: false), ContinuationCondition.OnCompletion, ct: Ct);
        var ofTheSecond = await node.Client.ContinueWithAsync(steps[1].JobId, new InlineJob(Fail: false), ContinuationCondition.OnSuccess, ct: Ct);
        var cancelled = await node.Client.ContinueWithAsync(steps[1].JobId, new InlineJob(Fail: false), ContinuationCondition.OnFailure, ct: Ct);

        var ran = new[] { steps[0].JobId, steps[1].JobId, ofTheFirst.JobId, ofTheSecond.JobId };
        log.Events.Where(e => e.Event == "handled").Select(e => e.JobId).Should().Equal(ran);
        foreach (var id in ran)
        {
            log.Events.Where(e => e.JobId == id).Select(e => e.Event).Should().Equal(["enqueued", "started", "handled", "succeeded"], "job {0} ran", id);
        }

        node.Store.History(steps[1].JobId).Should().Contain(t => t.Reason == JobTransitionReason.ParentSucceeded, "the first step's success released it");
        node.Store.Job(cancelled.JobId).State.Should().Be(JobState.Cancelled);
        log.Events.Where(e => e.JobId == cancelled.JobId).Select(e => e.Event).Should().NotContain("started");
    }

    public sealed record InlineJob(bool Fail) : IJob;

    public sealed class InlineJobHandler(InlineLog log) : IJobHandler<InlineJob>
    {
        public Task HandleAsync(InlineJob job, JobContext ctx, CancellationToken ct)
        {
            _ = log.Add("handled", ctx.JobId);
            return job.Fail ? Task.FromException(new InvalidOperationException("inline failure")) : Task.CompletedTask;
        }
    }

    public sealed class InlineLog
    {
        private readonly ConcurrentQueue<(string Event, JobId JobId)> _events = new();

        public IReadOnlyList<(string Event, JobId JobId)> Events => [.. _events];

        public Task Add(string name, JobId id)
        {
            _events.Enqueue((name, id));
            return Task.CompletedTask;
        }
    }

    public sealed class InlineObserver(InlineLog log) : IJobEvents
    {
        public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => log.Add("enqueued", jobEvent.JobId);

        public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => log.Add("started", jobEvent.JobId);

        public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => log.Add("succeeded", jobEvent.JobId);

        public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => log.Add("failed", jobEvent.JobId);

        public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => log.Add("dead-lettered", jobEvent.JobId);

        public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => log.Add("cancelled", jobEvent.JobId);
    }
}
