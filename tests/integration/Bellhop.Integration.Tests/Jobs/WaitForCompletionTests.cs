using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Waiting for a job to finish: the wait returns at the job's outcome, at once when this node finished it and at the
/// next read when another did, or when the timeout passes, with its time on the node's fake clock. Jobs finished
/// elsewhere are written straight to the store, as another node would write them, so the waiting node's clock moves
/// only its own wait.
/// </summary>
public sealed class WaitForCompletionTests
{
    private static readonly TimeSpan _poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    // Long enough that a wait that should return at once and does not is seen as stuck, not slow.
    private static readonly TimeSpan _stuck = TimeSpan.FromSeconds(10);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A client node that only waits, on an in-memory store that the test changes as other nodes would.</summary>
    private sealed class Waiter : IAsyncDisposable
    {
        // The node's metrics samples come a day apart, the longest NodeSampleInterval, so none is taken in a test, and
        // the waits for them are left out of the timers counted here, which are then the wait's own. The sampler's wait
        // is a day less the moments since its reading, which the clock may have moved by when the wait starts, so it is
        // told apart by its length: no wait of a test here comes near a day.
        private static readonly TimeSpan _sampleInterval = TimeSpan.FromDays(1);
        private static readonly TimeSpan _shortestSampleWait = _sampleInterval - TimeSpan.FromHours(1);

        private int _timersSeen;

        private Waiter(JobNode node, InMemoryJobStore store, ManualClock storeClock)
        {
            Node = node;
            Store = store;
            StoreClock = storeClock;
            Start = node.Clock.GetUtcNow();
        }

        public JobNode Node { get; }

        public InMemoryJobStore Store { get; }

        public ManualClock StoreClock { get; }

        public DateTimeOffset Start { get; }

        public TimeSpan Elapsed => Node.Clock.GetUtcNow() - Start;

        public IReadOnlyList<TimeSpan> Waits => [.. WaitTimers.Select(t => t.DueTime)];

        private List<(DateTimeOffset StartedAt, TimeSpan DueTime, bool LimitsACall, Type? StartedBy)> WaitTimers =>
            [.. Node.Timers!.Timers.Where(t => t.DueTime < _shortestSampleWait)];

        public static async Task<Waiter> StartAsync(Action<BellhopBuilder>? configure = null)
        {
            var storeClock = new ManualClock(JobNode.Start);
            var store = new InMemoryJobStore(storeClock);
            var node = await JobNode.StartAsync(
                store,
                configure: b =>
                {
                    b.Configure(o => o.NodeSampleInterval = _sampleInterval);
                    configure?.Invoke(b);
                },
                recordTimers: true);
            return new Waiter(node, store, storeClock);
        }

        public async Task<(JobId Id, ClaimedJob Claim)> ProcessingAsync()
        {
            var id = (await Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            return (id, (await Store.ClaimJobByIdAsync(id, "node-b", _lease, Ct)).Claimed!);
        }

        public async Task SucceedAsync(JobId id, ClaimedJob claim) =>
            (await Store.EndRunAsync(id, claim.LeaseToken, "node-b", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        /// <summary>Waits until the wait has started its next timer, or returned; that timer's wait, or null.</summary>
        public async Task<TimeSpan?> NextWaitAsync(Task wait)
        {
            await Eventually.Async(() => wait.IsCompleted || WaitTimers.Count > _timersSeen, "the wait started its next timer, or returned");
            return WaitTimers is { } timers && timers.Count > _timersSeen ? timers[_timersSeen++].DueTime : null;
        }

        /// <summary>
        /// Waits for the wait's next timer and moves the clock to its end, first doing <paramref name="before"/> when
        /// given. Returns the timer's wait, or null when the wait returned instead.
        /// </summary>
        public async Task<TimeSpan?> RunNextWaitAsync(Task wait, Func<Task>? before = null)
        {
            if (await NextWaitAsync(wait) is not { } due)
            {
                return null;
            }

            if (before is not null)
            {
                await before();
            }

            Node.Clock.Advance(due);
            return due;
        }

        public ValueTask DisposeAsync() => Node.DisposeAsync();
    }

    /// <summary>How many jobs this node's completion waits are watching; none once every wait has returned.</summary>
    private static int WatchedJobs(JobNode node) => node.Host.Services.GetRequiredService<JobCompletions>().WatchedJobs;

    /// <summary>A worker node with the wait jobs, one of them claimed and held, and a waiter on the same node.</summary>
    private static async Task<(JobNode Node, WaitGate Gate, JobId Id)> RunningAsync(
        bool fails = false, int maxAttempts = 5, Action<BellhopBuilder>? configure = null)
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.AddWaitJobs(gate);
            configure?.Invoke(b);
        });
        var id = (await node.Client.EnqueueAsync(new WaitJob(1, fails), new EnqueueOptions { MaxAttempts = maxAttempts, Timeout = TimeSpan.FromDays(30) }, Ct)).JobId;
        await node.RunUntilAsync(() => gate.Running == 1, "the handler started");
        return (node, gate, id);
    }

    public static TheoryData<JobState> Outcomes => new(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Outcomes))]
    public async Task AJobFinishedOnTheWaitingNode_EndsTheWaitAtItsOutcome_WithoutTheClockMoving(JobState outcome)
    {
        var (node, gate, id) = await RunningAsync(fails: outcome != JobState.Succeeded, maxAttempts: outcome == JobState.DeadLettered ? 1 : 3);
        await using var _ = node;
        try
        {
            var at = node.Clock.GetUtcNow();
            var wait = node.Client.WaitForCompletionAsync(id, _hour, Ct);
            await Task.Delay(50, Ct);
            wait.IsCompleted.Should().BeFalse("the job is still running");
            if (outcome == JobState.Cancelled)
            {
                (await node.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing, "the cancellation of a running job is a request");
            }

            gate.Release(1);
            var job = await wait.WaitAsync(_stuck, Ct);

            (job!.Id, job.State).Should().Be((id, outcome));
            node.Clock.GetUtcNow().Should().Be(at, "a job that finishes on this node wakes the wait at once, before any poll");
            WatchedJobs(node).Should().Be(0);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "REQ-143")]
    public async Task ACancelledContinuation_WakesItsWaiter_WithoutTheClockMoving()
    {
        var (node, gate, parent) = await RunningAsync();
        await using var _ = node;
        var child = (await node.Client.ContinueWithAsync(parent, new PlainJob("child", 1), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var at = node.Clock.GetUtcNow();
        var wait = node.Client.WaitForCompletionAsync(child, _hour, Ct);

        gate.Release(1);
        var job = await wait.WaitAsync(_stuck, Ct);

        job!.State.Should().Be(JobState.Cancelled, "the parent succeeded, so its OnFailure continuation is cancelled");
        node.Clock.GetUtcNow().Should().Be(at);
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task AFinishBetweenTheReadAndTheWait_IsNotMissed()
    {
        var events = new EventLog();
        var (node, gate, id) = await RunningAsync(configure: b => b.AddObserver<RecordingObserver>(events));
        await using var _ = node;
        var first = true;
        node.Store.ChangeJob = job =>
        {
            if (first && job.Id == id)
            {
                // The read saw the job processing; it finishes, and its signal comes, before the wait starts.
                first = false;
                gate.Release(1);
                SpinWait.SpinUntil(() => events.Of(id).Any(e => e.Event == "OnSucceeded"), _stuck).Should().BeTrue();
            }

            return job;
        };
        var at = node.Clock.GetUtcNow();

        var job = await Task.Run(() => node.Client.WaitForCompletionAsync(id, _hour, Ct), Ct).WaitAsync(_stuck, Ct);

        job!.State.Should().Be(JobState.Succeeded);
        node.Clock.GetUtcNow().Should().Be(at, "the watch was in place before the read, so the signal was kept for the wait");
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task ATimeoutOfAFractionOfAMillisecond_WaitsAWholeMillisecond_AndReturnsOnceTheClockPassesIt_WithoutReadingInALoop()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, _) = await waiter.ProcessingAsync();

        // On a thread of its own, so a wait that reads in a tight loop fails the test instead of holding its thread.
        var wait = Task.Run(() => waiter.Node.Client.WaitForCompletionAsync(id, TimeSpan.FromTicks(5_000), Ct), Ct);
        (await waiter.RunNextWaitAsync(wait)).Should().Be(TimeSpan.FromMilliseconds(1), "a timer of less than a millisecond would fire at once");

        (await wait.WaitAsync(_stuck, Ct))!.State.Should().Be(JobState.Processing);
        waiter.Waits.Should().Equal(TimeSpan.FromMilliseconds(1));
        waiter.Node.Store.JobReads.Should().Be(2, "a read at the start and one when the timeout passed");
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task APollIntervalOfAFractionOfAMillisecond_WaitsAWholeMillisecondBetweenReads()
    {
        await using var waiter = await Waiter.StartAsync(b => b.Configure(o => o.PollInterval = TimeSpan.FromTicks(1_000)));
        var (id, claim) = await waiter.ProcessingAsync();

        var wait = Task.Run(() => waiter.Node.Client.WaitForCompletionAsync(id, Timeout.InfiniteTimeSpan, Ct), Ct);
        (await waiter.RunNextWaitAsync(wait)).Should().Be(TimeSpan.FromMilliseconds(1));
        (await waiter.RunNextWaitAsync(wait, () => waiter.SucceedAsync(id, claim))).Should().Be(TimeSpan.FromMilliseconds(1));

        (await wait.WaitAsync(_stuck, Ct))!.State.Should().Be(JobState.Succeeded);
        waiter.Node.Store.JobReads.Should().Be(3, "one read for each millisecond the clock moved, and the first");
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task AJobThatDoesNotFinish_EndsTheWaitWhenTheTimeoutPasses_AndNoEarlier_ReadingItThen()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, TimeSpan.FromMilliseconds(3_500), Ct);
        for (var i = 0; i < 4; i++)
        {
            wait.IsCompleted.Should().BeFalse($"{waiter.Elapsed} of 3.5 s has passed");
            (await waiter.RunNextWaitAsync(wait)).Should().NotBeNull();
        }

        var job = await wait;
        job!.State.Should().Be(JobState.Processing, "the job had not finished when the timeout passed");
        waiter.Elapsed.Should().Be(TimeSpan.FromMilliseconds(3_500));
        waiter.Waits.Should().Equal(_poll, _poll, _poll, TimeSpan.FromMilliseconds(500));
        waiter.Node.Store.JobReads.Should().Be(5, "a read at the start, at each poll and when the timeout passed");

        await waiter.SucceedAsync(id, claim);
        job.State.Should().Be(JobState.Processing, "a finish just after the timeout is not the wait's");
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    [InlineData(0, 1_000)]
    [InlineData(1, 2_000)]
    [InlineData(2, 2_400)]
    public async Task AJobFinishedElsewhere_IsSeenAtTheNextRead_SoonerWhenTheTimeoutIsNearer(int finishedDuringWait, int seenAtMs)
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, TimeSpan.FromMilliseconds(2_400), Ct);
        for (var i = 0; !wait.IsCompleted; i++)
        {
            await waiter.RunNextWaitAsync(wait, i == finishedDuringWait ? () => waiter.SucceedAsync(id, claim) : null);
        }

        (await wait)!.State.Should().Be(JobState.Succeeded);
        waiter.Elapsed.Should().Be(TimeSpan.FromMilliseconds(seenAtMs), "the next read after the finish saw it, the last one when the timeout passed");
        waiter.Waits.Should().Equal(new[] { _poll, _poll, TimeSpan.FromMilliseconds(400) }.Take(finishedDuringWait + 1));
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    public async Task AJobFinishedByASecondNode_IsSeenByTheWaitingNodesNextRead()
    {
        var gate = new WaitGate();
        await using var waiter = await Waiter.StartAsync();
        await using var worker = await JobNode.StartAsync(waiter.Store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var id = (await worker.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await worker.RunUntilAsync(() => gate.Running == 1, "the second node runs the job");
            var wait = waiter.Node.Client.WaitForCompletionAsync(id, _hour, Ct);

            await waiter.RunNextWaitAsync(wait, async () =>
            {
                gate.Release(1);
                await Eventually.Async(() => waiter.Store.Job(id).State == JobState.Succeeded, "the second node finished the job");
            });

            (await wait.WaitAsync(_stuck, Ct))!.State.Should().Be(JobState.Succeeded);
            waiter.Elapsed.Should().Be(_poll, "the waiting node is not told; it sees the finish at its next read");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "REQ-129")]
    public async Task AFailedAttemptThatWillBeRetried_DoesNotEndTheWait_WhichReturnsAtTheFinalOutcome()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();
        (await waiter.Store.EndRunAsync(id, claim.LeaseToken, "node-b", RunOutcome.Failed(_failure, TimeSpan.FromSeconds(10), JobTransitionReason.Failed), Ct))
            .Should().NotBeNull();

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, _hour, Ct);
        await waiter.RunNextWaitAsync(wait);
        await waiter.RunNextWaitAsync(wait, async () =>
        {
            waiter.StoreClock.Now += TimeSpan.FromSeconds(10);
            (await waiter.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-b", Ct)).Promoted.Should().Equal(id);
            var retry = (await waiter.Store.ClaimJobByIdAsync(id, "node-b", _lease, Ct)).Claimed!;
            (await waiter.Store.EndRunAsync(id, retry.LeaseToken, "node-b", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct))
                .Should().NotBeNull();
        });

        var job = await wait.WaitAsync(_stuck, Ct);
        (job!.State, job.Attempt).Should().Be((JobState.DeadLettered, 2));
        waiter.Node.Store.JobReads.Should().Be(3, "the read that found it Failed did not end the wait");
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "REQ-129")]
    public async Task AJobStillWaitingForItsRetry_IsReturnedAsFailed_WhenTheTimeoutPasses()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();
        (await waiter.Store.EndRunAsync(id, claim.LeaseToken, "node-b", RunOutcome.Failed(_failure, _hour, JobTransitionReason.Failed), Ct)).Should().NotBeNull();

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, TimeSpan.FromMilliseconds(1_500), Ct);
        while (await waiter.RunNextWaitAsync(wait) is not null)
        {
        }

        (await wait)!.State.Should().Be(JobState.Failed);
        waiter.Elapsed.Should().Be(TimeSpan.FromMilliseconds(1_500));
    }

    [Theory]
    [Trait("Req", "REQ-155")]
    [MemberData(nameof(Outcomes))]
    public async Task AJobAlreadyFinished_IsReturnedAtOnce_WithoutAnyWait(JobState outcome)
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();
        if (outcome == JobState.Cancelled)
        {
            id = (await waiter.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            (await waiter.Store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
        }
        else if (outcome == JobState.Succeeded)
        {
            await waiter.SucceedAsync(id, claim);
        }
        else
        {
            (await waiter.Store.EndRunAsync(id, claim.LeaseToken, "node-b", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct))
                .Should().NotBeNull();
        }

        var job = await waiter.Node.Client.WaitForCompletionAsync(id, _hour, Ct).WaitAsync(_stuck, Ct);

        job!.State.Should().Be(outcome);
        waiter.Waits.Should().BeEmpty();
        waiter.Node.Store.JobReads.Should().Be(1);
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    public async Task AnIdNoJobHas_IsNull_AtOnce()
    {
        await using var waiter = await Waiter.StartAsync();

        (await waiter.Node.Client.WaitForCompletionAsync(new JobId("0000000000000000042"), _hour, Ct).WaitAsync(_stuck, Ct)).Should().BeNull();

        waiter.Waits.Should().BeEmpty();
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "REQ-144")]
    public async Task AJobDeletedWhileWaiting_IsNull_AtTheNextRead()
    {
        await using var waiter = await Waiter.StartAsync();
        var id = (await waiter.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, _hour, Ct);
        await waiter.RunNextWaitAsync(wait, async () => (await waiter.Store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull());

        (await wait.WaitAsync(_stuck, Ct)).Should().BeNull();
        waiter.Elapsed.Should().Be(_poll);
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    public async Task ATimeoutOfZero_ReadsTheJobOnce_AndReturnsIt()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, _) = await waiter.ProcessingAsync();

        var job = await waiter.Node.Client.WaitForCompletionAsync(id, TimeSpan.Zero, Ct).WaitAsync(_stuck, Ct);

        job!.State.Should().Be(JobState.Processing);
        waiter.Waits.Should().BeEmpty();
        waiter.Node.Store.JobReads.Should().Be(1);
    }

    public static TheoryData<string> EndlessTimeouts => new("infinite", "max");

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(EndlessTimeouts))]
    public async Task AnInfiniteOrLargestTimeout_WaitsPollByPoll_UntilTheJobFinishes(string kind)
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, claim) = await waiter.ProcessingAsync();

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, kind == "infinite" ? Timeout.InfiniteTimeSpan : TimeSpan.MaxValue, Ct);
        for (var i = 0; i < 25; i++)
        {
            await waiter.RunNextWaitAsync(wait);
            wait.IsCompleted.Should().BeFalse();
        }

        await waiter.RunNextWaitAsync(wait, () => waiter.SucceedAsync(id, claim));

        (await wait.WaitAsync(_stuck, Ct))!.State.Should().Be(JobState.Succeeded);
        waiter.Waits.Should().HaveCount(26).And.OnlyContain(w => w == _poll, "no timer is longer than the poll interval, however long the timeout");
    }

    public static TheoryData<string> NegativeTimeouts => new("one tick", "two milliseconds", "min");

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(NegativeTimeouts))]
    public async Task ANegativeTimeoutOtherThanInfinite_IsRejected_BeforeAnyRead(string kind)
    {
        await using var waiter = await Waiter.StartAsync();
        var timeout = kind switch
        {
            "one tick" => TimeSpan.FromTicks(-1),
            "two milliseconds" => TimeSpan.FromMilliseconds(-2),
            _ => TimeSpan.MinValue,
        };

        var thrown = await FluentActions.Awaiting(() => waiter.Node.Client.WaitForCompletionAsync(new JobId("0000000000000000001"), timeout, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        thrown.Which.ParamName.Should().Be("timeout");
        waiter.Node.Store.JobReads.Should().Be(0);
        await FluentActions.Awaiting(() => waiter.Node.Client.WaitForCompletionAsync(null!, _hour, Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    public async Task ACancelledToken_EndsTheWait_BeforeTheCallAndWhileItWaits()
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, _) = await waiter.ProcessingAsync();
        using var before = new CancellationTokenSource();
        await before.CancelAsync();
        using var during = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await FluentActions.Awaiting(() => waiter.Node.Client.WaitForCompletionAsync(id, _hour, before.Token)).Should().ThrowAsync<OperationCanceledException>();
        waiter.Node.Store.JobReads.Should().Be(0);
        var wait = waiter.Node.Client.WaitForCompletionAsync(id, _hour, during.Token);
        await Eventually.Async(() => waiter.Waits.Count == 1, "the wait started its timer");
        await during.CancelAsync();

        await FluentActions.Awaiting(() => wait.WaitAsync(_stuck, Ct)).Should().ThrowAsync<OperationCanceledException>();
        waiter.Node.Clock.GetUtcNow().Should().Be(waiter.Start, "the cancellation ended the wait, not its timer");
        waiter.Node.Logged("JobReadFailed").Should().BeEmpty("the caller's cancellation is not a failure");
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-19")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreReadThatFails_IsLoggedWithTheJobId_AndThrown_AtTheFirstReadOrALaterOne(bool later)
    {
        await using var waiter = await Waiter.StartAsync();
        var (id, _) = await waiter.ProcessingAsync();
        var failure = new IOException("connection reset");
        if (!later)
        {
            waiter.Node.Store.ReadFailure = failure;
        }

        var wait = waiter.Node.Client.WaitForCompletionAsync(id, _hour, Ct);
        if (later)
        {
            await waiter.RunNextWaitAsync(wait, () =>
            {
                waiter.Node.Store.ReadFailure = failure;
                return Task.CompletedTask;
            });
        }

        (await FluentActions.Awaiting(() => wait.WaitAsync(_stuck, Ct)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        var entry = waiter.Node.Logged("JobReadFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Level, entry.Exception).Should().Be((2002, LogLevel.Error, (Exception?)failure));
        entry.Message.Should().Contain(id.Value);
        WatchedJobs(waiter.Node).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "REQ-146")]
    public async Task InInlineMode_TheWaitReturnsAtOnce_ForTheJobHasFinishedWhenTheEnqueueReturns()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution(), recordTimers: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;
        var job = await node.Client.WaitForCompletionAsync(id, _hour, Ct).WaitAsync(_stuck, Ct);

        job!.State.Should().Be(JobState.Succeeded);
        node.Timers!.Timers.Where(t => t.DueTime == _poll).Should().BeEmpty("the wait read the job once and found it finished");
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task ManyWaitersAndJobsFinishingAtRandomMoments_AllReturnAtTheirJobsOutcome_AndLeaveNoWatch()
    {
        await RandomCases.ForAllAsync(5, async random =>
        {
            const int jobs = 12;
            var gate = new WaitGate();
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = jobs));
            try
            {
                var ids = new List<JobId>();
                for (var n = 0; n < jobs; n++)
                {
                    ids.Add((await node.Client.EnqueueAsync(new WaitJob(n), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct)).JobId);
                }

                await node.RunUntilAsync(() => gate.Running == jobs, "every job is running");
                var at = node.Clock.GetUtcNow();
                var steps = Enumerable.Range(0, jobs).SelectMany(n => new (int Job, bool Release)[] { (n, true), (n, false), (n, false), (n, false) })
                    .OrderBy(_ => random.Next())
                    .ToList();
                var waits = new List<Task<JobInfo?>>();
                foreach (var batch in steps.Chunk(4))
                {
                    await Task.WhenAll(batch.Select(step => Task.Run(
                        () =>
                        {
                            if (step.Release)
                            {
                                gate.Release(step.Job);
                            }
                            else
                            {
                                lock (waits)
                                {
                                    waits.Add(node.Client.WaitForCompletionAsync(ids[step.Job], Timeout.InfiniteTimeSpan, Ct));
                                }
                            }
                        },
                        Ct)));
                    await Task.Delay(random.Next(0, 3), Ct);
                }

                var jobsInfos = await Task.WhenAll(waits).WaitAsync(_stuck, Ct);
                jobsInfos.Should().HaveCount(jobs * 3).And.OnlyContain(j => j!.State == JobState.Succeeded, "no wait was missed or stuck");
                node.Clock.GetUtcNow().Should().Be(at, "every wait was woken or read its job finished, none by a poll");
                WatchedJobs(node).Should().Be(0);
            }
            finally
            {
                gate.ReleaseAll();
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task ForRandomFinishesElsewhere_TheWaitReturnsAtTheEarlierOfTheTimeoutAndTheFirstReadAfterTheFinish()
    {
        await RandomCases.ForAllAsync(40, async random =>
        {
            await using var waiter = await Waiter.StartAsync();
            var (id, claim) = await waiter.ProcessingAsync();
            var timeout = TimeSpan.FromMilliseconds(random.Next(0, 5_001));
            var finish = TimeSpan.FromMilliseconds(random.Next(1, 6_001));
            var finished = false;

            var wait = waiter.Node.Client.WaitForCompletionAsync(id, timeout, Ct);
            while (await waiter.NextWaitAsync(wait) is { } due)
            {
                var end = waiter.Elapsed + due;
                if (!finished && finish <= end)
                {
                    // Another node finishes the job at its moment, before the timer that it falls within ends.
                    waiter.Node.Clock.Advance(finish - waiter.Elapsed);
                    await waiter.SucceedAsync(id, claim);
                    finished = true;
                }

                waiter.Node.Clock.Advance(end - waiter.Elapsed);
            }

            var job = await wait;

            // The wait reads at the start, at every poll, and when the timeout passes.
            var reads = new List<TimeSpan> { TimeSpan.Zero };
            while (reads[^1] < timeout)
            {
                reads.Add(reads[^1] + _poll < timeout ? reads[^1] + _poll : timeout);
            }

            var expected = reads.FirstOrDefault(r => r >= finish, timeout);
            var what = $"timeout {timeout.TotalMilliseconds} ms, finished at {finish.TotalMilliseconds} ms";
            waiter.Elapsed.Should().Be(expected, what);
            job!.State.Should().Be(finish <= expected ? JobState.Succeeded : JobState.Processing, what);
            if (finish <= timeout)
            {
                (waiter.Elapsed - finish).Should().BeLessThan(_poll, $"{what}: a finish elsewhere is seen within one poll interval");
            }

            WatchedJobs(waiter.Node).Should().Be(0);
        });
    }

    [Fact]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    public async Task ForRandomFinishesOnTheNode_TheWaitReturnsExactlyAtTheEarlierOfTheFinishAndTheTimeout()
    {
        await RandomCases.ForAllAsync(30, async random =>
        {
            // Polls an hour apart, so the wait's one timer is its timeout's and nothing else of the node's matches it.
            var gate = new WaitGate();
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var id = (await store.CreateJobAsync(new NewJob("WaitJob", "{\"Number\":1,\"Throw\":false}", "default", timeout: TimeSpan.FromDays(30)), "client", Ct)).JobId;
            var node = JobNode.Create(store, worker: true, recordTimers: true, configure: b => b.AddWaitJobs(gate).Configure(o => o.PollInterval = _hour));
            await node.Host.StartAsync(Ct);
            await using var _ = node;
            try
            {
                await Eventually.Async(() => gate.Running == 1, "the first claim pass took the job");
                var timeout = TimeSpan.FromMilliseconds((random.Next(1, 5) * 1_000) + random.Next(1, 1_000));
                var finish = TimeSpan.FromMilliseconds(random.Next(1, 6_001));
                var start = node.Clock.GetUtcNow();

                var wait = node.Client.WaitForCompletionAsync(id, timeout, Ct);
                await Eventually.Async(() => node.Timers!.StartsOf(timeout).Count == 1, "the wait started its timer");
                if (finish < timeout)
                {
                    node.Clock.Advance(finish);
                    gate.Release(1);
                }
                else
                {
                    node.Clock.Advance(timeout);
                }

                var job = await wait.WaitAsync(_stuck, Ct);
                var what = $"timeout {timeout.TotalMilliseconds} ms, finished at {finish.TotalMilliseconds} ms";
                (node.Clock.GetUtcNow() - start).Should().Be(finish < timeout ? finish : timeout, what);
                job!.State.Should().Be(finish < timeout ? JobState.Succeeded : JobState.Processing, what);
                WatchedJobs(node).Should().Be(0);
            }
            finally
            {
                gate.ReleaseAll();
            }
        });
    }
}
