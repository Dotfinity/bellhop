using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// What a handler's progress reports do: the latest one is stored on the job while the run holds it, on a worker and
/// inline; reports made while one is being written are coalesced to the latest; and a report the store refuses or cannot
/// write never fails the handler, while the run's cancellation cancels it. In-memory store, fake clocks.
/// </summary>
public sealed class ProgressTests
{
    private const string _marker = "zq";

    private static readonly EnqueueOptions _noTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<double> InvalidFractions =>
        new(-0.1, 1.1, double.NaN, double.PositiveInfinity, double.NegativeInfinity, Math.BitDecrement(0.0), Math.BitIncrement(1.0));

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    public async Task WhileTheJobIsProcessing_ItsLatestReportIsItsProgress_AReportWithoutAMessageLeavesNone_AndTheProgressOutlivesTheRun()
    {
        var storeClock = new ManualClock(JobNode.Start.AddMinutes(42));
        var store = new InMemoryJobStore(storeClock);
        var (halfway, resume, mostly, finish) = (NewGate(), NewGate(), NewGate(), NewGate());
        var script = new FlowScript().On("work", async (ctx, _, ct) =>
        {
            await ctx.ReportProgressAsync(0.5, "copying files");
            halfway.TrySetResult();
            await resume.Task.WaitAsync(ct);
            await ctx.ReportProgressAsync(0.8);
            mostly.TrySetResult();
            await finish.Task.WaitAsync(ct);
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(script));
        try
        {
            var id = (await node.Client.EnqueueAsync(new FlowJob("work"), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => halfway.Task.IsCompleted, "the handler reported half way");

            var reported = store.Job(id);
            reported.State.Should().Be(JobState.Processing, "a report changes no state");
            reported.Progress.Should().BeEquivalentTo(
                new JobProgress { Fraction = 0.5, Message = "copying files", Attempt = 1, ReportedAt = storeClock.Now },
                "the store's clock, not the node's, times the report");

            storeClock.Now += TimeSpan.FromMinutes(1);
            resume.SetResult();
            await mostly.Task.WaitAsync(_within, Ct);

            var replaced = store.Job(id);
            replaced.State.Should().Be(JobState.Processing);
            replaced.Progress.Should().BeEquivalentTo(
                new JobProgress { Fraction = 0.8, Message = null, Attempt = 1, ReportedAt = storeClock.Now },
                "a report replaces the whole progress, so one without a message leaves none");

            finish.SetResult();
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            store.Job(id).Progress.Should().BeEquivalentTo(replaced.Progress, "the job keeps its last progress once it has run");
            node.Store.ProgressWrites.Should().Equal((0.5, "copying files"), (0.8, null));
        }
        finally
        {
            resume.TrySetResult();
            finish.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "REQ-146")]
    public async Task UnderInlineExecution_TheHandlersReports_AreStoredOnTheJob_WhileTheCallRunsIt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        (JobState State, JobProgress? Progress)? whileRunning = null;
        var script = new FlowScript().On("inline", async (ctx, _, ct) =>
        {
            await ctx.ReportProgressAsync(0.5, "inline half");
            var job = (await store.GetJobAsync(ctx.JobId, ct))!;
            whileRunning = (job.State, job.Progress);
            await ctx.ReportProgressAsync(0.8);
        });
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution().AddFlowJobs(script));

        var id = (await node.Client.EnqueueAsync(new FlowJob("inline"), ct: Ct)).JobId;

        whileRunning.Should().NotBeNull("the handler ran in the call");
        whileRunning!.Value.State.Should().Be(JobState.Processing);
        whileRunning.Value.Progress.Should().BeEquivalentTo(
            new JobProgress { Fraction = 0.5, Message = "inline half", Attempt = 1, ReportedAt = storeClock.Now });
        var job = store.Job(id);
        job.State.Should().Be(JobState.Succeeded);
        job.Progress.Should().BeEquivalentTo(new JobProgress { Fraction = 0.8, Message = null, Attempt = 1, ReportedAt = storeClock.Now });
        node.Store.ProgressWrites.Should().Equal((0.5, "inline half"), (0.8, null));
    }

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    public async Task ReportsMadeWhileOneIsWritten_AreCoalescedToTheLatest_WhichIsWrittenNext_AndTheirTasksEndWithThatWrite()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var handler = new HeldHandler();
        var writes = new HeldWrites(2);
        await using var node = await StartWorkerAsync(store, handler);
        node.Store.BeforeProgress = writes.WaitAsync;
        try
        {
            var id = await StartHeldAsync(node, handler);
            var context = handler.Context;

            var a = context.ReportProgressAsync(0.1, "a");
            var b = context.ReportProgressAsync(0.2, "b");
            var c = context.ReportProgressAsync(0.3, "c");
            var d = context.ReportProgressAsync(0.4, "d");

            node.Store.ProgressWrites.Should().Equal([(0.1, "a")], "one write is in flight at a time");
            new[] { a, b, c, d }.Should().AllSatisfy(t => t.IsCompleted.Should().BeFalse("no write has ended"));

            writes.Release(0);
            await writes.Entered(1).WaitAsync(_within, Ct);
            await a.WaitAsync(_within, Ct);

            node.Store.ProgressWrites.Should().Equal([(0.1, "a"), (0.4, "d")], "B and C were replaced by D while A was written");
            store.Job(id).Progress!.Message.Should().Be("a");
            new[] { b, c, d }.Should().AllSatisfy(t => t.IsCompleted.Should().BeFalse("they end with D's write, which is in flight"));

            writes.Release(1);
            await Task.WhenAll(b, c, d).WaitAsync(_within, Ct);

            new[] { a, b, c, d }.Should().AllSatisfy(t => t.IsCompletedSuccessfully.Should().BeTrue());
            node.Store.ProgressWrites.Should().HaveCount(2, "the replaced reports were never written");
            var progress = store.Job(id).Progress!;
            (progress.Fraction, progress.Message).Should().Be((0.4, "d"));
        }
        finally
        {
            writes.ReleaseAll();
            handler.Release();
        }
    }

    [Theory]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-166")]
    [InlineData("its lease was recovered and another node claimed it")]
    [InlineData("its lease was recovered")]
    [InlineData("it succeeded")]
    public async Task AReportOfARunThatNoLongerHoldsTheJob_IsRefused_LeavesTheJobUnchanged_IsWarnedAboutOnce_AndLaterOnesReachNoStore(string how)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var handler = new HeldHandler();
        await using var node = await StartWorkerAsync(shared, handler);
        try
        {
            var id = await StartHeldAsync(node, handler);
            var context = handler.Context;
            await context.ReportProgressAsync(0.25, "while held");
            shared.Job(id).Progress!.Message.Should().Be("while held");

            // The node's clock stands still from here, so the run never learns from a renewal that it lost the job.
            if (how == "it succeeded")
            {
                handler.Release();
                await Eventually.Async(() => shared.Job(id).State == JobState.Succeeded, "the job succeeded");
            }
            else
            {
                storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
                await shared.RecoverExpiredLeasesAsync(10, "node-b", Ct);
                shared.Job(id).State.Should().Be(JobState.Enqueued);
                if (how != "its lease was recovered")
                {
                    var claimed = await shared.ClaimJobAsync(new JobClaim("node-b", ["default"], [shared.Job(id).Name], node.LeaseDuration), Ct);
                    (await shared.SetJobProgressAsync(id, claimed!.LeaseToken, 0.1, "node b's run", Ct)).Should().BeTrue();
                }
            }

            var before = shared.Job(id);
            var calls = node.Store.ProgressWrites.Count;

            // A run whose handler returned has closed its reports: the store never hears of them, so nothing is refused.
            var reachesTheStore = how != "it succeeded";
            await context.ReportProgressAsync(0.6, "stale").WaitAsync(_within, Ct);

            shared.Job(id).Should().BeEquivalentTo(before, "the store refused the report of a run that no longer holds the job");
            node.Store.ProgressWrites.Should().HaveCount(calls + (reachesTheStore ? 1 : 0));
            if (reachesTheStore)
            {
                var warning = node.Logged("StaleProgressRefused").Should().ContainSingle().Subject;
                (warning.EventId.Id, warning.Level, warning.Value("JobId")).Should().Be((2084, LogLevel.Warning, (object?)id));
            }
            else
            {
                node.Logged("StaleProgressRefused").Should().BeEmpty("a report made after the handler returned reaches no store");
            }

            await context.ReportProgressAsync(0.7).WaitAsync(_within, Ct);
            await context.ReportProgressAsync(0.9, "and again").WaitAsync(_within, Ct);

            node.Store.ProgressWrites.Should().HaveCount(calls + (reachesTheStore ? 1 : 0), "a refused run's later reports make no store call");
            node.Logged("StaleProgressRefused").Should().HaveCount(reachesTheStore ? 1 : 0, "only the first refusal is warned about");
            shared.Job(id).Should().BeEquivalentTo(before);
            node.Logged("ProgressWriteFailed").Should().BeEmpty("a refusal is not a failure to write");
        }
        finally
        {
            handler.Release();
        }
    }

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    public async Task AReportTheStoreCannotWrite_IsDroppedAndLogged_AWarningFirstThenDebug_TheHandlerGoesOn_AndItsReportAfterTheOutageIsStored()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        Exception? outage = new IOException("the store did not answer");
        var failure = outage;
        var (reported, resume) = (NewGate(), NewGate());
        var script = new FlowScript().On("work", async (ctx, _, ct) =>
        {
            await ctx.ReportProgressAsync(0.3, "first");
            await ctx.ReportProgressAsync(0.4, "second");
            reported.TrySetResult();
            await resume.Task.WaitAsync(ct);
            await ctx.ReportProgressAsync(0.5, "after the outage");
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(script));
        node.Store.BeforeProgress = (_, _, _) => Volatile.Read(ref outage) is { } down ? Task.FromException(down) : Task.CompletedTask;
        try
        {
            var id = (await node.Client.EnqueueAsync(new FlowJob("work"), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => reported.Task.IsCompleted, "the handler made both reports");

            var job = store.Job(id);
            (job.State, job.Progress).Should().Be((JobState.Processing, (JobProgress?)null), "neither report could be written");
            var warning = node.Logged("ProgressWriteFailed").Should().ContainSingle().Subject;
            (warning.EventId.Id, warning.Level, warning.Exception, warning.Value("JobId")).Should().Be((2290, LogLevel.Warning, failure, (object?)id));
            var again = node.Logged("ProgressWriteStillFailing").Should().ContainSingle().Subject;
            (again.EventId.Id, again.Level, again.Exception, again.Value("JobId")).Should().Be((2291, LogLevel.Debug, failure, (object?)id));

            Volatile.Write(ref outage, null);
            resume.SetResult();
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            var progress = store.Job(id).Progress!;
            (progress.Fraction, progress.Message).Should().Be((0.5, "after the outage"));
            node.Store.ProgressWrites.Should().Equal((0.3, "first"), (0.4, "second"), (0.5, "after the outage"));
            node.Logged("ProgressWriteFailed").Should().HaveCount(1);
            node.Logged("ProgressWriteStillFailing").Should().HaveCount(1);
            node.Logged("StaleProgressRefused").Should().BeEmpty();
        }
        finally
        {
            resume.TrySetResult();
        }
    }

    [Theory]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingTheRunsToken_CancelsTheReportInFlightAndTheOneWaiting_AndALaterReportAtOnce_WithoutAStoreCall(bool byTimeout)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var handler = new HeldHandler();
        var writes = new HeldWrites(1);
        await using var node = await StartWorkerAsync(store, handler);
        node.Store.BeforeProgress = writes.WaitAsync;
        try
        {
            // A day, which the poll-interval steps that start the job cannot reach however slowly the handler starts.
            var id = await StartHeldAsync(node, handler, byTimeout ? new EnqueueOptions { Timeout = TimeSpan.FromDays(1) } : _noTimeout);
            var context = handler.Context;
            var inFlight = context.ReportProgressAsync(0.2, "in flight");
            var waiting = context.ReportProgressAsync(0.3, "waiting");
            writes.Entered(0).IsCompleted.Should().BeTrue("the first report's write started in the call");

            if (!byTimeout)
            {
                await node.Client.CancelAsync(id, Ct);
            }

            await node.RunUntilAsync(
                () => handler.Token.IsCancellationRequested, "the run's token was cancelled", byTimeout ? TimeSpan.FromHours(1) : null);

            await FluentActions.Awaiting(() => inFlight.WaitAsync(_within, Ct)).Should().ThrowAsync<OperationCanceledException>();
            await FluentActions.Awaiting(() => waiting.WaitAsync(_within, Ct)).Should().ThrowAsync<OperationCanceledException>();
            (inFlight.IsCanceled, waiting.IsCanceled).Should().Be((true, true));

            var late = context.ReportProgressAsync(0.9, "late");

            late.IsCanceled.Should().BeTrue("a report made once the run's token is cancelled is cancelled at once");
            node.Store.ProgressWrites.Should().Equal([(0.2, "in flight")], "neither the waiting report nor the late one reached the store");
            store.Job(id).Progress.Should().BeNull();
            node.Logged("ProgressWriteFailed").Should().BeEmpty("a cancelled write is not a failure");
        }
        finally
        {
            writes.ReleaseAll();
            handler.Release();
        }
    }

    [Theory]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    [MemberData(nameof(InvalidFractions))]
    public async Task AFractionOutsideZeroToOne_ThrowsArgumentOutOfRange_AndNothingIsWritten(double fraction)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var handler = new HeldHandler();
        await using var node = await StartWorkerAsync(store, handler);
        var forTest = new List<double>();
        var testContext = JobContext.CreateForTest(onProgress: (f, _) =>
        {
            forTest.Add(f);
            return Task.CompletedTask;
        });
        try
        {
            var id = await StartHeldAsync(node, handler);

            (await FluentActions.Awaiting(() => handler.Context.ReportProgressAsync(fraction, "fine"))
                .Should().ThrowExactlyAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("fraction");
            (await FluentActions.Awaiting(() => testContext.ReportProgressAsync(fraction, "fine"))
                .Should().ThrowExactlyAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("fraction");

            node.Store.ProgressWrites.Should().BeEmpty();
            store.Job(id).Progress.Should().BeNull();
            forTest.Should().BeEmpty("a context built for a test checks the report the same way");
        }
        finally
        {
            handler.Release();
        }
    }

    [Theory]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    [InlineData("one character too long")]
    [InlineData("a NUL character")]
    [InlineData("a high surrogate at its end")]
    [InlineData("a high surrogate before a letter")]
    [InlineData("a low surrogate on its own")]
    public async Task AMessageNoStoreCanKeep_ThrowsArgumentException_ThatDoesNotQuoteIt_AndNothingIsWritten(string holding)
    {
        var message = holding switch
        {
            "one character too long" => _marker + new string('m', JobProgress.MaxMessageLength - _marker.Length + 1),
            "a NUL character" => _marker + (char)0 + "m",
            "a high surrogate at its end" => _marker + (char)0xD800,
            "a high surrogate before a letter" => _marker + (char)0xD800 + "m",
            "a low surrogate on its own" => _marker + (char)0xDC00 + "m",
            _ => throw new ArgumentOutOfRangeException(nameof(holding), holding, "no such case"),
        };
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var handler = new HeldHandler();
        await using var node = await StartWorkerAsync(store, handler);
        var forTest = new List<string?>();
        var testContext = JobContext.CreateForTest(onProgress: (_, m) =>
        {
            forTest.Add(m);
            return Task.CompletedTask;
        });
        try
        {
            var id = await StartHeldAsync(node, handler);

            var thrown = (await FluentActions.Awaiting(() => handler.Context.ReportProgressAsync(0.5, message))
                .Should().ThrowExactlyAsync<ArgumentException>()).Which;
            thrown.ParamName.Should().Be("message");
            thrown.Message.Should().NotContain(_marker, "the message may hold a client's text, so it is never quoted");
            var fromTestContext = (await FluentActions.Awaiting(() => testContext.ReportProgressAsync(0.5, message))
                .Should().ThrowExactlyAsync<ArgumentException>()).Which;
            fromTestContext.Message.Should().NotContain(_marker);

            node.Store.ProgressWrites.Should().BeEmpty();
            store.Job(id).Progress.Should().BeNull();
            forTest.Should().BeEmpty();
        }
        finally
        {
            handler.Release();
        }
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A worker with one slot, so the held handler's run keeps the node from claiming the job again.</summary>
    private static Task<JobNode> StartWorkerAsync(IJobStore store, HeldHandler handler) =>
        JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(handler.Script).AddWorker(o => o.Concurrency = 1));

    private static async Task<JobId> StartHeldAsync(JobNode node, HeldHandler handler, EnqueueOptions? options = null)
    {
        var id = (await node.Client.EnqueueAsync(new FlowJob(HeldHandler.Label), options ?? _noTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => handler.Started, "the handler started");
        return id;
    }

    /// <summary>A flow job's handler that keeps its context and token, then waits until the test releases it or its token is cancelled.</summary>
    private sealed class HeldHandler
    {
        public const string Label = "held";

        private readonly TaskCompletionSource _started = NewGate();
        private readonly TaskCompletionSource _released = NewGate();
        private CancellationToken _token;

        public HeldHandler() =>
            Script = new FlowScript().On(Label, async (_, _, ct) =>
            {
                _token = ct;
                _started.TrySetResult();
                await _released.Task.WaitAsync(ct);
            });

        public FlowScript Script { get; }

        public bool Started => _started.Task.IsCompleted;

        public JobContext Context => Script.Contexts[Label];

        /// <summary>The token the handler was given, which the run's progress writes use too.</summary>
        public CancellationToken Token => _token;

        public void Release() => _released.TrySetResult();
    }

    /// <summary>Holds each of the first few progress writes until the test releases it, or the write's token is cancelled.</summary>
    private sealed class HeldWrites(int count)
    {
        private readonly TaskCompletionSource[] _entered = [.. Enumerable.Range(0, count).Select(_ => NewGate())];
        private readonly TaskCompletionSource[] _released = [.. Enumerable.Range(0, count).Select(_ => NewGate())];
        private int _calls;

        public Task WaitAsync(double fraction, string? message, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            if (call >= _entered.Length)
            {
                return Task.CompletedTask;
            }

            _entered[call].TrySetResult();
            return _released[call].Task.WaitAsync(ct);
        }

        public Task Entered(int call) => _entered[call].Task;

        public void Release(int call) => _released[call].TrySetResult();

        public void ReleaseAll()
        {
            foreach (var released in _released)
            {
                released.TrySetResult();
            }
        }
    }
}
