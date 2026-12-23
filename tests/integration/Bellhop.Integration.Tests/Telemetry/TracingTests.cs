using System.Diagnostics;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Bellhop.Tests.Jobs;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// The spans of the "Bellhop" activity source, read with a hand-written ActivityListener, on worker hosts over the
/// in-memory store with fake clocks: a producer span at enqueue and schedule, a consumer span at each execution, and the
/// trace context the job stores between them.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class TracingTests
{
    private const string _schemaUrl = "https://opentelemetry.io/schemas/1.44.0";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task EnqueueAndExecution_EachEmitASpanFromTheBellhopSource_WithNothingButTheCoreRegistered()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the job's execution span ended");

        var producer = spans.ProducerOf(id);
        (producer.Kind, producer.DisplayName, producer.Source.Name, producer.Status).Should().Be(
            (ActivityKind.Producer, "enqueue default", "Bellhop", ActivityStatusCode.Unset));
        producer.Source.TelemetrySchemaUrl.Should().Be(_schemaUrl, "the spans follow the messaging conventions of this version");
        Tags(producer).Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["messaging.system"] = "bellhop",
            ["messaging.operation.name"] = "enqueue",
            ["messaging.operation.type"] = "send",
            ["messaging.destination.name"] = "default",
            ["messaging.message.id"] = id.Value,
            ["bellhop.job.name"] = "PlainJob",
        });
        producer.ParentSpanId.Should().Be(default(ActivitySpanId), "the enqueue was made outside any span");

        var execution = spans.ExecutionsOf(id).Single();
        (execution.Kind, execution.DisplayName, execution.Source.Name, execution.Status).Should().Be(
            (ActivityKind.Consumer, "process default", "Bellhop", ActivityStatusCode.Unset));
        Tags(execution).Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["messaging.system"] = "bellhop",
            ["messaging.operation.name"] = "process",
            ["messaging.operation.type"] = "process",
            ["messaging.destination.name"] = "default",
            ["messaging.message.id"] = id.Value,
            ["bellhop.job.name"] = "PlainJob",
            ["bellhop.job.attempt"] = 1,
        });
        ShouldReference(execution, producer);
        store.Job(id).TraceParent.Should().Be(producer.Id, "the job stores its producer span's context");
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task AnEnqueueRefusedAsADuplicate_FailsItsProducerSpan_WhichNamesTheHolder()
    {
        using var spans = new RecordingActivityListener();
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var holder = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;

        var refused = () => node.Client.EnqueueAsync(
            new PlainJob("ada", 1), new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = DuplicatePolicy.Error }, Ct);
        await refused.Should().ThrowAsync<DuplicateJobException>();

        spans.Stopped.Where(a => a.Source.Name == "Bellhop" && Equals(a.GetTagItem("messaging.message.id"), holder.Value))
            .Select(a => (a.Kind, a.Status)).Should().Equal([(ActivityKind.Producer, ActivityStatusCode.Unset), (ActivityKind.Producer, ActivityStatusCode.Error)]);
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task EnqueueMadeInsideAnApplicationSpan_IsItsChild_AndTheExecutionJoinsThatTrace()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        JobId id;
        ActivityContext request;
        using (var application = RecordingActivityListener.Application.StartActivity("POST /signups")!)
        {
            request = application.Context;
            id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        }

        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the job's execution span ended");

        var producer = spans.ProducerOf(id);
        (producer.TraceId, producer.ParentSpanId).Should().Be((request.TraceId, request.SpanId));
        ShouldReference(spans.ExecutionsOf(id).Single(), producer);
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task ScheduleCall_EmitsAScheduleSpan_AndTheExecutionOnceTheJobIsDueReferencesIt()
    {
        using var spans = new RecordingActivityListener();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWorker(o => o.Queues = ["mail"]));

        var id = (await node.Client.ScheduleAsync(new PlainJob("ada", 1), TimeSpan.FromMinutes(5), new EnqueueOptions { Queue = "mail" }, Ct)).JobId;
        var producer = spans.ProducerOf(id);
        (producer.Kind, producer.DisplayName).Should().Be((ActivityKind.Producer, "schedule mail"));
        (producer.GetTagItem("messaging.operation.name"), producer.GetTagItem("messaging.operation.type")).Should().Be(("schedule", "send"));

        storeClock.Now = JobNode.Start.AddMinutes(5);
        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the scheduled job ran once due");

        spans.Of(id).Count(a => a.Kind == ActivityKind.Producer).Should().Be(1, "the promotion makes no span of its own");
        ShouldReference(spans.ExecutionsOf(id).Single(), producer);
    }

    [Fact]
    [Trait("Req", "REQ-154")]
    [Trait("Req", "NFR-54")]
    public async Task JobEnqueuedByARunningHandler_HasItsProducerSpanInTheRunningJobsExecution_AndItsOwnExecutionReferencesThatSpan()
    {
        using var spans = new RecordingActivityListener();
        var spawned = new SpawnLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSpawnJobs(spawned));

        var parent = (await node.Client.EnqueueAsync(new SpawnJob(1, [SpawnHow.Enqueue, SpawnHow.EnqueueFromTaskRun]), ct: Ct)).JobId;
        await node.RunUntilAsync(
            () => spawned.Children.Count == 2 && spawned.Children.All(c => spans.ExecutionsOf(c.Id).Count == 1), "both children ran");

        var parentExecution = spans.ExecutionsOf(parent).Single();
        spawned.Contexts[1].TraceContext.SpanId.Should().Be(parentExecution.SpanId, "a running job's context is its execution span");
        foreach (var (_, child) in spawned.Children)
        {
            var childProducer = spans.ProducerOf(child);
            (childProducer.TraceId, childProducer.ParentSpanId).Should().Be(
                (parentExecution.TraceId, parentExecution.SpanId), "the enqueue was made during the parent's execution");
            ShouldReference(spans.ExecutionsOf(child).Single(), childProducer);
            store.Job(child).ParentId.Should().Be(parent);
        }
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task FailedAttempts_MarkTheirExecutionSpansFailed_WithTheExceptionTypeAlone_AndBothReferenceTheOneEnqueueSpan()
    {
        using var spans = new RecordingActivityListener();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()));
        storeClock.Source = node.Clock;
        await node.Host.StartAsync(Ct);

        var id = (await node.Client.EnqueueAsync(
            new FailingJob(), new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 2, "both attempts ran");

        store.Inner.Job(id).State.Should().Be(JobState.DeadLettered);
        var producer = spans.ProducerOf(id);
        spans.ExecutionsOf(id).Select(a => a.GetTagItem("bellhop.job.attempt")).Should().Equal(1, 2);
        foreach (var execution in spans.ExecutionsOf(id))
        {
            (execution.Status, execution.StatusDescription).Should().Be((ActivityStatusCode.Error, (string?)null), "an exception's message may quote job data");
            execution.GetTagItem("error.type").Should().Be("System.InvalidOperationException");
            execution.Events.Should().BeEmpty("no exception event, whose message and stack trace may quote job data");
            ShouldReference(execution, producer);
        }
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    public async Task TimedOutAttempt_MarksItsExecutionSpanFailedWithATimeout()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<TokenJob, TokenJobHandler>());

        var id = (await node.Client.EnqueueAsync(new TokenJob(), new EnqueueOptions { MaxAttempts = 1, Timeout = TimeSpan.FromSeconds(2) }, Ct)).JobId;
        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the attempt timed out");

        var execution = spans.ExecutionsOf(id).Single();
        (execution.Status, execution.GetTagItem("error.type")).Should().Be((ActivityStatusCode.Error, "System.TimeoutException"));
        store.Job(id).State.Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    public async Task CancelledRun_WhoseHandlerHonouredTheRequest_IsNotAFailedSpan()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<TokenJob, TokenJobHandler>());

        var id = (await node.Client.EnqueueAsync(new TokenJob(), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Processing, "the handler runs");
        await node.Client.CancelAsync(id, Ct);
        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the run ended cancelled");

        store.Job(id).State.Should().Be(JobState.Cancelled);
        var execution = spans.ExecutionsOf(id).Single();
        (execution.Status, execution.GetTagItem("error.type")).Should().Be((ActivityStatusCode.Unset, (object?)null));
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "REQ-154")]
    public async Task WithNothingListeningToBellhop_AJobStoresTheCallersOwnSpan_SoNoProducerSpanWasMade()
    {
        using var applicationOnly = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RecordingActivityListener.ApplicationSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(applicationOnly);
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        JobId inside;
        Activity application;
        using (application = RecordingActivityListener.Application.StartActivity("POST /signups")!)
        {
            inside = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        }

        var outside = (await node.Client.EnqueueAsync(new PlainJob("bob", 2), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(inside).State == JobState.Succeeded && store.Job(outside).State == JobState.Succeeded, "both jobs ran");

        store.Job(inside).TraceParent.Should().Be(
            application.Id, "no producer span was made, so the job stores the caller's span");
        store.Job(outside).TraceParent.Should().BeNull("there was no trace to carry");
    }

    [Theory]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallersTraceStateThatNoStoreCanKeep_IsLeftOut_AndTheJobIsStillCreatedInItsTrace(bool listening)
    {
        using var spans = listening ? new RecordingActivityListener() : null;
        using var applicationOnly = listening ? null : new ActivityListener
        {
            ShouldListenTo = source => source.Name == RecordingActivityListener.ApplicationSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        if (applicationOnly is not null)
        {
            ActivitySource.AddActivityListener(applicationOnly);
        }

        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        JobId id;
        ActivityTraceId trace;
        using (var application = RecordingActivityListener.Application.StartActivity("POST /signups")!)
        {
            application.TraceStateString = "vendor=café";
            trace = application.TraceId;
            id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        }

        var job = store.Job(id);
        job.TraceParent.Should().Contain(trace.ToHexString());
        job.TraceState.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    public async Task JobThatStoredNoTraceContext_RunsInATraceOfItsOwn_NotInTheSpanThatStartedTheHost()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{\"To\":\"ada\",\"Count\":1}", "default"), "test", Ct)).JobId;
        await using var node = JobNode.Create(store, worker: true);
        ActivityTraceId startup;
        using (var starting = RecordingActivityListener.Application.StartActivity("application startup")!)
        {
            startup = starting.TraceId;
            await node.Host.StartAsync(Ct);
        }

        await node.RunUntilAsync(() => spans.ExecutionsOf(id).Count == 1, "the job ran");

        var execution = spans.ExecutionsOf(id).Single();
        (execution.ParentSpanId, execution.Links.Count()).Should().Be((default(ActivitySpanId), 0));
        execution.TraceId.Should().NotBe(startup, "the worker's loops began inside the startup span, but a run is not part of it");
    }

    [Fact]
    [Trait("Req", "NFR-54")]
    [Trait("Req", "REQ-154")]
    public async Task WithNothingListeningToBellhop_AHandlersChildOfAJobWithNoTrace_StoresNoneEither_NotTheSpanThatStartedTheHost()
    {
        using var applicationOnly = ApplicationOnlyListener();
        var spawned = new SpawnLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await store.CreateJobAsync(
            new NewJob("SpawnJob", JsonSerializer.Serialize(new SpawnJob(1, [SpawnHow.Enqueue])), "default"), "test", Ct);
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddSpawnJobs(spawned));
        using (RecordingActivityListener.Application.StartActivity("application startup"))
        {
            await node.Host.StartAsync(Ct);
        }

        await node.RunUntilAsync(() => spawned.Children.Count == 1, "the handler enqueued its child");

        store.Job(spawned.Children.Single().Id).TraceParent.Should().BeNull("the running job had no trace to carry");
        spawned.Contexts[1].TraceContext.Should().Be(default(ActivityContext));
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-54")]
    public async Task SpansASamplerDrops_AreNotMade_AndTheJobAndItsHandlersChildrenCarryTheCallersTraceInstead()
    {
        using var dropping = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Bellhop" or RecordingActivityListener.ApplicationSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Source.Name == "Bellhop" ? ActivitySamplingResult.None : ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(dropping);
        var spawned = new SpawnLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSpawnJobs(spawned));

        JobId parent;
        Activity application;
        using (application = RecordingActivityListener.Application.StartActivity("POST /imports")!)
        {
            parent = (await node.Client.EnqueueAsync(new SpawnJob(1, [SpawnHow.Enqueue]), ct: Ct)).JobId;
        }

        await node.RunUntilAsync(() => spawned.Children.Count == 1, "the handler enqueued its child");

        var callers = application.Id;
        store.Job(parent).TraceParent.Should().Be(callers);
        store.Job(spawned.Children.Single().Id).TraceParent.Should().Be(callers, "the running job's stored context is carried over");
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    public async Task ListenerThatThrowsAtEverySpan_IsLoggedOnce_AndJobsAreEnqueuedAndRunAsWithoutIt()
    {
        using var throwing = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Bellhop",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => throw new InvalidOperationException("the listener is broken"),
            ActivityStopped = _ => throw new InvalidOperationException("the listener is broken"),
        };
        ActivitySource.AddActivityListener(throwing);
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        var ids = new List<JobId>();
        for (var number = 0; number < 3; number++)
        {
            ids.Add((await node.Client.EnqueueAsync(new PlainJob("ada", number), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job ran");

        var warning = node.Logged("TelemetryListenerFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((2160, LogLevel.Warning));
        node.Logged("TelemetryListenerStillFailing").Should().NotBeEmpty().And.OnlyContain(e => e.EventId.Id == 2161 && e.Level == LogLevel.Debug);
        node.Logged("JobRunFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    public async Task TwoBellhopInstancesInOneProcess_EmitFromSourcesOfTheirOwn()
    {
        using var spans = new RecordingActivityListener();
        var (storeA, storeB) = (new InMemoryJobStore(new ManualClock(JobNode.Start)), new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var first = await JobNode.StartAsync(storeA);
        await using var second = await JobNode.StartAsync(storeB);

        var a = (await first.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        var b = (await second.Client.EnqueueAsync(new PlainJob("bob", 2), ct: Ct)).JobId;

        // Both stores number their jobs alike, so each span is found by the context its job stored.
        Activity StoredSpan(IJobStore store, JobId id) => spans.Stopped.Single(s => store.Job(id).TraceParent!.Contains(s.SpanId.ToHexString(), StringComparison.Ordinal));
        var (fromFirst, fromSecond) = (StoredSpan(storeA, a).Source, StoredSpan(storeB, b).Source);
        fromFirst.Name.Should().Be(fromSecond.Name);
        fromFirst.Should().NotBeSameAs(fromSecond, "each instance owns its source, so a listener can tell them apart");
    }

    private static ActivityListener ApplicationOnlyListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RecordingActivityListener.ApplicationSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static Dictionary<string, object?> Tags(Activity activity) => activity.TagObjects.ToDictionary(t => t.Key, t => t.Value);

    /// <summary>The execution is the producer span's child, in its trace, and links to it.</summary>
    private static void ShouldReference(Activity execution, Activity producer)
    {
        (execution.TraceId, execution.ParentSpanId).Should().Be((producer.TraceId, producer.SpanId));
        execution.Links.Select(l => (l.Context.TraceId, l.Context.SpanId)).Should().Equal([(producer.TraceId, producer.SpanId)]);
    }
}
