using System.Diagnostics.Metrics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// The instruments of the "Bellhop" meter, read with a hand-written MeterListener scoped to one host's meter factory, on
/// hosts over the in-memory store with fake clocks.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class MetricsTests
{
    private const string _enqueued = "bellhop.jobs.enqueued";
    private const string _started = "bellhop.jobs.started";
    private const string _succeeded = "bellhop.jobs.succeeded";
    private const string _failed = "bellhop.jobs.failed";
    private const string _retried = "bellhop.jobs.retried";
    private const string _deadLettered = "bellhop.jobs.dead_lettered";
    private const string _interrupted = "bellhop.jobs.interrupted";
    private const string _removed = "bellhop.jobs.removed";
    private const string _duration = "bellhop.jobs.execution.duration";
    private const string _schedulingLag = "bellhop.jobs.scheduling_lag";
    private const string _queueDepth = "bellhop.queue.depth";
    private const string _activeWorkers = "bellhop.workers.active";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-55")]
    [Trait("Req", "TECH-98")]
    public async Task TheBellhopMeter_PublishesTheElevenInstrumentsNfr55Lists_EachOfItsKind_WithNothingButTheCoreRegistered()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true);
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => metrics.Sum(_succeeded) == 1, "the job's success was counted");

        var kinds = metrics.Instruments.ToDictionary(i => i.Key, i => i.Value.GetType().GetGenericTypeDefinition());
        kinds.Should().Contain(new Dictionary<string, Type>
        {
            [_enqueued] = typeof(Counter<>),
            [_started] = typeof(Counter<>),
            [_succeeded] = typeof(Counter<>),
            [_failed] = typeof(Counter<>),
            [_retried] = typeof(Counter<>),
            [_deadLettered] = typeof(Counter<>),
            [_interrupted] = typeof(Counter<>),
            [_duration] = typeof(Histogram<>),
            [_schedulingLag] = typeof(Histogram<>),
            [_queueDepth] = typeof(ObservableGauge<>),
            [_activeWorkers] = typeof(ObservableGauge<>),
        });
        kinds.Keys.Except([_enqueued, _started, _succeeded, _failed, _retried, _deadLettered, _interrupted, _duration, _schedulingLag, _queueDepth, _activeWorkers])
            .Should().Equal([_removed, "bellhop.notifications.failed"], "the only other instruments count retention's removals and failed notification deliveries");
        var meter = metrics.Instruments[_started].Meter;
        meter.TelemetrySchemaUrl.Should().Be("https://opentelemetry.io/schemas/1.44.0");
        (metrics.Instruments[_duration].Unit, metrics.Instruments[_schedulingLag].Unit, metrics.Instruments[_started].Unit).Should().Be(("s", "s", "{job}"));

        (metrics.Sum(_enqueued), metrics.Sum(_started), metrics.Sum(_succeeded)).Should().Be((1, 1, 1));
        metrics.Of(_started).Single().Tags.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["messaging.destination.name"] = "default", ["bellhop.job.name"] = "PlainJob" },
            "a measurement names the queue and the job, never the job's id or data");
        metrics.Of(_duration).Should().ContainSingle();
        store.Job(id).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task SucceededRetriedAndDeadLetteredJobs_AreEachCountedOnce_AndEveryFailedAttemptByItsExceptionType()
    {
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()));
        storeClock.Source = node.Clock;
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);

        var plain = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        var failing = (await node.Client.EnqueueAsync(
            new FailingJob(), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await node.RunUntilAsync(
            () => store.Inner.Job(plain).State == JobState.Succeeded && store.Inner.Job(failing).State == JobState.DeadLettered && metrics.Sum(_deadLettered) == 1,
            "both jobs ended");

        bool Failing(RecordedMeasurement m) => Equals(m.Tag("bellhop.job.name"), "FailingJob");
        (metrics.Sum(_enqueued), metrics.Sum(_started), metrics.Sum(_succeeded)).Should().Be((2, 4, 1), "each attempt is a start");
        (metrics.Sum(_failed, Failing), metrics.Sum(_retried, Failing), metrics.Sum(_deadLettered, Failing)).Should().Be((3, 2, 1));
        metrics.Of(_failed).Should().OnlyContain(m => Equals(m.Tag("error.type"), "System.InvalidOperationException"));
        metrics.Sum(_interrupted).Should().Be(0);
        metrics.Of(_duration).Where(Failing).Should().HaveCount(3).And.OnlyContain(m => Equals(m.Tag("error.type"), "System.InvalidOperationException"));
        metrics.Of(_duration).Where(m => !Failing(m)).Should().ContainSingle().Which.Tag("error.type").Should().BeNull();
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task TimedOutAttempt_IsAFailureByItsTimeout_AndACancelledRunIsNeitherAFailureNorASuccess()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddJob<TokenJob, TokenJobHandler>());
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);

        var timedOut = (await node.Client.EnqueueAsync(new TokenJob(), new EnqueueOptions { MaxAttempts = 1, Timeout = TimeSpan.FromSeconds(2) }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(timedOut).State == JobState.DeadLettered && metrics.Sum(_deadLettered) == 1, "the attempt timed out");
        var cancelled = (await node.Client.EnqueueAsync(new TokenJob(), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(cancelled).State == JobState.Processing, "the second job runs");
        await node.Client.CancelAsync(cancelled, Ct);
        await node.RunUntilAsync(() => store.Job(cancelled).State == JobState.Cancelled && metrics.Of(_duration).Count == 2, "the run ended cancelled");

        metrics.Of(_failed).Should().ContainSingle().Which.Tag("error.type").Should().Be("System.TimeoutException");
        (metrics.Sum(_started), metrics.Sum(_succeeded), metrics.Sum(_retried)).Should().Be((2, 0, 0));
        metrics.Of(_duration).Select(m => m.Tag("error.type")).Should().BeEquivalentTo(new object?[] { "System.TimeoutException", null });
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task JobRecoveredOnceItsLeaseExpired_IsCountedInterrupted_ByTheNodeThatRecoveredIt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB) = (new WaitGate(), new WaitGate());
        await using var a = JobNode.Create(shared, worker: true, configure: b => b.AddWaitJobs(gateA));
        await using var b = JobNode.Create(shared, worker: true, configure: c => c.AddWaitJobs(gateB));
        using var metricsA = new RecordingMeterListener(Scope(a));
        using var metricsB = new RecordingMeterListener(Scope(b));
        try
        {
            await a.Host.StartAsync(Ct);
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { MaxAttempts = 2 }, Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");
            a.Store.CutOff(new IOException("node A is cut off"));

            await b.Host.StartAsync(Ct);
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => gateB.Running == 1, "node B started the job again");
            gateB.Release(1);
            await b.RunUntilAsync(() => metricsB.Sum(_succeeded) == 1, "node B's run succeeded");

            (metricsB.Sum(_interrupted), metricsB.Sum(_started), metricsB.Sum(_deadLettered)).Should().Be((1, 1, 0));
            (metricsA.Sum(_interrupted), metricsA.Sum(_started), metricsA.Sum(_enqueued)).Should().Be((0, 1, 1), "node A only enqueued and started the job");
            metricsB.Of(_interrupted).Single().Tags.Should().BeEquivalentTo(
                new Dictionary<string, object?> { ["messaging.destination.name"] = "default", ["bellhop.job.name"] = "WaitJob" });
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task JobAtItsLastAttemptWhoseLeaseExpired_IsCountedInterruptedAndDeadLettered()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB) = (new WaitGate(), new WaitGate());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gateA));
        await using var b = JobNode.Create(shared, worker: true, configure: c => c.AddWaitJobs(gateB));
        using var metricsB = new RecordingMeterListener(Scope(b));
        try
        {
            var id = (await a.Client.EnqueueAsync(new WaitJob(1), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A started the job");
            a.Store.CutOff(new IOException("node A is cut off"));

            await b.Host.StartAsync(Ct);
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => shared.Job(id).State == JobState.DeadLettered && metricsB.Sum(_deadLettered) == 1, "node B dead-lettered the job");

            (metricsB.Sum(_interrupted), metricsB.Sum(_deadLettered), metricsB.Sum(_failed)).Should().Be((1, 1, 0), "no handler failed");
        }
        finally
        {
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task JobHandedBackAtShutdown_IsCountedInterrupted_ByTheNodeThatHandedItBack()
    {
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var gate = new WaitGate();
        await using var node = JobNode.Create(
            shared, worker: true, configure: b => b.AddWaitJobs(gate), configuration: ShutdownTesting.ShutdownTimeout(5), recordTimers: true);
        using var metrics = new RecordingMeterListener(Scope(node));
        try
        {
            await node.Host.StartAsync(Ct);
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the job runs");

            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await stop.StoppedAsync();

            shared.Job(id).State.Should().Be(JobState.Enqueued);
            (metrics.Sum(_interrupted), metrics.Sum(_failed), metrics.Sum(_succeeded)).Should().Be((1, 0, 0));
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepth_ReportsEachQueueApart_ReadingTheStoreAtMostOncePerPollIntervalHoweverOftenItIsCollected()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store);
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);
        foreach (var queue in new[] { "mail", "mail", "mail", "reports" })
        {
            await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Queue = queue }, Ct);
        }

        await Eventually.Async(() => Depths(metrics.Collect()).Count > 0, "the first collection's read came back");

        Depths(metrics.Collect()).Should().BeEquivalentTo(new Dictionary<string, double> { ["mail"] = 3, ["reports"] = 1 });
        for (var i = 0; i < 5; i++)
        {
            metrics.Collect();
        }

        node.Store.QueueDepthCalls.Should().Be(1, "within one PollInterval every collection reports the depths read once");

        await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Queue = "reports" }, Ct);
        node.Clock.Advance(node.PollInterval);
        metrics.Collect();
        await Eventually.Async(() => Depths(metrics.Collect()).GetValueOrDefault("reports") == 2, "the next read came back");
        node.Store.QueueDepthCalls.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepth_WithMoreQueuesThanOneReadReturns_ReportsEveryQueue_AndNoneForASettingAlone()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await store.SetQueuePausedAsync("paused-only", true, Ct);
        await using var node = JobNode.Create(store);
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);
        await store.CreateJobsAsync([.. Enumerable.Range(0, 1000).Select(i => new NewJob("PlainJob", "{}", $"q{i:D4}"))], "client", Ct);
        for (var i = 0; i < 2; i++)
        {
            // Through the client, which waits for the node to start: a collection before that reads nothing.
            await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Queue = "q1000" }, Ct);
        }

        await Eventually.Async(() => Depths(metrics.Collect()).Count > 0, "the first collection's read came back");

        var depths = Depths(metrics.Collect());
        (depths.Count, depths["q0000"], depths["q1000"], depths.ContainsKey("paused-only")).Should().Be((1001, 1, 2, false));
        node.Store.QueueDepthCalls.Should().Be(2, "1000 queues are one page");
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepth_IsZeroForAnEmptyQueueTheWorkerClaimsFrom_AndActiveWorkersCountsTheJobsItRunsNow()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Queues = ["default", "mail"]));
        using var metrics = new RecordingMeterListener(Scope(node));
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => Depths(metrics.Collect()).Count == 2, "the depths were read");
            Workers(metrics.Collect()).Should().Be(0);
            Depths(metrics.Collect()).Should().BeEquivalentTo(new Dictionary<string, double> { ["default"] = 0, ["mail"] = 0 });

            for (var number = 1; number <= 3; number++)
            {
                await node.Client.EnqueueAsync(new WaitJob(number), ct: Ct);
            }

            await node.RunUntilAsync(() => gate.Running == 3, "three jobs run");
            Workers(metrics.Collect()).Should().Be(3);

            gate.ReleaseAll();
            await node.RunUntilAsync(() => Workers(metrics.Collect()) == 0, "the runs ended");
            metrics.Sum(_succeeded).Should().Be(3);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepthReadThatFails_IsLogged_AndTheGaugeKeepsReportingTheDepthsItReadLast()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store);
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);
        await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct);
        metrics.Collect();
        await Eventually.Async(() => Depths(metrics.Collect()).Count == 1, "the depths were read");

        node.Store.QueueDepthFailure = new IOException("the store is down");
        node.Clock.Advance(node.PollInterval);
        metrics.Collect();
        await Eventually.Async(() => node.Logged("QueueDepthReadFailed").Count == 1, "the failed read was logged");

        var failed = node.Logged("QueueDepthReadFailed").Single();
        (failed.EventId.Id, failed.Level, failed.Exception).Should().Be((1032, LogLevel.Warning, node.Store.QueueDepthFailure));
        Depths(metrics.Collect()).Should().BeEquivalentTo(new Dictionary<string, double> { ["default"] = 1 });

        node.Store.QueueDepthFailure = null;
        node.Clock.Advance(node.PollInterval);
        metrics.Collect();
        await Eventually.Async(() => node.Logged("QueueDepthReadRecovered").Count == 1, "the recovery was logged");
        node.Logged("QueueDepthReadRecovered").Single().EventId.Id.Should().Be(1034);
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepth_ReportsNothing_UntilAReadHasComeBack_RatherThanAnEmptyQueue()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, claims: false);
        node.Store.QueueDepthFailure = new IOException("the store is down");
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);

        metrics.Collect();
        await Eventually.Async(() => node.Logged("QueueDepthReadFailed").Count == 1, "the read failed");

        Depths(metrics.Collect()).Should().BeEmpty("the worker's queue might hold a backlog: no depth is known yet");
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    [Trait("Req", "TECH-98")]
    public async Task MeterListenerThatThrowsAtEveryMeasurement_IsLoggedOnce_AndJobsRunAsWithoutIt()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true);
        var scope = Scope(node);
        using var throwing = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, scope))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        throwing.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("the listener is broken"));
        throwing.SetMeasurementEventCallback<double>((_, _, _, _) => throw new InvalidOperationException("the listener is broken"));
        throwing.Start();
        await node.Host.StartAsync(Ct);

        var ids = new List<JobId>();
        for (var number = 0; number < 3; number++)
        {
            ids.Add((await node.Client.EnqueueAsync(new PlainJob("ada", number), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job ran");

        node.Logged("TelemetryListenerFailed").Should().ContainSingle().Which.Message.Should().Contain("bellhop.jobs.enqueued");
        node.Logged("TelemetryListenerStillFailing").Should().NotBeEmpty();
        node.Logged("JobRunFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    [Trait("Req", "TECH-98")]
    public async Task WithNothingCollectingTheGauges_ANodeNeverReadsTheQueueDepths()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");
        node.Clock.Advance(TimeSpan.FromMinutes(5));

        node.Store.QueueDepthCalls.Should().Be(0, "only a collection reads them");
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task SchedulingLag_IsHowLongTheClaimedJobHadWaitedEnqueued_ByTheStoresClock()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var client = await JobNode.StartAsync(store);
        var id = (await client.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        storeClock.Now = JobNode.Start.AddSeconds(42.5);
        await using var worker = JobNode.Create(store, worker: true);
        using var metrics = new RecordingMeterListener(Scope(worker));
        await worker.Host.StartAsync(Ct);
        await worker.RunUntilAsync(() => metrics.Sum(_succeeded) == 1, "the job ran");

        metrics.Of(_schedulingLag).Should().ContainSingle().Which.Value.Should().Be(42.5);
        store.Job(id).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task ManyJobsOnTwoNodesAtOnce_AreEachCountedExactlyOnce()
    {
        const int jobs = 200;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var a = JobNode.Create(store, worker: true, configure: b => b.AddWorker(o => o.Concurrency = 8));
        await using var b = JobNode.Create(store, worker: true, configure: c => c.AddWorker(o => o.Concurrency = 8));
        using var metricsA = new RecordingMeterListener(Scope(a));
        using var metricsB = new RecordingMeterListener(Scope(b));
        await a.Host.StartAsync(Ct);
        await b.Host.StartAsync(Ct);

        var ids = await Task.WhenAll(Enumerable.Range(0, jobs).Select(async n =>
            (await (n % 2 == 0 ? a : b).Client.EnqueueAsync(new PlainJob("ada", n), ct: Ct)).JobId));
        await a.RunUntilAsync(
            () => metricsA.Sum(_succeeded) + metricsB.Sum(_succeeded) == jobs,
            "every job's success was counted",
            meanwhile: () => b.Clock.Advance(b.PollInterval));

        (metricsA.Sum(_enqueued), metricsB.Sum(_enqueued)).Should().Be((jobs / 2, jobs / 2));
        (metricsA.Sum(_started) + metricsB.Sum(_started)).Should().Be(jobs);
        (metricsA.Of(_duration).Count + metricsB.Of(_duration).Count).Should().Be(jobs);
        ids.Should().OnlyContain(id => store.Job(id).State == JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-98")]
    public async Task TwoBellhopInstancesInOneProcess_HaveMetersOfTheirOwn_ToldApartByTheirScope()
    {
        await using var first = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var second = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        using var metricsFirst = new RecordingMeterListener(Scope(first));
        using var metricsSecond = new RecordingMeterListener(Scope(second));
        await first.Host.StartAsync(Ct);
        await second.Host.StartAsync(Ct);

        await first.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct);
        await first.Client.EnqueueAsync(new PlainJob("ada", 2), ct: Ct);
        await second.Client.EnqueueAsync(new PlainJob("bob", 3), ct: Ct);

        (metricsFirst.Sum(_enqueued), metricsSecond.Sum(_enqueued)).Should().Be((2, 1));
        metricsFirst.Instruments[_enqueued].Meter.Should().NotBeSameAs(metricsSecond.Instruments[_enqueued].Meter);
    }

    [Fact]
    [Trait("Req", "INV-118")]
    [Trait("Req", "NFR-55")]
    public async Task EveryJobRetentionRemoves_IsCountedByItsState()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var jobs = new Dictionary<JobState, JobId>();
        foreach (var state in new[] { JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered })
        {
            jobs[state] = await DeadLetters.FinishedAsync(store, state);
        }

        storeClock.Now = JobNode.Start.AddDays(30).AddSeconds(1);
        await using var node = JobNode.Create(store, worker: true);
        using var metrics = new RecordingMeterListener(Scope(node));
        await node.Host.StartAsync(Ct);
        await node.RunUntilAsync(() => metrics.Sum(_removed) == 3, "retention removed the three jobs");

        metrics.Of(_removed).Select(m => m.Tag("bellhop.job.state")).Should().BeEquivalentTo(["succeeded", "cancelled", "dead_lettered"]);
        jobs.Values.Should().OnlyContain(id => store.GetJobAsync(id, Ct).GetAwaiter().GetResult() == null);
        node.Logged("RetentionDeadLetterRemoved").Should().ContainSingle("each removal is still logged");
    }

    private static object Scope(JobNode node) => node.Host.Services.GetRequiredService<IMeterFactory>();

    private static Dictionary<string, double> Depths(IEnumerable<RecordedMeasurement> collected) =>
        collected.Where(m => m.Instrument == _queueDepth).ToDictionary(m => (string)m.Tag("messaging.destination.name")!, m => m.Value);

    private static double Workers(IEnumerable<RecordedMeasurement> collected) =>
        collected.Single(m => m.Instrument == _activeWorkers).Value;
}
