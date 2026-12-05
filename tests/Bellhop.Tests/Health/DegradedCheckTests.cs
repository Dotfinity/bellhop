using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Tests.Health;

/// <summary>
/// The thresholds that report a node Degraded, on hosts over the in-memory store with fake clocks: scheduling lag,
/// this node's dead letters and its failed attempts. A Degraded node needs HealthyAfterPasses passing runs in a row.
/// </summary>
public sealed class DegradedCheckTests
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    // Each wait for the worker moves its clock on by PollInterval; short polls keep that far inside the windows.
    private const string _fastPolls = "00:00:00.1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-34")]
    [InlineData(null, 60)]
    [InlineData("00:00:10", 10)]
    public async Task JobWaitingLongerThanSchedulingLagThreshold_ReportsAHealthyNodeDegraded(string? configured, int seconds)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var configuration = Configure(("SchedulingLagThreshold", configured));
        await using var web = await JobNode.StartAsync(new InMemoryJobStore(storeClock), configure: b => b.AddHealthCheck(), configuration: configuration);
        await web.Client.EnqueueAsync(new PlainJob("a@example.com", 1), ct: Ct);
        await web.BecomeHealthyAsync();

        storeClock.Now = JobNode.Start + TimeSpan.FromSeconds(seconds);
        var atThreshold = await web.CheckHealthAsync();
        storeClock.Now += _tick;
        var overThreshold = await web.CheckHealthAsync();

        atThreshold.Status.Should().Be(HealthStatus.Healthy, "a wait of exactly the threshold does not exceed it");
        overThreshold.Status.Should().Be(HealthStatus.Degraded);
        overThreshold.Description.Should().Contain("SchedulingLagThreshold").And.Contain(TimeSpan.FromSeconds(seconds).ToString("c"));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-34")]
    [Trait("Req", "REQ-35")]
    public async Task DegradedNode_WithTheLagStillOver_StaysDegraded_AndNeedsThreePassingRunsOnceTheJobIsClaimed()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await web.Client.EnqueueAsync(new PlainJob("a@example.com", 1), ct: Ct);
        await web.BecomeHealthyAsync();
        storeClock.Now += TimeSpan.FromMinutes(2);

        var lagging = await web.CheckHealthAsync(3);
        await using var worker = await JobNode.StartAsync(store, worker: true);
        await Eventually.Async(() => store.GetSchedulingLagAsync(Ct).GetAwaiter().GetResult() == TimeSpan.Zero, "the worker claimed the job");
        var recovering = await web.CheckHealthAsync(3);

        lagging.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Degraded);
        recovering.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy);
    }

    [Fact]
    [Trait("Req", "REQ-34")]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-58")]
    public async Task LagOverTheThreshold_WithAnUnhealthyCheckFailingToo_ReportsUnhealthy_ThenDegradedOnceThatCheckPasses()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await web.Client.EnqueueAsync(new PlainJob("a@example.com", 1), ct: Ct);
        await web.BecomeHealthyAsync();
        storeClock.Now += TimeSpan.FromMinutes(2);
        store.Schema = new StoreSchema(3, 1);

        var both = await web.CheckHealthAsync();
        store.Schema = null;
        var lagOnly = await web.CheckHealthAsync(2);

        both.Status.Should().Be(HealthStatus.Unhealthy);
        both.Description.Should().Contain("schema").And.NotContain("SchedulingLagThreshold");
        lagOnly.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded);
    }

    [Theory]
    [Trait("Req", "REQ-46")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JobsHeldBackOnPurpose_ByAPausedQueueOrMaintenance_DoNotDegradeTheNode(bool maintenance)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await web.Client.EnqueueAsync(new PlainJob("a@example.com", 1), ct: Ct);
        _ = maintenance
            ? await ((IJobStore)store).SetMaintenanceAsync(true, Ct)
            : await ((IJobStore)store).SetQueuePausedAsync("default", true, Ct);
        await web.BecomeHealthyAsync();

        storeClock.Now += TimeSpan.FromHours(1);
        var held = await web.CheckHealthAsync();

        held.Status.Should().Be(HealthStatus.Healthy);
    }

    [Theory]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-34")]
    [Trait("Req", "REQ-35")]
    [InlineData(null, 50, 5)]
    [InlineData("5", 5, 1)]
    public async Task MoreFailedAttemptsThanFailureThreshold_InTheWindow_ReportDegraded_UntilTheWindowHasPassed(
        string? threshold, int count, int minutes)
    {
        var counter = new FailureCounter();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var configuration = Configure(
            ("FailureThreshold", threshold), ("FailureWindow", threshold is null ? null : $"00:{minutes:D2}:00"), ("PollInterval", _fastPolls));
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddWaitJobs(new WaitGate()));
        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()).AddFailureCounter(counter).AddHealthCheck(), configuration: configuration);
        await worker.FirstHeartbeatAsync();
        await worker.BecomeHealthyAsync();

        await FailAsync(web, worker, counter, count);
        var atThreshold = await worker.CheckHealthAsync();
        await FailAsync(web, worker, counter, 1);
        var overThreshold = await worker.CheckHealthAsync();
        worker.Clock.Advance(TimeSpan.FromMinutes(minutes));
        var windowPassed = await worker.CheckHealthAsync(3);

        atThreshold.Status.Should().Be(HealthStatus.Healthy, $"{count} failed attempts do not exceed the threshold");
        overThreshold.Status.Should().Be(HealthStatus.Degraded);
        overThreshold.Description.Should().Contain("FailureThreshold");
        windowPassed.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy);
        counter.DeadLettered.Should().Be(0, "every job is waiting for its retry, which the store's still clock never makes due");
    }

    [Theory]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-34")]
    [InlineData(null, 100, 15)]
    [InlineData("10", 10, 5)]
    public async Task MoreDeadLettersThanDeadLetterGrowthThreshold_InTheWindow_ReportDegraded_UntilTheWindowHasPassed(
        string? threshold, int count, int minutes)
    {
        var counter = new FailureCounter();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var configuration = Configure(
            ("DeadLetterGrowthThreshold", threshold),
            ("DeadLetterGrowthWindow", threshold is null ? null : $"00:{minutes:D2}:00"),
            ("FailureThreshold", "100000"),
            ("PollInterval", _fastPolls));
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddWaitJobs(new WaitGate()));
        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()).AddFailureCounter(counter).AddHealthCheck(), configuration: configuration);
        await worker.FirstHeartbeatAsync();
        await worker.BecomeHealthyAsync();

        await FailAsync(web, worker, counter, count, maxAttempts: 1);
        var atThreshold = await worker.CheckHealthAsync();
        await FailAsync(web, worker, counter, 1, maxAttempts: 1);
        var overThreshold = await worker.CheckHealthAsync();
        worker.Clock.Advance(TimeSpan.FromMinutes(minutes));
        var windowPassed = await worker.CheckHealthAsync();

        atThreshold.Status.Should().Be(HealthStatus.Healthy, $"{count} dead letters do not exceed the threshold");
        overThreshold.Status.Should().Be(HealthStatus.Degraded);
        overThreshold.Description.Should().Contain("DeadLetterGrowthThreshold");
        windowPassed.Status.Should().Be(HealthStatus.Degraded, "the window has passed, and the node needs passing runs in a row again");
        windowPassed.Description.Should().NotContain("DeadLetterGrowthThreshold");
        counter.DeadLettered.Should().Be(count + 1);
    }

    [Fact]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-138")]
    public async Task TimedOutAttempt_CountsTowardFailureThreshold_LikeAnyFailedAttempt()
    {
        var counter = new FailureCounter();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var configuration = Configure(("FailureThreshold", "0"), ("PollInterval", _fastPolls));
        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddTimeoutJobs(new TimeoutLog()).AddFailureCounter(counter).AddHealthCheck(), configuration: configuration);
        await worker.FirstHeartbeatAsync();
        await worker.BecomeHealthyAsync();

        var id = (await worker.Client.EnqueueAsync(
            new TimeoutJob(1, TimeoutBehaviour.ThrowsWhenSignalled), new EnqueueOptions { Timeout = TimeSpan.FromSeconds(1) }, Ct)).JobId;
        await worker.RunUntilAsync(() => counter.Failed == 1, "the attempt timed out");
        var after = await worker.CheckHealthAsync();

        store.History(id)[^1].Reason.Should().Be(JobTransitionReason.Timeout);
        after.Status.Should().Be(HealthStatus.Degraded, "a timed-out attempt is an ordinary failed attempt");
        after.Description.Should().Contain("FailureThreshold");
    }

    [Fact]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-34")]
    public async Task JobAtItsLastAttempt_DeadLetteredByLeaseRecovery_CountsTowardDeadLetterGrowth()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var configuration = Configure(("DeadLetterGrowthThreshold", "0"), ("PollInterval", _fastPolls));
        await using var worker = await JobNode.StartAsync(
            store, worker: true, claims: false, configure: b => b.AddHealthCheck(), configuration: configuration);
        await worker.FirstHeartbeatAsync();
        await worker.BecomeHealthyAsync();

        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 1), "client", Ct)).JobId;
        var claimed = await store.ClaimJobAsync(new JobClaim("crashed-node", ["default"], ["PlainJob"], TimeSpan.FromSeconds(60)), Ct);
        storeClock.Now = claimed!.Job.LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
        await worker.RunUntilAsync(() => store.Job(id).State == JobState.DeadLettered, "lease recovery dead-lettered the job");
        var after = await worker.CheckHealthAsync();

        after.Status.Should().Be(HealthStatus.Degraded, "this node dead-lettered the job when it took back the lost node's lease");
        after.Description.Should().Contain("DeadLetterGrowthThreshold");
    }

    [Fact]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    public async Task FailuresOnAnotherNode_DoNotDegradeThisOne()
    {
        var counter = new FailureCounter();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var zero = Configure(("FailureThreshold", "0"), ("DeadLetterGrowthThreshold", "0"), ("PollInterval", _fastPolls));
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddWaitJobs(new WaitGate()).AddHealthCheck(), configuration: zero);
        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(new WaitGate()).AddFailureCounter(counter).AddHealthCheck(), configuration: zero);
        await worker.FirstHeartbeatAsync();
        await web.BecomeHealthyAsync();

        await FailAsync(web, worker, counter, 1, maxAttempts: 1);
        var onWorker = await worker.CheckHealthAsync();
        var onWeb = await web.CheckHealthAsync();

        onWorker.Description.Should().Contain("FailureThreshold").And.Contain("DeadLetterGrowthThreshold");
        onWeb.Status.Should().Be(HealthStatus.Healthy, "the counts are this node's own, and the web node ran no job");
    }

    /// <summary>The Bellhop options given, leaving out those with no value so they keep their defaults.</summary>
    private static Dictionary<string, string?> Configure(params (string Option, string? Value)[] options) =>
        options.Where(o => o.Value is not null).ToDictionary(o => $"Bellhop:{o.Option}", o => o.Value);

    /// <summary>
    /// Enqueues failing jobs from the web node, so the worker claims and fails them at once, and waits until the worker
    /// has counted every failed attempt. The store's clock stands still, so no retry becomes due.
    /// </summary>
    private static async Task FailAsync(JobNode web, JobNode worker, FailureCounter counter, int jobs, int? maxAttempts = null)
    {
        var target = counter.Failed + jobs;
        for (var i = 0; i < jobs; i++)
        {
            await web.Client.EnqueueAsync(new FailingJob(), new EnqueueOptions { MaxAttempts = maxAttempts }, Ct);
        }

        await worker.RunUntilAsync(() => counter.Failed >= target, $"the worker failed {jobs} more attempts");
        counter.Failed.Should().Be(target);
    }
}
