using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Jobs;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// The producer spans of a call that creates several jobs, a bulk enqueue or a chain: one per job, each a child of the
/// caller's activity and none of another's, with the caller's activity current again once the call returns or throws.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class SiblingProducerSpanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task BulkEnqueue_StartsEachJobsProducerSpanAsAChildOfTheCaller_AndLeavesTheCallersActivityCurrent()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        using var application = RecordingActivityListener.Application.StartActivity("POST /imports")!;
        var results = await node.Client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("bob", 2), new PlainJob("cy", 3)], ct: Ct);

        Activity.Current.Should().BeSameAs(application, "the call restores the caller's activity");
        var producers = results.Select(result => spans.ProducerOf(result.JobId)).ToList();
        ShouldBeSiblingsUnder(producers, application);
        foreach (var result in results)
        {
            var producer = spans.ProducerOf(result.JobId);
            store.Job(result.JobId).TraceParent.Should().Be(
                $"00-{producer.TraceId}-{producer.SpanId}-01", "each job stores its own producer span's context");
        }
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task Chain_StartsEachStepsProducerSpanAsAChildOfTheCaller_AndLeavesTheCallersActivityCurrent()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));

        using var application = RecordingActivityListener.Application.StartActivity("POST /imports")!;
        var results = await node.Client.ChainAsync(
            [new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b")), new ChainStep(new StepJob("c"))], Ct);

        Activity.Current.Should().BeSameAs(application, "the call restores the caller's activity");
        var producers = results.Select(result => spans.ProducerOf(result.JobId)).ToList();
        ShouldBeSiblingsUnder(producers, application);
        foreach (var result in results)
        {
            var producer = spans.ProducerOf(result.JobId);
            store.Job(result.JobId).TraceParent.Should().Be(
                $"00-{producer.TraceId}-{producer.SpanId}-01", "each step stores its own producer span's context");
        }
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task BulkEnqueueTheStoreFails_EndsEveryProducerSpanFailedUnderTheCaller_AndLeavesTheCallersActivityCurrent()
    {
        using var spans = new RecordingActivityListener();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            BulkCreateFailure = new TimeoutException("The store did not answer."),
        };
        await using var node = await JobNode.StartAsync(store);

        using var application = RecordingActivityListener.Application.StartActivity("POST /imports")!;
        await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync(
                [new PlainJob("ada", 1), new PlainJob("bob", 2), new PlainJob("cy", 3)], ct: Ct))
            .Should().ThrowAsync<TimeoutException>();

        Activity.Current.Should().BeSameAs(application, "the call restores the caller's activity when it throws");
        ShouldBeFailedSiblingsUnder(ProducersIn(spans, application), application);
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task ChainTheStoreFails_EndsEveryProducerSpanFailedUnderTheCaller_AndLeavesTheCallersActivityCurrent()
    {
        using var spans = new RecordingActivityListener();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            CreateFailure = new TimeoutException("The store did not answer."),
        };
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));

        using var application = RecordingActivityListener.Application.StartActivity("POST /imports")!;
        await FluentActions.Awaiting(() => node.Client.ChainAsync(
                [new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b")), new ChainStep(new StepJob("c"))], Ct))
            .Should().ThrowAsync<TimeoutException>();

        Activity.Current.Should().BeSameAs(application, "the call restores the caller's activity when it throws");
        ShouldBeFailedSiblingsUnder(ProducersIn(spans, application), application);
    }

    // A job the store never kept has no id to find its span by; the application span is this test's alone.
    private static List<Activity> ProducersIn(RecordingActivityListener spans, Activity application) =>
        [.. spans.Stopped.Where(a => a.Source.Name == "Bellhop" && a.Kind == ActivityKind.Producer && a.TraceId == application.TraceId)];

    private static void ShouldBeFailedSiblingsUnder(List<Activity> producers, Activity application)
    {
        ShouldBeSiblingsUnder(producers, application);
        producers.Should().AllSatisfy(producer => producer.Status.Should().Be(ActivityStatusCode.Error));
    }

    private static void ShouldBeSiblingsUnder(List<Activity> producers, Activity application)
    {
        producers.Should().HaveCount(3);
        producers.Select(producer => (producer.TraceId, producer.ParentSpanId)).Should().AllBeEquivalentTo(
            (application.TraceId, application.SpanId), "every producer span of the call is a child of the caller's activity");
        producers.Select(producer => producer.SpanId).Should().OnlyHaveUniqueItems();
        producers.Select(producer => producer.ParentSpanId).Should().NotIntersectWith(
            producers.Select(producer => producer.SpanId), "no producer span of the call is the parent of another");
    }
}
