using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Logging;

/// <summary>
/// What a handler's log lines become: the lines written during its run, through its context's logger, a logger injected
/// into it or a task it starts, at or above the capture level, are stored on its job with their time, level, category,
/// message, properties and attempt, before the job's outcome is; the global and per-type switches turn that off; and
/// each line lands on the job whose handler wrote it, also with several jobs or two Bellhop instances at once.
/// In-memory store, fake clocks.
/// </summary>
public sealed class LogCaptureTests
{
    private static readonly EnqueueOptions _noTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static readonly string _handlerCategory = typeof(LogJobHandler).FullName!;

    private static readonly string _injectedCategory = typeof(LogScript).FullName!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, LogLevel[]> CaptureLevels => new()
    {
        { "the default level", [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical] },
        { "Warning", [LogLevel.Warning, LogLevel.Error, LogLevel.Critical] },
        { "Debug, with a filter rule letting Debug through to the capture", [LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical] },
        { "Debug, with the host's minimum of Information", [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical] },
    };

    public static TheoryData<string, string[]> Switches => new()
    {
        { "the attribute", ["plain", "named"] },
        { "the fluent override turning a type off", ["named"] },
        { "the fluent override turning an attribute-off type back on", ["plain", "uncaptured", "named"] },
        { "CapturedLogLevel None, which the fluent override cannot turn back on", [] },
    };

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-16")]
    public async Task LinesWrittenThroughTheContextsLogger_AreStoredWithTheirTimeLevelCategoryMessagePropertiesAndAttempt_BeforeTheJobsSuccessIsWritten()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (started, write, written) = (NewGate(), NewGate(), NewGate());
        var script = new LogScript().On("one", async (ctx, _, ct) =>
        {
            started.TrySetResult();
            await write.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "one", 1001, "context");
            LogLines.Line(ctx.Logger, LogLevel.Warning, "one", 1002, "context");
            written.TrySetResult();
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));
        JobLog? atSuccess = null;
        var appendsAnsweredAtSuccess = -1;
        node.Store.OnCompletion = id =>
        {
            atSuccess = store.GetJobLogAsync(id, CancellationToken.None).GetAwaiter().GetResult();
            appendsAnsweredAtSuccess = node.Store.LogAppendAnswers.Count;
        };
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("one"), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => started.Task.IsCompleted, "the handler started");

            // The clock stands still until the handler has written, so this is the time of both lines.
            var writtenAt = node.Clock.GetUtcNow();
            write.SetResult();
            await written.Task.WaitAsync(_within, Ct);
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            var log = (await store.GetJobLogAsync(id, Ct))!;
            log.Lines.Should().BeEquivalentTo(
                [
                    Expected(writtenAt, LogLevel.Information, _handlerCategory, "one", 1001, "context"),
                    Expected(writtenAt, LogLevel.Warning, _handlerCategory, "one", 1002, "context"),
                ],
                o => o.WithStrictOrdering(),
                "the node's clock times a line, its category is the handler type's, and the template is not kept as a property");
            (log.Truncated, log.Size).Should().Be((false, log.Lines.Sum(l => l.Size)));
            atSuccess.Should().BeEquivalentTo(log, "every line was stored before the success was written");
            node.Store.LogAppends.Should().HaveCount(appendsAnsweredAtSuccess, "no append was made once the success was being written");
        }
        finally
        {
            write.TrySetResult();
        }
    }

    [Theory]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-108")]
    [MemberData(nameof(CaptureLevels))]
    public async Task OnlyLinesAtOrAboveTheCaptureLevel_ThatTheFactorysFilterRulesLetThrough_AreStored(string level, LogLevel[] stored)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        LogLevel[] written = [LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical];
        var script = new LogScript().On("levels", (ctx, _, _) =>
        {
            foreach (var at in written)
            {
                LogLines.Line(ctx.Logger, at, "levels", 1000 + (int)at, "context");
            }

            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.AddLogJobs(script);
            switch (level)
            {
                case "Warning":
                    b.Configure(o => o.CapturedLogLevel = LogLevel.Warning);
                    break;
                case "Debug, with a filter rule letting Debug through to the capture":
                    b.Configure(o => o.CapturedLogLevel = LogLevel.Debug);
                    b.Services.Configure<LoggerFilterOptions>(o => o.Rules.Add(new LoggerFilterRule("BellhopJobLogs", null, LogLevel.Debug, null)));
                    break;
                case "Debug, with the host's minimum of Information":
                    b.Configure(o => o.CapturedLogLevel = LogLevel.Debug);
                    break;
            }
        });

        var id = (await node.Client.EnqueueAsync(new LogJob("levels"), _noTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Level).Should().Equal(stored, "the capture level is {0}", level);
        log.Lines.Select(l => l.Message).Should().Equal(stored.Select(l => $"levels line {1000 + (int)l} via context"));
        node.Logs.Entries.Where(e => e.Category == _handlerCategory).Select(e => e.Level)
            .Should().Equal(written, "the capture level filters only what is kept with the job");
    }

    [Theory]
    [Trait("Req", "REQ-165")]
    [MemberData(nameof(Switches))]
    public async Task CaptureTurnedOffGloballyOrForAType_StoresNoLineOfThatTypesJobs_AndMakesNoAppend_WhileOtherTypesStillCapture(string how, string[] captured)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new LogScript();
        foreach (var label in new[] { "plain", "uncaptured", "named" })
        {
            script.On(label, (ctx, injected, _) =>
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, label, 1001, "context");
                LogLines.Line(injected, LogLevel.Warning, label, 1002, "injected");
                return Task.CompletedTask;
            });
        }

        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.AddLogJobs(script);
            switch (how)
            {
                case "the fluent override turning a type off":
                    b.ConfigureJob<LogJob>(j => j.CaptureLogs(false));
                    break;
                case "the fluent override turning an attribute-off type back on":
                    b.ConfigureJob<UncapturedLogJob>(j => j.CaptureLogs());
                    break;
                case "CapturedLogLevel None, which the fluent override cannot turn back on":
                    b.Configure(o => o.CapturedLogLevel = LogLevel.None);
                    b.ConfigureJob<UncapturedLogJob>(j => j.CaptureLogs(true));
                    break;
            }
        });

        var ids = new Dictionary<string, JobId>(StringComparer.Ordinal)
        {
            ["plain"] = (await node.Client.EnqueueAsync(new LogJob("plain"), _noTimeout, Ct)).JobId,
            ["uncaptured"] = (await node.Client.EnqueueAsync(new UncapturedLogJob("uncaptured"), _noTimeout, Ct)).JobId,
            ["named"] = (await node.Client.EnqueueAsync(new NamedLogJob("named"), _noTimeout, Ct)).JobId,
        };
        await node.RunUntilAsync(() => ids.Values.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

        foreach (var (label, id) in ids)
        {
            var log = (await store.GetJobLogAsync(id, Ct))!;
            if (captured.Contains(label))
            {
                log.Lines.Select(l => l.Message).Should().Equal([$"{label} line 1001 via context", $"{label} line 1002 via injected"], "{0} captures", label);
            }
            else
            {
                (log.Lines.Count, log.Truncated).Should().Be((0, false), "capture is off for {0} by {1}", label, how);
                node.Store.LogAppends.Should().NotContain(a => a.JobId == id, "a run that captures nothing makes no append");
            }
        }

        node.Logs.Entries.Count(e => e.EventId.Name == "TestLine").Should().Be(6, "every line still reaches the other logging providers");
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    public async Task LinesOfAnInjectedLoggerAndOfATaskTheHandlerStarts_AreStored_WhileALineWrittenOutsideTheRunMeanwhile_IsNot()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (started, outsideWritten) = (NewGate(), NewGate());
        var script = new LogScript().On("flows", async (ctx, injected, ct) =>
        {
            LogLines.Line(ctx.Logger, LogLevel.Information, "flows", 1001, "context");
            LogLines.Line(injected, LogLevel.Information, "flows", 1002, "injected");
            await Task.Run(() => LogLines.Line(injected, LogLevel.Information, "flows", 1003, "task"), ct);
            started.TrySetResult();
            await outsideWritten.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "flows", 1004, "context");
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("flows"), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => started.Task.IsCompleted, "the handler wrote its first lines");

            var outside = node.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(_injectedCategory);
            LogLines.Line(outside, LogLevel.Information, "outside", 1001, "the test");
            outsideWritten.SetResult();
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            var log = (await store.GetJobLogAsync(id, Ct))!;
            log.Lines.Select(l => (l.Category, l.Message)).Should().Equal(
                (_handlerCategory, "flows line 1001 via context"),
                (_injectedCategory, "flows line 1002 via injected"),
                (_injectedCategory, "flows line 1003 via task"),
                (_handlerCategory, "flows line 1004 via context"));
            node.Logs.Entries.Should().Contain(e => e.Message == "outside line 1001 via the test", "the line was written, only not captured");
        }
        finally
        {
            outsideWritten.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    public async Task ALineWrittenByATaskTheHandlerLeftRunning_AfterTheJobEnded_IsNotStored_AndMakesNoAppend()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (leftBehindGo, leftBehindWritten) = (NewGate(), NewGate());
        var script = new LogScript().On("leaves", (ctx, injected, ct) =>
        {
            LogLines.Line(ctx.Logger, LogLevel.Information, "leaves", 1001, "context");
            _ = Task.Run(
                async () =>
                {
                    await leftBehindGo.Task;
                    LogLines.Line(injected, LogLevel.Information, "leaves", 1002, "left behind");
                    LogLines.Line(ctx.Logger, LogLevel.Warning, "leaves", 1003, "left behind");
                    leftBehindWritten.TrySetResult();
                },
                CancellationToken.None);
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("leaves"), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");
            var appends = node.Store.LogAppends.Count;

            leftBehindGo.SetResult();
            await leftBehindWritten.Task.WaitAsync(_within, Ct);

            (await store.GetJobLogAsync(id, Ct))!.Lines.Select(l => l.Message).Should().Equal("leaves line 1001 via context");
            node.Store.LogAppends.Should().HaveCount(appends, "the run's capture was closed when its handler returned");
            node.Logs.Entries.Count(e => e.Message.EndsWith("via left behind", StringComparison.Ordinal))
                .Should().Be(2, "the lines still reach the other logging providers");
        }
        finally
        {
            leftBehindGo.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    public async Task JobsRunningAtOnceOnOneNode_EachStoreExactlyTheLinesTheirOwnHandlerWrote_InTheOrderWritten()
    {
        const int jobs = 4;
        const int lines = 30;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var go = NewGate();
        var started = 0;
        var script = new LogScript();
        var labels = Enumerable.Range(0, jobs).Select(i => $"job{i}").ToArray();
        foreach (var label in labels)
        {
            script.On(label, async (ctx, injected, ct) =>
            {
                Interlocked.Increment(ref started);
                await go.Task.WaitAsync(ct);
                for (var n = 0; n < lines; n++)
                {
                    LogLines.Line(n % 2 == 0 ? ctx.Logger : injected, LogLevel.Information, label, 1000 + n, n % 2 == 0 ? "context" : "injected");
                    await Task.Yield();
                }
            });
        }

        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script).AddWorker(o => o.Concurrency = jobs));
        try
        {
            var ids = new Dictionary<string, JobId>(StringComparer.Ordinal);
            foreach (var label in labels)
            {
                ids[label] = (await node.Client.EnqueueAsync(new LogJob(label), _noTimeout, Ct)).JobId;
            }

            await node.RunUntilAsync(() => Volatile.Read(ref started) == jobs, "every handler runs at once");
            go.SetResult();
            await node.RunUntilAsync(() => ids.Values.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

            foreach (var (label, id) in ids)
            {
                var log = (await store.GetJobLogAsync(id, Ct))!;
                log.Lines.Select(l => l.Message).Should().Equal(
                    Enumerable.Range(0, lines).Select(n => $"{label} line {1000 + n} via {(n % 2 == 0 ? "context" : "injected")}"),
                    "job {0}'s log holds its own handler's lines and nothing else", label);
                node.Store.LogAppends.Where(a => a.JobId == id).SelectMany(a => a.Append.Lines)
                    .Should().OnlyContain(l => l.Message.StartsWith(label + " ", StringComparison.Ordinal), "every append of the run carries only its lines");
            }
        }
        finally
        {
            go.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "NFR-53")]
    public async Task TwoBellhopInstancesInOneProcess_OnDifferentStores_EachStoreItsOwnJobsLines_InItsOwnStore()
    {
        var (storeA, storeB) = (new InMemoryJobStore(new ManualClock(JobNode.Start)), new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var go = NewGate();
        var started = 0;
        LogScript Script(string label) => new LogScript().On(label, async (ctx, injected, ct) =>
        {
            Interlocked.Increment(ref started);
            await go.Task.WaitAsync(ct);
            for (var n = 0; n < 10; n++)
            {
                LogLines.Line(n % 2 == 0 ? ctx.Logger : injected, LogLevel.Information, label, 1000 + n, "node");
                await Task.Yield();
            }
        });
        await using var a = await JobNode.StartAsync(storeA, worker: true, configure: x => x.AddLogJobs(Script("a")));
        await using var b = await JobNode.StartAsync(storeB, worker: true, configure: x => x.AddLogJobs(Script("b")));
        try
        {
            var onA = (await a.Client.EnqueueAsync(new LogJob("a"), _noTimeout, Ct)).JobId;
            var onB = (await b.Client.EnqueueAsync(new LogJob("b"), _noTimeout, Ct)).JobId;
            await Eventually.Async(() => Volatile.Read(ref started) == 2, "both handlers run at once", AdvanceBoth);
            go.SetResult();
            await Eventually.Async(
                () => storeA.Job(onA).State == JobState.Succeeded && storeB.Job(onB).State == JobState.Succeeded, "both jobs succeeded", AdvanceBoth);

            (await storeA.GetJobLogAsync(onA, Ct))!.Lines.Select(l => l.Message)
                .Should().Equal(Enumerable.Range(0, 10).Select(n => $"a line {1000 + n} via node"));
            (await storeB.GetJobLogAsync(onB, Ct))!.Lines.Select(l => l.Message)
                .Should().Equal(Enumerable.Range(0, 10).Select(n => $"b line {1000 + n} via node"));
            a.Store.LogAppends.SelectMany(x => x.Append.Lines).Should().OnlyContain(l => l.Message.StartsWith("a ", StringComparison.Ordinal));
            b.Store.LogAppends.SelectMany(x => x.Append.Lines).Should().OnlyContain(l => l.Message.StartsWith("b ", StringComparison.Ordinal));
        }
        finally
        {
            go.TrySetResult();
        }

        void AdvanceBoth()
        {
            a.Clock.Advance(a.PollInterval);
            b.Clock.Advance(b.PollInterval);
        }
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    public async Task TextNoStoreCanKeep_IsStoredRepaired_AnExceptionAsItsText_AndAnEnumerablePropertyAsItsItems()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var replacement = ((char)0xFFFD).ToString();
        var nul = "before" + (char)0 + "after";
        var highAtEnd = "high" + (char)0xD800;
        var lowAlone = (char)0xDC00 + "low";
        Exception? failure = null;
        int?[] items = [1, 2, null];
        var script = new LogScript().On("text", (ctx, _, _) =>
        {
            LogLines.Text(ctx.Logger, nul);
            LogLines.Text(ctx.Logger, highAtEnd);
            LogLines.Text(ctx.Logger, lowAlone);
            try
            {
                throw new InvalidOperationException("the export broke");
            }
            catch (InvalidOperationException thrown)
            {
                failure = thrown;
                LogLines.Failed(ctx.Logger, thrown, "the export");
            }

            LogLines.Items(ctx.Logger, items);
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));

        var id = (await node.Client.EnqueueAsync(new LogJob("text"), _noTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var lines = (await store.GetJobLogAsync(id, Ct))!.Lines;
        lines.Select(l => (l.Message, Value(l, "Text"))).Take(3).Should().Equal(
            ("before" + replacement + "after", "before" + replacement + "after"),
            ("high" + replacement, "high" + replacement),
            (replacement + "low", replacement + "low"));
        var failed = lines[3];
        (failed.Level, failed.Message, failed.Exception, Value(failed, "What")).Should().Be(
            (LogLevel.Error, "the export failed", failure!.ToString(), "the export"));
        (lines[4].Message, Value(lines[4], "Items"), lines[4].Exception).Should().Be(("items 1, 2, (null)", "1, 2, (null)", (string?)null));
        lines.Should().HaveCount(5);
    }

    private static string? Value(JobLogLine line, string key) => line.Properties.Single(p => p.Key == key).Value;

    private static JobLogLine Expected(DateTimeOffset at, LogLevel level, string category, string label, int number, string via) => new()
    {
        At = at,
        Level = level,
        Category = category,
        Message = $"{label} line {number} via {via}",
        Properties = [new("Label", label), new("Number", number.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("Via", via)],
        Attempt = 1,
    };

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
