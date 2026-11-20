using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// Tracing coverage, measured with the OpenTelemetry SDK listening to "Bellhop" and its in-memory exporter: every execution span
/// references its job's enqueue span, by the trace context stored on the job, whether the job runs on the node that
/// enqueued it or on another, and however many times it runs. Hosts over one in-memory store, with fake clocks.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class TraceLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-54")]
    [Trait("Req", "TECH-97")]
    public async Task EveryExecutionSpan_ReferencesItsJobsEnqueueSpan_OnTheNodeThatEnqueuedItAndOnAnother()
    {
        var exported = new ExportedSpans();
        using var tracing = Tracing(exported);
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(store, worker: true);
        await using var client = await JobNode.StartAsync(store);

        var ids = new List<JobId>();
        for (var number = 0; number < 10; number++)
        {
            using var request = RecordingActivityListener.Application.StartActivity($"request {number}");
            ids.Add((await (number % 2 == 0 ? worker : client).Client.EnqueueAsync(new PlainJob("ada", number), ct: Ct)).JobId);
        }

        await worker.RunUntilAsync(() => ids.All(id => exported.ExecutionsOf(id).Count == 1), "every job's execution span was exported");

        foreach (var id in ids)
        {
            var producer = exported.ProducersOf(id).Should().ContainSingle().Subject;
            ShouldReference(exported.ExecutionsOf(id).Single(), producer);
            store.Job(id).TraceParent.Should().Be($"00-{producer.TraceId}-{producer.SpanId}-01");
        }
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task RetriedJob_ReferencesTheSameEnqueueSpanFromEveryExecution()
    {
        var exported = new ExportedSpans();
        using var tracing = Tracing(exported);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()));
        storeClock.Source = node.Clock;
        await node.Host.StartAsync(Ct);

        var id = (await node.Client.EnqueueAsync(
            new FailingJob(), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await node.RunUntilAsync(() => exported.ExecutionsOf(id).Count == 3, "all three attempts were exported");

        var producer = exported.ProducersOf(id).Should().ContainSingle().Subject;
        exported.ExecutionsOf(id).Should().AllSatisfy(execution => ShouldReference(execution, producer));
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task JobRecoveredOnceItsLeaseExpired_RunsAgainOnAnotherNode_UnderTheSameEnqueueSpan()
    {
        var exported = new ExportedSpans();
        using var tracing = Tracing(exported);
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB) = (new WaitGate(), new WaitGate());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gateA));
        try
        {
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");
            var leaseEnd = shared.Job(id).LeaseExpiresAt!.Value;
            a.Store.CutOff(new IOException("node A is cut off"));

            await using var b = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gateB));
            storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => gateB.Running == 1, "node B started the job again");
            gateB.Release(1);
            await b.RunUntilAsync(() => exported.ExecutionsOf(id).Count == 1, "node B's run was exported");

            // Node A comes back: its renewal and then its success are refused, and its run ends.
            a.Store.CutOff(null);
            await a.RunUntilAsync(() => a.Logged("LeaseRenewalRefused").Count == 1, "node A's renewal was refused", a.LeaseDuration / 3);
            gateA.Release(1);
            await a.RunUntilAsync(() => exported.ExecutionsOf(id).Count == 2, "node A's run was exported", a.LeaseDuration / 3);

            var producer = exported.ProducersOf(id).Should().ContainSingle().Subject;
            exported.ExecutionsOf(id).Should().AllSatisfy(execution => ShouldReference(execution, producer));
            shared.Job(id).State.Should().Be(JobState.Succeeded);
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task JobHandedBackAtShutdown_RunsAgainOnAnotherNode_UnderTheSameEnqueueSpan()
    {
        var exported = new ExportedSpans();
        using var tracing = Tracing(exported);
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (gateA, gateB) = (new WaitGate(), new WaitGate());
        await using var a = JobNode.Create(
            shared, worker: true, configure: b => b.AddWaitJobs(gateA), configuration: ShutdownTesting.ShutdownTimeout(5), recordTimers: true);
        try
        {
            await a.Host.StartAsync(Ct);
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");

            var (stop, stoppedAt) = await a.BeginStopAsync();
            await a.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await stop.StoppedAsync();
            shared.Job(id).State.Should().Be(JobState.Enqueued, "node A handed the job back");
            gateA.Release(1);
            await Eventually.Async(() => exported.ExecutionsOf(id).Count == 1, "node A's run was exported");

            await using var b = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gateB));
            gateB.Release(1);
            await b.RunUntilAsync(() => exported.ExecutionsOf(id).Count == 2, "node B's run was exported");

            var producer = exported.ProducersOf(id).Should().ContainSingle().Subject;
            exported.ExecutionsOf(id).Should().AllSatisfy(execution => ShouldReference(execution, producer));
            shared.Job(id).State.Should().Be(JobState.Succeeded);
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    private static TracerProvider Tracing(ExportedSpans exported) =>
        Sdk.CreateTracerProviderBuilder()
            .AddSource("Bellhop", RecordingActivityListener.ApplicationSource)
            .AddInMemoryExporter(exported)
            .Build();

    private static void ShouldReference(Activity execution, Activity producer)
    {
        (execution.TraceId, execution.ParentSpanId).Should().Be((producer.TraceId, producer.SpanId), "the execution is the enqueue span's child");
        execution.Links.Select(l => (l.Context.TraceId, l.Context.SpanId)).Should().Equal([(producer.TraceId, producer.SpanId)], "and links to it");
    }
}
