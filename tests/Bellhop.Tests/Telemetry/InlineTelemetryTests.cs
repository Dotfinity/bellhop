using System.Diagnostics;
using System.Diagnostics.Metrics;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// A job run in the caller's call, by Inline execution's enqueue or by the test harness's drain, is traced and measured as
/// a worker's run is. Hosts without the worker over the in-memory store, with fake clocks.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class InlineTelemetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-54")]
    [Trait("Req", "TECH-97")]
    public async Task InlineEnqueue_EmitsTheProducerSpanInTheCallersTrace_AndAnExecutionSpanThatIsItsChildAndLinksToIt()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution());

        JobId id;
        Activity request;
        using (request = RecordingActivityListener.Application.StartActivity("POST /signups")!)
        {
            id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
            Activity.Current.Should().BeSameAs(request, "the caller's span is current again once the call returns");
        }

        var producer = spans.ProducerOf(id);
        (producer.TraceId, producer.ParentSpanId).Should().Be((request.TraceId, request.SpanId));
        var execution = spans.ExecutionsOf(id).Should().ContainSingle("the job ran in the call").Subject;
        (execution.Kind, execution.TraceId, execution.ParentSpanId).Should().Be((ActivityKind.Consumer, producer.TraceId, producer.SpanId));
        execution.Links.Select(l => l.Context.SpanId).Should().Equal(producer.SpanId);
        execution.Status.Should().Be(ActivityStatusCode.Unset);
        store.Job(id).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-55")]
    public async Task InlineRunThatFails_IsAFailedSpan_AndIsCountedAsAWorkersFailedAndDeadLetteredRun()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, configure: b => b.EnableInlineExecution().AddWaitJobs(new WaitGate()));
        using var metrics = new RecordingMeterListener(node.Host.Services.GetRequiredService<IMeterFactory>());
        await node.Host.StartAsync(Ct);

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new FailingJob(), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();
        await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct);

        var failed = spans.Stopped.Single(a => a.Kind == ActivityKind.Consumer && Equals(a.GetTagItem("bellhop.job.name"), "FailingJob"));
        (failed.Status, failed.GetTagItem("error.type")).Should().Be((ActivityStatusCode.Error, "System.InvalidOperationException"));
        bool Failing(RecordedMeasurement m) => Equals(m.Tag("bellhop.job.name"), "FailingJob");
        (metrics.Sum("bellhop.jobs.enqueued"), metrics.Sum("bellhop.jobs.started"), metrics.Sum("bellhop.jobs.succeeded")).Should().Be((2, 2, 1));
        (metrics.Sum("bellhop.jobs.failed", Failing), metrics.Sum("bellhop.jobs.dead_lettered", Failing), metrics.Sum("bellhop.jobs.retried")).Should().Be((1, 1, 0));
        metrics.Of("bellhop.jobs.execution.duration").Should().HaveCount(2);
        metrics.Of("bellhop.jobs.scheduling_lag").Should().HaveCount(2).And.OnlyContain(m => m.Value == 0, "the job is claimed as it is created");
        metrics.Collect().Where(m => m.Instrument == "bellhop.workers.active").Should().BeEmpty("an inline run holds no worker slot");
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    [Trait("Req", "NFR-54")]
    public async Task ARunWithRetries_AsTheHarnessDrainsIt_CountsTheRetry_AndBothExecutionsReferenceTheEnqueueSpan()
    {
        using var spans = new RecordingActivityListener();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = JobNode.Create(store, configure: b => b.EnableInlineExecution().AddWaitJobs(new WaitGate()));
        using var metrics = new RecordingMeterListener(node.Host.Services.GetRequiredService<IMeterFactory>());
        await node.Host.StartAsync(Ct);
        var runner = node.Host.Services.GetRequiredService<InlineRunner>();
        var id = (await node.Client.ScheduleAsync(
            new FailingJob(), TimeSpan.Zero, new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        var claim = new JobClaim(node.Id, ["default"], ["FailingJob"], TimeSpan.FromMinutes(1));

        (await runner.RunAsync(node.Store, (await node.Store.ClaimJobAsync(claim, Ct))!, retry: true, Ct)).Should().NotBeNull();
        storeClock.Now += TimeSpan.FromMinutes(1);
        (await node.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), node.Id, Ct)).Promoted.Should().Equal([id], "the retry, jittered, is due within a minute");
        (await runner.RunAsync(node.Store, (await node.Store.ClaimJobAsync(claim, Ct))!, retry: true, Ct)).Should().NotBeNull();

        (metrics.Sum("bellhop.jobs.started"), metrics.Sum("bellhop.jobs.failed"), metrics.Sum("bellhop.jobs.retried"), metrics.Sum("bellhop.jobs.dead_lettered"))
            .Should().Be((2, 2, 1, 1));
        var producer = spans.ProducerOf(id);
        spans.ExecutionsOf(id).Should().HaveCount(2).And.OnlyContain(a => a.ParentSpanId == producer.SpanId && a.TraceId == producer.TraceId);
    }
}
