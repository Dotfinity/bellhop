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
    private const string Enqueued = "bellhop.jobs.enqueued";
    private const string Started = "bellhop.jobs.started";
    private const string Succeeded = "bellhop.jobs.succeeded";
    private const string Failed = "bellhop.jobs.failed";
    private const string Retried = "bellhop.jobs.retried";
    private const string DeadLettered = "bellhop.jobs.dead_lettered";
    private const string Interrupted = "bellhop.jobs.interrupted";
    private const string Removed = "bellhop.jobs.removed";
    private const string Duration = "bellhop.jobs.execution.duration";
    private const string SchedulingLag = "bellhop.jobs.scheduling_lag";
    private const string QueueDepth = "bellhop.queue.depth";
    private const string ActiveWorkers = "bellhop.workers.active";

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
        await node.RunUntilAsync(() => metrics.Sum(Succeeded) == 1, "the job's success was counted");

        var kinds = metrics.Instruments.ToDictionary(i => i.Key, i => i.Value.GetType().GetGenericTypeDefinition());
        kinds.Should().Contain(new Dictionary<string, Type>
        {
            [Enqueued] = typeof(Counter<>),
            [Started] = typeof(Counter<>),
            [Succeeded] = typeof(Counter<>),
            [Failed] = typeof(Counter<>),
            [Retried] = typeof(Counter<>),
            [DeadLettered] = typeof(Counter<>),
            [Interrupted] = typeof(Counter<>),
            [Duration] = typeof(Histogram<>),
            [SchedulingLag] = typeof(Histogram<>),
            [QueueDepth] = typeof(ObservableGauge<>),
            [ActiveWorkers] = typeof(ObservableGauge<>),
        });
        kinds.Keys.Except([Enqueued, Started, Succeeded, Failed, Retried, DeadLettered, Interrupted, Duration, SchedulingLag, QueueDepth, ActiveWorkers])
            .Should().Equal([Removed, "bellhop.notifications.failed"], "the only other instruments count retention's removals and failed notification deliveries");
        var meter = metrics.Instruments[Started].Meter;
        meter.TelemetrySchemaUrl.Should().Be("https://opentelemetry.io/schemas/1.44.0");
        (metrics.Instruments[Duration].Unit, metrics.Instruments[SchedulingLag].Unit, metrics.Instruments[Started].Unit).Should().Be(("s", "s", "{job}"));

        (metrics.Sum(Enqueued), metrics.Sum(Started), metrics.Sum(Succeeded)).Should().Be((1, 1, 1));
        metrics.Of(Started).Single().Tags.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["messaging.destination.name"] = "default", ["bellhop.job.name"] = "PlainJob" },
            "a measurement names the queue and the job, never the job's id or data");
        metrics.Of(Duration).Should().ContainSingle();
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
            () => store.Inner.Job(plain).State == JobState.Succeeded && store.Inner.Job(failing).State == JobState.DeadLettered && metrics.Sum(DeadLettered) == 1,
            "both jobs ended");

        bool Failing(RecordedMeasurement m) => Equals(m.Tag("bellhop.job.name"), "FailingJob");
        (metrics.Sum(Enqueued), metrics.Sum(Started), metrics.Sum(Succeeded)).Should().Be((2, 4, 1), "each attempt is a start");
        (metrics.Sum(Failed, Failing), metrics.Sum(Retried, Failing), metrics.Sum(DeadLettered, Failing)).Should().Be((3, 2, 1));
        metrics.Of(Failed).Should().OnlyContain(m => Equals(m.Tag("error.type"), "System.InvalidOperationException"));
        metrics.Sum(Interrupted).Should().Be(0);
        metrics.Of(Duration).Where(Failing).Should().HaveCount(3).And.OnlyContain(m => Equals(m.Tag("error.type"), "System.InvalidOperationException"));
        metrics.Of(Duration).Where(m => !Failing(m)).Should().ContainSingle().Which.Tag("error.type").Should().BeNull();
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
        await node.RunUntilAsync(() => store.Job(timedOut).State == JobState.DeadLettered && metrics.Sum(DeadLettered) == 1, "the attempt timed out");
        var cancelled = (await node.Client.EnqueueAsync(new TokenJob(), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(cancelled).State == JobState.Processing, "the second job runs");
        await node.Client.CancelAsync(cancelled, Ct);
        await node.RunUntilAsync(() => store.Job(cancelled).State == JobState.Cancelled && metrics.Of(Duration).Count == 2, "the run ended cancelled");

        metrics.Of(Failed).Should().ContainSingle().Which.Tag("error.type").Should().Be("System.TimeoutException");
        (metrics.Sum(Started), metrics.Sum(Succeeded), metrics.Sum(Retried)).Should().Be((2, 0, 0));
        metrics.Of(Duration).Select(m => m.Tag("error.type")).Should().BeEquivalentTo(new object?[] { "System.TimeoutException", null });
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
            await b.RunUntilAsync(() => metricsB.Sum(Succeeded) == 1, "node B's run succeeded");

            (metricsB.Sum(Interrupted), metricsB.Sum(Started), metricsB.Sum(DeadLettered)).Should().Be((1, 1, 0));
            (metricsA.Sum(Interrupted), metricsA.Sum(Started), metricsA.Sum(Enqueued)).Should().Be((0, 1, 1), "node A only enqueued and started the job");
            metricsB.Of(Interrupted).Single().Tags.Should().BeEquivalentTo(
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
            await b.RunUntilAsync(() => shared.Job(id).State == JobState.DeadLettered && metricsB.Sum(DeadLettered) == 1, "node B dead-lettered the job");

            (metricsB.Sum(Interrupted), metricsB.Sum(DeadLettered), metricsB.Sum(Failed)).Should().Be((1, 1, 0), "no handler failed");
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
            (metrics.Sum(Interrupted), metrics.Sum(Failed), metrics.Sum(Succeeded)).Should().Be((1, 0, 0));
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
            metrics.Sum(Succeeded).Should().Be(3);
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
        await worker.RunUntilAsync(() => metrics.Sum(Succeeded) == 1, "the job ran");

        metrics.Of(SchedulingLag).Should().ContainSingle().Which.Value.Should().Be(42.5);
        store.Job(id).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task ManyJobsOnTwoNodesAtOnce_AreEachCountedExactlyOnce()
    {
        const int Jobs = 200;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var a = JobNode.Create(store, worker: true, configure: b => b.AddWorker(o => o.Concurrency = 8));
        await using var b = JobNode.Create(store, worker: true, configure: c => c.AddWorker(o => o.Concurrency = 8));
        using var metricsA = new RecordingMeterListener(Scope(a));
        using var metricsB = new RecordingMeterListener(Scope(b));
        await a.Host.StartAsync(Ct);
        await b.Host.StartAsync(Ct);

        var ids = await Task.WhenAll(Enumerable.Range(0, Jobs).Select(async n =>
            (await (n % 2 == 0 ? a : b).Client.EnqueueAsync(new PlainJob("ada", n), ct: Ct)).JobId));
        await a.RunUntilAsync(
            () => metricsA.Sum(Succeeded) + metricsB.Sum(Succeeded) == Jobs,
            "every job's success was counted",
            meanwhile: () => b.Clock.Advance(b.PollInterval));

        (metricsA.Sum(Enqueued), metricsB.Sum(Enqueued)).Should().Be((Jobs / 2, Jobs / 2));
        (metricsA.Sum(Started) + metricsB.Sum(Started)).Should().Be(Jobs);
        (metricsA.Of(Duration).Count + metricsB.Of(Duration).Count).Should().Be(Jobs);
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

        (metricsFirst.Sum(Enqueued), metricsSecond.Sum(Enqueued)).Should().Be((2, 1));
        metricsFirst.Instruments[Enqueued].Meter.Should().NotBeSameAs(metricsSecond.Instruments[Enqueued].Meter);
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
        await node.RunUntilAsync(() => metrics.Sum(Removed) == 3, "retention removed the three jobs");

        metrics.Of(Removed).Select(m => m.Tag("bellhop.job.state")).Should().BeEquivalentTo(["succeeded", "cancelled", "dead_lettered"]);
        jobs.Values.Should().OnlyContain(id => store.GetJobAsync(id, Ct).GetAwaiter().GetResult() == null);
        node.Logged("RetentionDeadLetterRemoved").Should().ContainSingle("each removal is still logged");
    }

    private static object Scope(JobNode node) => node.Host.Services.GetRequiredService<IMeterFactory>();

    private static Dictionary<string, double> Depths(IEnumerable<RecordedMeasurement> collected) =>
        collected.Where(m => m.Instrument == QueueDepth).ToDictionary(m => (string)m.Tag("messaging.destination.name")!, m => m.Value);

    private static double Workers(IEnumerable<RecordedMeasurement> collected) =>
        collected.Single(m => m.Instrument == ActiveWorkers).Value;
}
