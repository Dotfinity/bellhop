using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Logging;

/// <summary>
/// A job's captured log never holds more than CapturedLogLimit: oversized output within one attempt, across attempts and
/// from several tasks at once keeps an unbroken run of the first lines written, with the mark at the cut; a log under the
/// limit is whole and unmarked; and a store that fails or no longer holds the run ends the capture without failing the
/// job. In-memory store, fake clocks.
/// </summary>
public sealed class LogCaptureLimitTests
{
    private const long Limit = 2048;

    private static readonly EnqueueOptions NoTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(30);

    private static readonly Dictionary<string, string?> SmallLimit = new() { ["Bellhop:CapturedLogLimit"] = "2048" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-108")]
    public async Task AnAttemptWritingSeveralTimesTheLimit_StoresTheFirstLinesThatFit_InOrder_WithinTheConfiguredLimit_MarkedAndLoggedOnce()
    {
        const int Lines = 200;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new LogScript().On("within", (ctx, _, _) =>
        {
            for (var n = 0; n < Lines; n++)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "within", 1000 + n, "xx");
            }

            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), configuration: SmallLimit);

        var id = (await node.Client.EnqueueAsync(new LogJob("within"), NoTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        var written = Enumerable.Range(0, Lines).Select(n => $"within line {1000 + n} via xx").ToList();
        log.Lines.Should().NotBeEmpty();
        (Lines * log.Lines[0].Size).Should().BeGreaterThan(5 * Limit, "the handler writes several times the limit");
        log.Lines.Select(l => l.Message).Should().Equal(written.Take(log.Lines.Count), "the stored lines are the first ones written, unbroken");
        log.Size.Should().Be(log.Lines.Sum(l => l.Size)).And.BeLessThanOrEqualTo(Limit);
        (log.Size + log.Lines[^1].Size).Should().BeGreaterThan(Limit, "the first line that did not fit ended the log, and every line has the same size");
        log.Truncated.Should().BeTrue();
        node.Store.LogAppends.Should().OnlyContain(a => a.Append.Limit == Limit, "the configured limit is the cap");
        var truncated = node.Logged("CapturedLogTruncated").Should().ContainSingle().Subject;
        (truncated.EventId.Id, truncated.Level, truncated.Value("JobId"), truncated.Value("Limit"), truncated.Value("Attempt"))
            .Should().Be((2292, LogLevel.Information, (object?)id, (object?)Limit, (object?)1));
        node.Logs.Entries.Count(e => e.EventId.Name == "TestLine").Should().Be(Lines, "every line still reaches the other logging providers");
    }

    [Fact]
    [Trait("Req", "INV-126")]
    public async Task AttemptsTogetherWritingMoreThanTheLimit_StoreAnUnbrokenRunAcrossThem_WithinTheLimit_AndALaterAttemptAddsNothing()
    {
        const int LinesPerAttempt = 14;
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var script = new LogScript().On("retried", (ctx, _, _) =>
        {
            for (var n = 0; n < LinesPerAttempt; n++)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "retried", (1000 * ctx.Attempt) + n, "xx");
            }

            throw new InvalidOperationException($"attempt {ctx.Attempt} fails");
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), configuration: SmallLimit);
        var options = new EnqueueOptions { Timeout = TimeSpan.FromDays(30), MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)] };

        var id = (await node.Client.EnqueueAsync(new LogJob("retried"), options, Ct)).JobId;
        await node.RunUntilAsync(
            () => store.Job(id).State == JobState.DeadLettered,
            "the job's three attempts failed",
            meanwhile: () => storeClock.Now += TimeSpan.FromSeconds(1));

        var written = Enumerable.Range(1, 3)
            .SelectMany(attempt => Enumerable.Range(0, LinesPerAttempt).Select(n => (Attempt: attempt, Message: $"retried line {(1000 * attempt) + n} via xx")))
            .ToList();
        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().NotBeEmpty();
        (LinesPerAttempt * log.Lines[0].Size).Should().BeLessThan(Limit, "one attempt alone writes less than the limit");
        (2 * LinesPerAttempt * log.Lines[0].Size).Should().BeGreaterThan(Limit, "two attempts together write more than the limit");
        log.Lines.Select(l => (l.Attempt, l.Message)).Should().Equal(written.Take(log.Lines.Count), "the stored lines are an unbroken run across attempts");
        log.Lines.Should().Contain(l => l.Attempt == 1).And.Contain(l => l.Attempt == 2, "the limit is reached during the second attempt");
        log.Lines.Should().NotContain(l => l.Attempt == 3, "the log is marked, so a later attempt adds nothing");
        log.Size.Should().Be(log.Lines.Sum(l => l.Size)).And.BeLessThanOrEqualTo(Limit);
        log.Truncated.Should().BeTrue();
        node.Logged("CapturedLogTruncated").Should().NotBeEmpty()
            .And.OnlyContain(e => Equals(e.Value("JobId"), id))
            .And.Subject.First().Value("Attempt").Should().Be(2, "the second attempt's lines reached the limit");
    }

    [Fact]
    [Trait("Req", "INV-126")]
    public async Task SeveralTasksOfOneHandlerWritingAtOnce_StoreWithinTheLimit_EachTasksFirstLinesInItsOrder_OnceEach_AndTheMark()
    {
        const int Tasks = 4;
        const int Lines = 50;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new LogScript().On("tasks", async (ctx, _, ct) =>
        {
            var go = NewGate();
            var writers = Enumerable.Range(0, Tasks).Select(k => Task.Run(
                async () =>
                {
                    var label = $"task{k}";
                    await go.Task;
                    for (var n = 0; n < Lines; n++)
                    {
                        LogLines.Line(ctx.Logger, LogLevel.Information, label, 1000 + n, "xx");
                    }
                },
                ct)).ToList();
            go.SetResult();
            await Task.WhenAll(writers);
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), configuration: SmallLimit);

        var id = (await node.Client.EnqueueAsync(new LogJob("tasks"), NoTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Size.Should().Be(log.Lines.Sum(l => l.Size)).And.BeLessThanOrEqualTo(Limit);
        (log.Size + log.Lines[0].Size).Should().BeGreaterThan(Limit, "the first line that did not fit ended the log, and every line has the same size");
        log.Truncated.Should().BeTrue();
        log.Lines.Select(l => l.Message).Should().OnlyHaveUniqueItems();
        for (var k = 0; k < Tasks; k++)
        {
            var label = $"task{k}";
            var stored = log.Lines.Where(l => l.Message.StartsWith(label + " ", StringComparison.Ordinal)).Select(l => l.Message).ToList();
            stored.Should().Equal(
                Enumerable.Range(0, stored.Count).Select(n => $"{label} line {1000 + n} via xx"), "{0}'s stored lines are its first ones, in its order", label);
        }
    }

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-165")]
    public async Task LinesTotallingLessThanTheLimit_AreAllStored_WithoutTheMark_OrTheTruncationEvent()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new LogScript().On("small", (ctx, _, _) =>
        {
            for (var n = 0; n < 10; n++)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "small", 1000 + n, "xx");
            }

            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), configuration: SmallLimit);

        var id = (await node.Client.EnqueueAsync(new LogJob("small"), NoTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Message).Should().Equal(Enumerable.Range(0, 10).Select(n => $"small line {1000 + n} via xx"));
        log.Size.Should().BeLessThan(Limit);
        log.Truncated.Should().BeFalse();
        node.Store.LogAppends.Should().NotBeEmpty().And.OnlyContain(a => !a.Append.Truncated);
        node.Logged("CapturedLogTruncated").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-126")]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ALineLargerThanTheLimit_IsDropped_WithEveryLineAfterIt_AndTheLogIsMarked(int linesBefore)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var large = new string('x', (int)Limit + 1);
        var script = new LogScript().On("large", (ctx, _, _) =>
        {
            for (var n = 0; n < linesBefore; n++)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "large", 1000 + n, "xx");
            }

            LogLines.Text(ctx.Logger, large);
            LogLines.Line(ctx.Logger, LogLevel.Information, "large", 1999, "after");
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), configuration: SmallLimit);

        var id = (await node.Client.EnqueueAsync(new LogJob("large"), NoTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Message).Should().Equal(Enumerable.Range(0, linesBefore).Select(n => $"large line {1000 + n} via xx"));
        log.Truncated.Should().BeTrue();
        node.Logged("CapturedLogTruncated").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-165")]
    public async Task AnAppendThatThrows_IsWarnedAboutOnce_TheRunsLaterLinesAreNotStored_TheJobSucceeds_AndTheLogIsMarkedAtClose()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (firstWritten, writeSecond, secondWritten, writeThird) = (NewGate(), NewGate(), NewGate(), NewGate());
        var script = new LogScript().On("failing", async (ctx, _, ct) =>
        {
            LogLines.Line(ctx.Logger, LogLevel.Information, "failing", 1001, "xx");
            firstWritten.TrySetResult();
            await writeSecond.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "failing", 1002, "xx");
            secondWritten.TrySetResult();
            await writeThird.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "failing", 1003, "xx");
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));
        var outage = new IOException("the store did not answer");
        var failures = 0;
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("failing"), NoTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => firstWritten.Task.IsCompleted, "the handler wrote its first line");
            await Eventually.Async(() => node.Store.LogAppendAnswers.Count == 1, "the first line's append was answered");

            node.Store.BeforeAppend = (_, _) => Interlocked.Increment(ref failures) == 1 ? Task.FromException(outage) : Task.CompletedTask;
            writeSecond.SetResult();
            await secondWritten.Task.WaitAsync(Within, Ct);
            await Eventually.Async(() => node.Logged("CapturedLogWriteFailed").Count == 1, "the failed append was warned about");
            writeThird.SetResult();
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            var warning = node.Logged("CapturedLogWriteFailed").Should().ContainSingle().Subject;
            (warning.EventId.Id, warning.Level, warning.Exception, warning.Value("JobId")).Should().Be((2293, LogLevel.Warning, (Exception?)outage, (object?)id));
            node.Store.LogAppends.Select(a => (Messages: string.Join("|", a.Append.Lines.Select(l => l.Message)), a.Append.Truncated)).Should().Equal(
                [("failing line 1001 via xx", false), ("failing line 1002 via xx", false), (string.Empty, true)],
                "the failed append is not retried, the third line makes no append, and the close marks the log");
            var log = (await store.GetJobLogAsync(id, Ct))!;
            log.Lines.Select(l => l.Message).Should().Equal("failing line 1001 via xx");
            log.Truncated.Should().BeTrue("the close marked the log where the failure cut it");
            node.Logged("CapturedLogTruncated").Should().BeEmpty("the failure was warned about already");
        }
        finally
        {
            writeSecond.TrySetResult();
            writeThird.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "INV-126")]
    public async Task AnAppendOfARunThatNoLongerHoldsTheJob_StoresNothing_EndsTheCaptureWithoutAnotherAppend_AndLogsNothingOfItsOwn()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var (firstWritten, writeSecond, secondWritten, writeThird) = (NewGate(), NewGate(), NewGate(), NewGate());
        var script = new LogScript().On("stale", async (ctx, _, ct) =>
        {
            LogLines.Line(ctx.Logger, LogLevel.Information, "stale", 1001, "xx");
            firstWritten.TrySetResult();
            await writeSecond.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "stale", 1002, "xx");
            secondWritten.TrySetResult();
            await writeThird.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "stale", 1003, "xx");
        });

        // One slot, held by the run, so the node cannot claim the job back once its lease is recovered.
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script).AddWorker(o => o.Concurrency = 1));
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("stale"), NoTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => firstWritten.Task.IsCompleted, "the handler wrote its first line");
            await Eventually.Async(() => node.Store.LogAppendAnswers.Count == 1, "the first line's append was answered");

            // The node's clock stands still from here, so the run never learns from a renewal that it lost the job.
            storeClock.Now = store.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            var claimed = await store.ClaimJobAsync(new JobClaim("node-b", ["default"], [store.Job(id).Name], node.LeaseDuration), Ct);
            claimed!.Job.Id.Should().Be(id);

            writeSecond.SetResult();
            await secondWritten.Task.WaitAsync(Within, Ct);
            await Eventually.Async(() => node.Store.LogAppendAnswers.Count == 2, "the second line's append was answered");
            var completions = node.Store.CompletionCalls;
            writeThird.SetResult();
            await Eventually.Async(() => node.Store.CompletionCalls > completions, "the run tried to write its outcome, after closing its capture");

            node.Store.LogAppendAnswers.Select(a => a.Outcome).Should().Equal(JobLogAppendOutcome.Appended, JobLogAppendOutcome.NotHeld);
            node.Store.LogAppends.Should().HaveCount(2, "the third line makes no append, and the close adds no mark");
            var log = (await store.GetJobLogAsync(id, Ct))!;
            log.Lines.Select(l => l.Message).Should().Equal("stale line 1001 via xx");
            log.Truncated.Should().BeFalse("a run that no longer holds the job changes nothing of its log");
            node.Logged("CapturedLogTruncated").Should().BeEmpty();
            node.Logged("CapturedLogWriteFailed").Should().BeEmpty("the lease handling, not the capture, reports a lost job");
        }
        finally
        {
            writeSecond.TrySetResult();
            writeThird.TrySetResult();
        }
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
