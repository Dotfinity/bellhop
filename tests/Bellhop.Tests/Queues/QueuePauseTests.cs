using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Queues;

/// <summary>Pausing and resuming queues, and the maintenance pause, through <see cref="IQueueManager"/>.</summary>
public sealed class QueuePauseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-111")]
    public async Task PausingAQueue_StopsClaimsFromItOnEveryNode_AndResumingIt_ClaimsItsJobsInOrder()
    {
        await using var cluster = await Cluster.StartAsync([1, 1], ["reports", "default"]);
        await cluster.PollAsync(1);

        (await cluster.Queues.PauseAsync("reports", Ct)).Should().BeTrue();
        (await cluster.Queues.PauseAsync("reports", Ct)).Should().BeFalse("it already is paused");
        var r1 = await cluster.EnqueueAsync(1, "reports", priority: 0);
        var r2 = await cluster.EnqueueAsync(2, "reports", priority: 5);
        var r3 = await cluster.EnqueueAsync(3, "reports", priority: 5);
        var d = await cluster.EnqueueAsync(4, "default");

        await cluster.RunUntilAsync(() => cluster.Job(d).State == JobState.Succeeded, "the default job ran");
        await cluster.PollAsync(5);
        foreach (var id in new[] { r1, r2, r3 })
        {
            (cluster.Job(id).State, cluster.Job(id).Attempt).Should().Be((JobState.Enqueued, 0), "no node claims from a paused queue");
        }

        (await cluster.Queues.GetControlsAsync(Ct)).Queues.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new QueueSettings { Name = "reports", IsPaused = true });

        (await cluster.Queues.ResumeAsync("reports", Ct)).Should().BeTrue();
        (await cluster.Queues.ResumeAsync("reports", Ct)).Should().BeFalse("it already is active");
        await cluster.RunUntilAsync(() => new[] { r1, r2, r3 }.All(id => cluster.Job(id).State == JobState.Succeeded), "the reports jobs ran");

        cluster.Claims.Should().Equal([d, r2, r3, r1], "the store claims by priority, then enqueue order");
        cluster.Violations.Should().BeEmpty();
        (await cluster.Queues.GetControlsAsync(Ct)).Queues.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-113")]
    public async Task ResumingOneQueue_LeavesTheOtherPausedQueuesPaused()
    {
        await using var cluster = await Cluster.StartAsync([2], ["a", "b"]);
        await cluster.Queues.PauseAsync("a", Ct);
        await cluster.Queues.PauseAsync("b", Ct);
        var a = await cluster.EnqueueAsync(1, "a");
        var b = await cluster.EnqueueAsync(2, "b");

        await cluster.Queues.ResumeAsync("a", Ct);
        await cluster.RunUntilAsync(() => cluster.Job(a).State == JobState.Succeeded, "queue a's job ran");
        await cluster.PollAsync(3);

        cluster.Job(b).State.Should().Be(JobState.Enqueued);
        (await cluster.Queues.GetControlsAsync(Ct)).Queues.Select(q => q.Name).Should().Equal("b");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-162")]
    [Trait("Req", "REQ-163")]
    [Trait("Req", "INV-114")]
    [Trait("Req", "INV-113")]
    public async Task Maintenance_StopsEveryClaim_KeepsPromotionAndQueuePauses_AndEndingIt_LeavesPausedQueuesPaused()
    {
        await using var cluster = await Cluster.StartAsync([2, 2], ["default", "reports"]);
        await cluster.PollAsync(1);

        (await cluster.Queues.StartMaintenanceAsync(Ct)).Should().BeTrue();
        (await cluster.Queues.StartMaintenanceAsync(Ct)).Should().BeFalse("it already is on");
        await cluster.Queues.PauseAsync("reports", Ct);
        var enqueued = await cluster.EnqueueAsync(1, "default");
        var report = await cluster.EnqueueAsync(2, "reports");
        var scheduled = (await cluster.Operator.Client.ScheduleAsync(new WaitJob(3), TimeSpan.FromSeconds(10), ct: Ct)).JobId;
        cluster.StoreClock.Now = JobNode.Start.AddSeconds(11);

        await cluster.RunUntilAsync(() => cluster.Job(scheduled).State == JobState.Enqueued, "the due job was promoted during maintenance");
        await cluster.PollAsync(5);
        cluster.Claims.Should().BeEmpty("no node claims while maintenance is on");
        var controls = await cluster.Queues.GetControlsAsync(Ct);
        controls.MaintenanceOn.Should().BeTrue();
        controls.Queues.Select(q => (q.Name, q.IsPaused)).Should().Equal(("reports", true));

        (await cluster.Queues.EndMaintenanceAsync(Ct)).Should().BeTrue();
        (await cluster.Queues.EndMaintenanceAsync(Ct)).Should().BeFalse("it already is off");
        await cluster.RunUntilAsync(
            () => cluster.Job(enqueued).State == JobState.Succeeded && cluster.Job(scheduled).State == JobState.Succeeded,
            "the default queue's jobs ran once maintenance ended");
        await cluster.PollAsync(3);

        cluster.Job(report).State.Should().Be(JobState.Enqueued, "ending maintenance resumes no paused queue");
        (await cluster.Queues.GetControlsAsync(Ct)).Queues.Select(q => q.Name).Should().Equal("reports");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-114")]
    public async Task JobsAlreadyRunning_KeepRunningThroughAPauseAndMaintenance_AndSucceed()
    {
        await using var cluster = await Cluster.StartAsync([2], ["default"], released: false);
        var running = await cluster.EnqueueAsync(1, "default");
        await cluster.RunUntilAsync(() => cluster.Started.Contains(1), "the job started");

        await cluster.Queues.PauseAsync("default", Ct);
        await cluster.Queues.StartMaintenanceAsync(Ct);
        cluster.Job(running).State.Should().Be(JobState.Processing);
        cluster.Release(1);

        await cluster.RunUntilAsync(() => cluster.Job(running).State == JobState.Succeeded, "the running job succeeded");
    }

    [Fact]
    [Trait("Req", "SCN-110")]
    [Trait("Req", "INV-113")]
    [Trait("Req", "REQ-160")]
    public async Task PausedQueue_IsNotDrained()
    {
        await using var cluster = await Cluster.StartAsync([1], ["reports"]);
        await cluster.PollAsync(1);
        var j = await cluster.EnqueueAsync(1, "reports");

        await cluster.Queues.PauseAsync("reports", Ct);
        await cluster.PollAsync(10);

        (cluster.Job(j).State, cluster.Job(j).Attempt, cluster.Job(j).LeaseOwner).Should().Be((JobState.Enqueued, 0, (string?)null));
        cluster.Store.History(j).Should().ContainSingle("the job was never claimed");
        cluster.Claims.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "LIV-100")]
    public async Task EveryJobOfAnActiveQueue_IsEventuallyClaimed_AndJobsHeldByAPauseOrMaintenance_AreOnceBothEnd()
    {
        await using var cluster = await Cluster.StartAsync([2], ["default"]);
        var first = new List<JobId>();
        for (var i = 0; i < 20; i++)
        {
            first.Add(await cluster.EnqueueAsync(i, "default"));
        }

        await cluster.RunUntilAsync(() => first.All(id => cluster.Job(id).State == JobState.Succeeded), "every job was claimed and ran");

        await cluster.Queues.PauseAsync("default", Ct);
        var held = new List<JobId>();
        for (var i = 20; i < 30; i++)
        {
            held.Add(await cluster.EnqueueAsync(i, "default"));
        }

        await cluster.PollAsync(3);
        await cluster.Queues.StartMaintenanceAsync(Ct);
        await cluster.Queues.ResumeAsync("default", Ct);
        await cluster.PollAsync(3);
        held.Should().OnlyContain(id => cluster.Job(id).State == JobState.Enqueued, "the obligation lapses while the queue is paused or maintenance is on");

        await cluster.Queues.EndMaintenanceAsync(Ct);
        await cluster.RunUntilAsync(() => held.All(id => cluster.Job(id).State == JobState.Succeeded), "the held jobs were claimed and ran");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "REQ-162")]
    [Trait("Req", "REQ-163")]
    public async Task EveryChange_IsLoggedWithItsEventId_AndAnUnchangedCallOnlyAtDebug()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var queues = node.Host.Services.GetRequiredService<IQueueManager>();

        await queues.PauseAsync("reports", Ct);
        await queues.PauseAsync("reports", Ct);
        await queues.ResumeAsync("reports", Ct);
        await queues.SetConcurrencyLimitAsync("reports", 3, Ct);
        await queues.SetConcurrencyLimitAsync("reports", 3, Ct);
        await queues.SetConcurrencyLimitAsync("reports", null, Ct);
        await queues.StartMaintenanceAsync(Ct);
        await queues.EndMaintenanceAsync(Ct);
        await queues.EndMaintenanceAsync(Ct);

        var entries = node.Logs.Entries.Where(e => e.EventId.Id is >= 2040 and <= 2047).Select(e => (e.EventId.Id, e.EventId.Name, e.Level)).ToList();
        entries.Should().Equal(
            (2040, "QueuePaused", LogLevel.Information),
            (2045, "QueueUnchanged", LogLevel.Debug),
            (2041, "QueueResumed", LogLevel.Information),
            (2042, "QueueConcurrencyLimitSet", LogLevel.Information),
            (2045, "QueueUnchanged", LogLevel.Debug),
            (2042, "QueueConcurrencyLimitSet", LogLevel.Information),
            (2043, "MaintenanceStarted", LogLevel.Information),
            (2044, "MaintenanceEnded", LogLevel.Information),
            (2046, "MaintenanceUnchanged", LogLevel.Debug));
        node.Logged("QueueConcurrencyLimitSet").Select(e => e.Message).Should().Equal(
            "Queue \"reports\" now has concurrency limit 3 across all nodes.",
            "Queue \"reports\" now has concurrency limit none across all nodes.");
    }

    [Fact]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-162")]
    [Trait("Req", "INV-107")]
    public async Task InvalidArguments_AreRejectedBeforeTheStore_WithoutQuotingTheQueue()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var queues = node.Host.Services.GetRequiredService<IQueueManager>();

        await FluentActions.Awaiting(() => queues.PauseAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        (await FluentActions.Awaiting(() => queues.PauseAsync("bad\u0001queue", Ct)).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().NotContain("bad");
        await FluentActions.Awaiting(() => queues.ResumeAsync(" padded", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => queues.SetConcurrencyLimitAsync(new string('q', NewJob.MaxQueueLength + 1), 1, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => queues.SetConcurrencyLimitAsync("reports", 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await queues.GetControlsAsync(Ct)).Queues.Should().BeEmpty("nothing reached the store");

        (await queues.PauseAsync("no-job-or-worker-uses-this", Ct)).Should().BeTrue("a queue can be paused before its first job");
    }

    [Fact]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-162")]
    public async Task StoreRejections_AreTheStoresOwnChecks_AndCancellationIsHonoured()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.SetQueuePausedAsync(null!, true, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.SetQueuePausedAsync("", true, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.SetQueueConcurrencyLimitAsync("q", -1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.SetQueuePausedAsync("q", true, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.SetQueueConcurrencyLimitAsync("q", 1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.SetMaintenanceAsync(true, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetProcessingControlsAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        var controls = await store.GetProcessingControlsAsync(Ct);
        (controls.MaintenanceOn, controls.Queues.Count).Should().Be((false, 0), "nothing changed");
    }

    [Fact]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-162")]
    public async Task AFailedStoreCall_IsLoggedAndThrown_AndRepeatingItIsSafe()
    {
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store);
        var queues = node.Host.Services.GetRequiredService<IQueueManager>();
        store.ControlFailure = new TimeoutException("the store did not answer");

        await FluentActions.Awaiting(() => queues.PauseAsync("reports", Ct)).Should().ThrowAsync<TimeoutException>();
        await FluentActions.Awaiting(() => queues.StartMaintenanceAsync(Ct)).Should().ThrowAsync<TimeoutException>();

        node.Logged("ProcessingControlFailed").Select(e => (e.Level, e.Message, e.Exception)).Should().Equal(
            (LogLevel.Error, "Bellhop could not pause queue \"reports\". The failure is thrown to the caller. When the store failed or did not answer, the change may still have been made; calling again is safe.", store.ControlFailure),
            (LogLevel.Error, "Bellhop could not turn the maintenance pause on. The failure is thrown to the caller. When the store failed or did not answer, the change may still have been made; calling again is safe.", store.ControlFailure));
        store.ControlFailure = null;
        (await queues.PauseAsync("reports", Ct)).Should().BeFalse("the lost call had paused it");
        (await queues.StartMaintenanceAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-160")]
    public async Task TheQueueManager_ComesWithTheClientAndTheWorker_AndWorksOnlyOnceTheNodeRuns()
    {
        var node = JobNode.Create(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)), worker: true, claims: false);
        try
        {
            var queues = node.Host.Services.GetRequiredService<IQueueManager>();
            await FluentActions.Awaiting(() => queues.PauseAsync("reports", Ct)).Should().ThrowAsync<InvalidOperationException>();
            await node.Host.StartAsync(Ct);
            (await queues.PauseAsync("reports", Ct)).Should().BeTrue();
        }
        finally
        {
            await node.DisposeAsync();
        }

        await using var client = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        client.Host.Services.GetService<IQueueManager>().Should().NotBeNull();
    }
}
