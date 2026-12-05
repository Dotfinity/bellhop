using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Nodes;

/// <summary>A job type that an older release stored as "old-report".</summary>
[JobName("report.monthly", Aliases = ["old-report"])]
public sealed record MonthlyReport : IJob;

[JobName("alpha")]
public sealed record RoutedAlpha : IJob;

[JobName("beta-v2", Aliases = ["beta"])]
public sealed record RoutedBeta : IJob;

/// <summary>
/// Worker nodes publish heartbeats with their handlers; a job that no live worker can run is parked as Unroutable and
/// comes back when one can. Several hosts share one in-memory store, whose clock the test sets.
/// </summary>
public sealed class UnroutableTests
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-40")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerNodeWithTheHandler_KeepsTheJobRoutable_UntilNodeLostAfterHasPassedSinceItsLastHeartbeat(bool stopped)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        var b = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        try
        {
            await PassAsync(storeClock, TimeSpan.FromMinutes(10), a, b);
            store.History(j).Should().ContainSingle("b lists old-report, though it does not drain the job's queue");

            // b's host is killed or cut off: its last heartbeat is the one just recorded.
            var lastHeartbeat = storeClock.Now;
            var sweepsBeforeFailure = b.Store.SweepCalls;
            if (stopped)
            {
                await b.DisposeAsync();
            }
            else
            {
                b.Store.HeartbeatFailure = new IOException("connection reset");
                storeClock.Now = lastHeartbeat + TimeSpan.FromMinutes(1);
                await b.RunHeartbeatsOrFailuresAsync();
            }

            storeClock.Now = lastHeartbeat + _fiveMinutes - _tick;
            await a.RunHeartbeatsAsync();
            store.Job(j).State.Should().Be(JobState.Enqueued, "b still counts before NodeLostAfter has passed");

            storeClock.Now = lastHeartbeat + _fiveMinutes;
            await a.RunHeartbeatsAsync();
            store.Job(j).State.Should().Be(JobState.Unroutable, "b is lost, so no live node lists old-report");
            store.History(j)[^1].Node.Should().Be(a.Id);
            (web.Store.HeartbeatCalls, web.Store.SweepCalls).Should().Be((0, 0), "a node without the worker runs no duty, though it has the handler");
            if (!stopped)
            {
                b.Logged("NodeHeartbeatFailed").Should().NotBeEmpty().And.AllSatisfy(e => e.Level.Should().Be(LogLevel.Warning));
                b.Store.SweepCalls.Should().Be(sweepsBeforeFailure, "the sweep waits for a heartbeat that gets through");
            }
        }
        finally
        {
            if (!stopped)
            {
                await b.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-183")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-19")]
    public async Task JobWithAMisspeltName_IsMarkedUnroutableOnceUnroutableAfterHasPassed_AndCanStillBeRead()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var a = await JobNode.StartAsync(store, worker: true);
        await using var web = await JobNode.StartAsync(store);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("sned-welcome-email", "{\"Email\":\"a@example.com\"}", "default"), web.Id, Ct)).JobId;
        var before = (await web.Client.GetAsync(j, Ct))!;

        storeClock.Now += _fiveMinutes;
        await a.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Enqueued, "it has been enqueued for UnroutableAfter, not longer");

        storeClock.Now += _tick;
        await a.RunHeartbeatsAsync();

        var after = (await web.Client.GetAsync(j, Ct))!;
        after.State.Should().Be(JobState.Unroutable);
        after.Should().BeEquivalentTo(before, o => o.Excluding(job => job.State), "it is not failed, retried or deleted");
        store.History(j).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created, web.Id, JobNode.Start),
            (JobState.Enqueued, JobState.Unroutable, JobTransitionReason.Unroutable, a.Id, storeClock.Now));
        var warning = a.Logged("JobsUnroutable").Should().ContainSingle().Subject;
        (warning.Level, warning.EventId.Id).Should().Be((LogLevel.Warning, 2060));
        warning.Message.Should().Contain(j.Value).And.Contain("sned-welcome-email").And.Contain("00:05:00");
        var entry = a.Logged("JobUnroutable").Should().ContainSingle().Subject;
        (entry.Level, entry.EventId.Id).Should().Be((LogLevel.Debug, 2068));
        entry.Message.Should().Contain(j.Value).And.Contain("sned-welcome-email");
        a.Store.ClaimCalls.Should().BeGreaterThan(0, "the worker kept polling, and never claimed it");
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public async Task ABurstOfJobsUnderAMisspeltName_IsWarnedAboutOncePerNameAndQueue_AndEachJobIsLoggedAtDebug()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var misspelt = new List<JobId>();
        for (var i = 0; i < 30; i++)
        {
            misspelt.Add((await ((IJobStore)store).CreateJobAsync(new NewJob("sned-welcome-email", "{}", "default"), "web", Ct)).JobId);
        }

        var other = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-reprot", "{}", "reports"), "web", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        storeClock.Now += _fiveMinutes + _tick;
        await a.RunHeartbeatsAsync();

        a.Logged("JobsUnroutable").Should().SatisfyRespectively(
            first =>
            {
                first.Level.Should().Be(LogLevel.Warning);
                first.Message.Should().StartWith("30 jobs named \"sned-welcome-email\" in queue \"default\"")
                    .And.Contain(string.Join(", ", misspelt.Take(HeartbeatDuty.WarnedJobIds).Select(id => id.Value)))
                    .And.NotContain(misspelt[HeartbeatDuty.WarnedJobIds].Value);
            },
            second => second.Message.Should().StartWith("1 jobs named \"old-reprot\" in queue \"reports\"").And.Contain(other.Value));
        a.Logged("JobUnroutable").Select(e => e.Message).Should().HaveCount(31).And.AllSatisfy(m => m.Should().Contain("is now Unroutable"));
        a.Logged("JobUnroutable").Should().AllSatisfy(e => e.Level.Should().Be(LogLevel.Debug));
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-40")]
    public async Task WithNoWorkerNodeRunning_NothingMarksTheJob_HoweverLongItWaits()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(store);
        await using var dashboard = await JobNode.StartAsync(store, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), web.Id, Ct)).JobId;

        for (var i = 0; i < 100; i++)
        {
            storeClock.Now += TimeSpan.FromHours(1);
            web.Clock.Advance(TimeSpan.FromHours(1));
            dashboard.Clock.Advance(TimeSpan.FromHours(1));
            await Task.Delay(1, Ct);
        }

        store.Job(j).State.Should().Be(JobState.Enqueued, "the sweep is a worker duty");
        (web.Store.HeartbeatCalls + web.Store.SweepCalls + dashboard.Store.HeartbeatCalls + dashboard.Store.SweepCalls).Should().Be(0);
        (await ((IJobStore)store).GetNodesAsync(Ct)).Should().BeEmpty("only worker nodes publish a heartbeat");
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public async Task JobsWaitingBehindABacklog_OfANodeThatCanRunThem_AreNeverMarked()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var gate = new WaitGate();

        // The store's clock jumps 10 minutes at a time, past a lease the node renews on its own clock between the jumps,
        // and the node's clock passes the default 5-minute timeout over the heartbeat passes: either would end the first
        // run and give its slot to the next job. So the lease and the timeout outlast the two hours, and the first job
        // holds the only slot throughout, as on a node that renews its lease in time.
        await using var a = await JobNode.StartAsync(
            store,
            worker: true,
            configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 1).Configure(o =>
            {
                o.LeaseDuration = TimeSpan.FromHours(12);
                o.DefaultJobTimeout = TimeSpan.FromDays(1);
            }));
        var ids = new List<JobId>();
        for (var i = 1; i <= 4; i++)
        {
            ids.Add((await a.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
        }

        await a.RunUntilAsync(() => gate.Running == 1, "the first job is running");
        for (var step = 0; step < 12; step++)
        {
            storeClock.Now += TimeSpan.FromMinutes(10);
            await a.RunHeartbeatsAsync();
        }

        (store.Job(ids[0]).State, store.Job(ids[0]).Attempt, gate.MaxRunning).Should().Be(
            (JobState.Processing, 1, 1), "the first job held its lease and the only slot for the two hours");
        a.Logged("HandlerLostLease").Should().BeEmpty("the node never lost the first job's lease");
        ids.Skip(1).Select(id => store.Job(id).State).Should().AllBeEquivalentTo(JobState.Enqueued, "two hours behind a backlog is not Unroutable");
        ids.Skip(1).Select(id => store.Job(id).Attempt).Should().AllBeEquivalentTo(0, "no job behind the backlog has been claimed");
        gate.ReleaseAll();
        await a.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "the backlog ran");
        ids.Should().AllSatisfy(id => store.History(id).Should().NotContain(t => t.To == JobState.Unroutable));
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-60")]
    public async Task RollingDeploy_InWhichTheNodeWithTheHandlerIsReplaced_NeverParksTheJob()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        var oldB = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        await PassAsync(storeClock, TimeSpan.FromMinutes(10), a, oldB);
        await oldB.DisposeAsync();

        for (var minute = 1; minute <= 4; minute++)
        {
            storeClock.Now += TimeSpan.FromMinutes(1);
            await a.RunHeartbeatsAsync();
            store.Job(j).State.Should().Be(JobState.Enqueued, "the old node has not been lost yet");
        }

        await using var newB = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());

        // The first heartbeat is sent from a background loop, so it can land after StartAsync returns. Moving the store's
        // clock before it lands would let a's sweep see a minute in which no running node lists the handler.
        await Eventually.Async(() => newB.Store.HeartbeatCalls > 0, "the new node's first heartbeat reached the store");
        await PassAsync(storeClock, TimeSpan.FromMinutes(30), a, newB);

        store.History(j).Should().NotContain(t => t.To == JobState.Unroutable);
    }

    /// <summary>
    /// Moves the store's clock on a minute at a time, with a whole heartbeat pass of every node after each minute, as
    /// the store sees nodes whose heartbeats come every 20 seconds.
    /// </summary>
    private static async Task PassAsync(ManualClock storeClock, TimeSpan duration, params JobNode[] nodes)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += TimeSpan.FromMinutes(1))
        {
            storeClock.Now += TimeSpan.FromMinutes(1);
            await JobNode.RunHeartbeatsAsync(nodes);
        }
    }

    [Fact]
    [Trait("Req", "REQ-60")]
    public async Task RunningSeveralNodesPasses_LeavesANodeThatHasRunItsPassesIdle_WhileASlowerNodeCatchesUp()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var slow = await JobNode.StartAsync(store, worker: true, claims: false);
        await using var fast = await JobNode.StartAsync(store, worker: true, claims: false);
        await JobNode.RunHeartbeatsAsync([slow, fast]);
        var release = new TaskCompletionSource();
        slow.Store.HoldSweep = release.Task;
        var before = fast.Store.SweepCalls;

        var running = JobNode.RunHeartbeatsAsync([slow, fast]);
        await Eventually.Async(() => fast.Store.SweepCalls >= before + 2, "the fast node ran its two passes");
        await Task.Delay(100, Ct);
        slow.Store.HoldSweep = null;
        release.SetResult();
        await running;

        fast.Store.SweepCalls.Should().Be(before + 2, "tests read and change a node's state once its passes are done, so it must not start another");
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "INV-116")]
    public async Task UnroutableJob_ReturnsOnlyWhenARunningWorkerNodeWithItsHandlerStarts()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        storeClock.Now += _fiveMinutes + _tick;
        await a.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Unroutable);

        await using var other = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<RoutedAlpha, NoopHandler<RoutedAlpha>>());
        await using var web = await JobNode.StartAsync(store, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        await JobNode.RunHeartbeatsAsync([a, other]);
        store.Job(j).State.Should().Be(JobState.Unroutable, "neither a worker without the handler nor a node without the worker returns it");

        storeClock.Now += TimeSpan.FromSeconds(1);
        var returnedAt = storeClock.Now;
        await using var c = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        await Eventually.Async(() => store.Job(j).State != JobState.Unroutable, "the node's first heartbeat returned the job");

        store.History(j).Should().ContainEquivalentOf(new JobTransition
        {
            From = JobState.Unroutable, To = JobState.Enqueued, At = returnedAt, Node = c.Id, Reason = JobTransitionReason.HandlerRegistered,
        });
        await c.RunUntilAsync(() => store.Job(j).State == JobState.Succeeded, "c ran the job");
        store.History(j).Single(t => t.Reason == JobTransitionReason.Claimed).Node.Should().Be(c.Id, "only the node with the handler claims it");
        c.Logged("UnroutableJobsReturned").Should().ContainSingle().Which.Message.Should().Contain("1 Unroutable jobs");
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    public async Task NodeThatStartsWithTheHandlerForMoreThanABatchOfParkedJobs_ReturnsThemAll_ABatchAtATime()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var ids = new List<JobId>();
        for (var i = 0; i < (HeartbeatDuty.BatchSize * 2) + 500; i++)
        {
            ids.Add((await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId);
        }

        await using var a = await JobNode.StartAsync(store, worker: true);
        storeClock.Now += _fiveMinutes + _tick;
        await Eventually.Async(() => ids.All(id => store.Job(id).State == JobState.Unroutable), "a parked every job", () => a.Clock.Advance(a.HeartbeatInterval));

        await using var c = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        await Eventually.Async(() => ids.All(id => store.Job(id).State == JobState.Enqueued), "c returned every job");

        c.Logged("UnroutableJobsReturned").Select(e => e.Message).Should().SatisfyRespectively(
            first => first.Should().Contain("1000 Unroutable jobs"),
            second => second.Should().Contain("1000 Unroutable jobs"),
            last => last.Should().Contain("500 Unroutable jobs"));
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "REQ-60")]
    public async Task FailingReturn_LeavesTheNodeAlive_IsWarnedAbout_AndTheJobComesBackOnceItRecovers()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        storeClock.Now += _fiveMinutes + _tick;
        await a.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Unroutable);

        var nodeClock = new WaitRecordingClock(JobNode.Start);
        await using var c = JobNode.Create(
            store, worker: true, claims: false, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>(), nodeClock: nodeClock);
        c.Store.ReturnFailure = new TimeoutException("the store did not answer");
        await c.Host.StartAsync(Ct);
        await Eventually.Async(() => HeartbeatWaits(c, nodeClock) == 1, "c ended its first heartbeat pass");
        storeClock.Now += TimeSpan.FromMinutes(1);
        var sweeps = c.Store.SweepCalls;
        await RunHeartbeatPassesAsync(c, nodeClock, passes: 2);

        store.Job(j).State.Should().Be(JobState.Unroutable);
        (await ((IJobStore)store).GetNodesAsync(Ct)).Single(r => r.Node == c.Id).LastHeartbeatAt
            .Should().Be(storeClock.Now, "the heartbeat does not wait on the return, so c still counts as alive");
        c.Store.SweepCalls.Should().BeGreaterThan(sweeps, "the sweep runs after a heartbeat that got through");
        var warning = c.Logged("UnroutableReturnFailed").Should().ContainSingle().Subject;
        (warning.Level, warning.EventId.Id).Should().Be((LogLevel.Warning, 2065));
        warning.Exception.Should().BeOfType<TimeoutException>();
        c.Logged("UnroutableReturnStillFailing").Should().NotBeEmpty().And.AllSatisfy(e => e.Level.Should().Be(LogLevel.Debug));

        c.Store.ReturnFailure = null;
        await c.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Enqueued);
        c.Logged("UnroutableReturnRecovered").Should().ContainSingle();
    }

    /// <summary>
    /// Lets the heartbeat duty of a node that waits for its next pass end <paramref name="passes"/> more, moving the
    /// node's clock on by one interval only once the duty waits for it. Moving it while a pass still runs, as
    /// <see cref="JobNode.RunHeartbeatsAsync()"/> does, lets a slow pass, such as the first in a fresh process, see more
    /// time pass than the passes it ran.
    /// </summary>
    private static async Task RunHeartbeatPassesAsync(JobNode node, WaitRecordingClock clock, int passes)
    {
        var ended = HeartbeatWaits(node, clock);
        for (var pass = 1; pass <= passes; pass++)
        {
            clock.Advance(node.HeartbeatInterval);
            await Eventually.Async(() => HeartbeatWaits(node, clock) >= ended + pass, "the heartbeat duty ended a pass and waits for the next");
        }
    }

    private static int HeartbeatWaits(JobNode node, WaitRecordingClock clock) => clock.Waits.Count(w => w == node.HeartbeatInterval);

    [Fact]
    [Trait("Req", "SCN-111")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    public async Task UnroutableJob_ResumesWhenItsHandlerAppears()
    {
        // Given job j named old-report is enqueued; no running node has a handler for it.
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);

        // UnroutableAfter passes and no live node lists old-report: j becomes Unroutable.
        storeClock.Now += _fiveMinutes + _tick;
        await a.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Unroutable);

        // A node starts that has a handler with alias old-report; it claims j and runs it.
        storeClock.Now += TimeSpan.FromHours(1);
        await using var c = await JobNode.StartAsync(store, worker: true, configure: b => b.AddJob<MonthlyReport, NoopHandler<MonthlyReport>>());
        await c.RunUntilAsync(() => store.Job(j).State == JobState.Succeeded, "j ran");

        store.History(j).Select(t => (t.To, t.Reason, t.Node)).Should().Equal(
            (JobState.Enqueued, JobTransitionReason.Created, "old-release"),
            (JobState.Unroutable, JobTransitionReason.Unroutable, a.Id),
            (JobState.Enqueued, JobTransitionReason.HandlerRegistered, c.Id),
            (JobState.Processing, JobTransitionReason.Claimed, c.Id),
            (JobState.Succeeded, JobTransitionReason.Succeeded, c.Id));
        store.Job(j).Attempt.Should().Be(1, "it was never failed or dead-lettered");
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-60")]
    public async Task FailingHeartbeatsAndSweeps_AreWarnedAbout_AndTheirRecoveryIsLogged()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("old-report", "{}", "default"), "old-release", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        await a.RunHeartbeatsAsync();

        a.Store.HeartbeatFailure = new IOException("connection reset");
        storeClock.Now += TimeSpan.FromHours(1);
        var (sweeps, returns) = (a.Store.SweepCalls, a.Store.ReturnCalls);
        await a.RunHeartbeatsOrFailuresAsync();
        await a.RunHeartbeatsOrFailuresAsync();
        (a.Store.SweepCalls, a.Store.ReturnCalls).Should().Be((sweeps, returns), "a node whose heartbeat fails marks and returns nothing");
        store.Job(j).State.Should().Be(JobState.Enqueued);
        a.Logged("NodeHeartbeatFailed")[0].Exception.Should().BeOfType<IOException>();
        a.Logged("NodeHeartbeatStillFailing").Should().NotBeEmpty().And.AllSatisfy(e => e.Level.Should().Be(LogLevel.Debug));

        a.Store.HeartbeatFailure = null;
        a.Store.SweepFailure = new TimeoutException("the store did not answer");
        await a.RunHeartbeatsOrFailuresAsync();
        await Eventually.Async(() => a.Logged("UnroutableSweepFailed").Count > 0, "the sweep failure was warned about", () => a.Clock.Advance(a.HeartbeatInterval));
        a.Logged("NodeHeartbeatRecovered").Should().ContainSingle();
        store.Job(j).State.Should().Be(JobState.Enqueued);

        a.Store.SweepFailure = null;
        await a.RunHeartbeatsAsync();
        store.Job(j).State.Should().Be(JobState.Unroutable);
        a.Logged("UnroutableSweepRecovered").Should().ContainSingle();
        a.Logged("UnroutableSweepFailed").Should().AllSatisfy(e => e.Level.Should().Be(LogLevel.Warning));
        a.Logged("UnroutableSweepFailed")[0].Exception.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public async Task SweepWhoseAnswerIsLost_AfterItMarkedTheJob_IsWarnedAbout_AndTheWarningSaysJobsMayHaveBeenMarked()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var j = (await ((IJobStore)store).CreateJobAsync(new NewJob("sned-welcome-email", "{}", "default"), "web", Ct)).JobId;
        await using var a = await JobNode.StartAsync(store, worker: true);
        await a.RunHeartbeatsAsync();
        a.Store.SweepAnswerLost = new IOException("connection reset");

        storeClock.Now += _fiveMinutes + _tick;
        await Eventually.Async(() => a.Logged("UnroutableSweepFailed").Count > 0, "the sweep failure was warned about", () => a.Clock.Advance(a.HeartbeatInterval));

        store.Job(j).State.Should().Be(JobState.Unroutable, "the store marked it before the answer was lost");
        a.Logged("JobsUnroutable").Should().BeEmpty("the node never heard which jobs were marked");
        a.Logged("UnroutableSweepFailed")[0].Message.Should().Contain("may still have marked some jobs Unroutable")
            .And.Contain("look for Unroutable jobs");
    }

    [Fact]
    [Trait("Req", "REQ-60")]
    public async Task StoppedWorker_SendsNoMoreHeartbeats_AndItsRecordStays()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var a = await JobNode.StartAsync(store, worker: true);
        await a.RunHeartbeatsAsync();
        var id = a.Id;
        await a.DisposeAsync();
        var heartbeats = a.Store.HeartbeatCalls;

        for (var i = 0; i < 20; i++)
        {
            a.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(1, Ct);
        }

        a.Store.HeartbeatCalls.Should().Be(heartbeats);
        var record = (await ((IJobStore)store).GetNodesAsync(Ct)).Should().ContainSingle().Subject;
        (record.Node, record.LastHeartbeatAt).Should().Be((id, JobNode.Start));
        record.Names.Should().Contain(["PlainJob", "send-welcome-email", "welcome-email", "SendWelcome"]);
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "REQ-40")]
    public async Task UnroutableJobsReturnOnceARunningWorkerListsThem_AndNothingFails_ForRandomNodeStartsStopsAndHandlerSets()
    {
        string[] names = ["alpha", "beta-v2", "beta", "gamma"];
        await RandomCases.ForAllAsync(8, async random =>
        {
            var storeClock = new ManualClock(JobNode.Start);
            var store = new InMemoryJobStore(storeClock);
            var running = new List<(JobNode Node, bool Worker, HashSet<string> Names)>();
            var handlers = new Dictionary<string, HashSet<string>>();
            var workerIds = new HashSet<string>();
            var ids = new List<JobId>();
            try
            {
                for (var step = 0; step < 24; step++)
                {
                    var action = step == 0 ? 0 : random.Next(20);
                    switch (action)
                    {
                        case < 5 when running.Count < 4:
                        {
                            var worker = step == 0 || random.Next(4) > 0;
                            var alpha = random.Chance();
                            var beta = random.Chance();
                            var node = await JobNode.StartAsync(store, worker, configure: b =>
                            {
                                if (alpha)
                                {
                                    b.AddJob<RoutedAlpha, NoopHandler<RoutedAlpha>>();
                                }

                                if (beta)
                                {
                                    b.AddJob<RoutedBeta, NoopHandler<RoutedBeta>>();
                                }
                            });
                            var listed = new HashSet<string>();
                            if (worker && alpha)
                            {
                                listed.Add("alpha");
                            }

                            if (worker && beta)
                            {
                                listed.UnionWith(["beta-v2", "beta"]);
                            }

                            running.Add((node, worker, listed));
                            handlers[node.Id] = listed;
                            if (worker)
                            {
                                workerIds.Add(node.Id);
                            }

                            break;
                        }

                        case < 8 when running.Count > 0:
                        {
                            var stopping = random.Pick(running);
                            running.Remove(stopping);
                            await stopping.Node.DisposeAsync();
                            break;
                        }

                        case < 13:
                            ids.Add((await ((IJobStore)store).CreateJobAsync(new NewJob(random.Pick(names), "{}", "default"), "client", Ct)).JobId);
                            break;

                        default:
                            storeClock.Now += TimeSpan.FromMinutes(random.Next(2, 8));
                            break;
                    }

                    var workers = running.Where(n => n.Worker).Select(n => n.Node).ToList();
                    if (workers.Count > 0)
                    {
                        await JobNode.RunHeartbeatsAsync(workers);
                    }

                    var listedNow = running.SelectMany(n => n.Names).ToHashSet();
                    foreach (var id in ids)
                    {
                        var job = store.Job(id);
                        var history = store.History(id);
                        if (job.State == JobState.Unroutable)
                        {
                            listedNow.Should().NotContain(job.Name, "a running worker that lists the name has returned the job");
                        }

                        history[^1].To.Should().Be(job.State);
                        for (var i = 1; i < history.Count; i++)
                        {
                            history[i].From.Should().Be(history[i - 1].To, "each transition starts where the last one ended");
                            history[i].At.Should().BeOnOrAfter(history[i - 1].At);
                        }

                        history.Should().NotContain(t => t.To == JobState.Failed || t.To == JobState.DeadLettered);
                        foreach (var transition in history.Skip(1))
                        {
                            workerIds.Should().Contain(transition.Node, "only worker nodes change a stored job");
                            switch (transition.Reason)
                            {
                                case JobTransitionReason.Claimed:
                                case JobTransitionReason.HandlerRegistered:
                                    handlers[transition.Node].Should().Contain(job.Name, "only a node with the handler claims or returns it");
                                    break;
                                case JobTransitionReason.Unroutable:
                                    transition.From.Should().Be(JobState.Enqueued);
                                    break;
                            }
                        }
                    }
                }
            }
            finally
            {
                foreach (var node in running)
                {
                    await node.Node.DisposeAsync();
                }
            }
        });
    }
}
