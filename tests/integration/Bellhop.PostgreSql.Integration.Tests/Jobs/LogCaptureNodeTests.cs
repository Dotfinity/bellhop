using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Log capture end to end on PostgreSQL: a worker node runs handlers that write lines, and a store of the test's own reads
/// what was stored, across attempts, cut at a small limit with the mark, and gone with the job once it is deleted.
/// </summary>
public sealed class LogCaptureNodeTests(PostgresServer server)
{
    private const long _limit = 2048;

    private static readonly Dictionary<string, string?> _smallLimit = new() { ["Bellhop:CapturedLogLimit"] = "2048" };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "TECH-31")]
    public async Task AWorkersHandler_StoresItsLinesWithTimeLevelCategoryPropertiesExceptionAndAttempt_AcrossAttempts_AndTheLogGoesWithTheJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var reader = db.CreateStore();
        var (started, write, written) = (NewGate(), NewGate(), NewGate());
        var nul = "before" + (char)0 + "after";
        Exception? failure = null;
        var script = new LogScript().On("pg", async (ctx, injected, ct) =>
        {
            if (ctx.Attempt == 1)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "pg", 1001, "context");
                LogLines.Line(ctx.Logger, LogLevel.Debug, "pg", 1002, "context");
                throw new InvalidOperationException("the first attempt fails");
            }

            started.TrySetResult();
            await write.Task.WaitAsync(ct);
            LogLines.Line(ctx.Logger, LogLevel.Information, "pg", 2001, "context");
            LogLines.Line(injected, LogLevel.Warning, "pg", 2002, "injected");
            LogLines.Text(ctx.Logger, nul);
            try
            {
                throw new InvalidOperationException("the export broke");
            }
            catch (InvalidOperationException thrown)
            {
                failure = thrown;
                LogLines.Failed(ctx.Logger, thrown, "the export");
            }

            written.TrySetResult();
        });
        var startedAt = await db.NowAsync();
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script), clock: startedAt);
        try
        {
            var options = new EnqueueOptions { Timeout = TimeSpan.FromDays(30), RetryDelays = [TimeSpan.FromMinutes(1)] };
            var id = (await node.Client.EnqueueAsync(new LogJob("pg"), options, Ct)).JobId;
            await UntilAsync(node, async () => (await reader.GetJobAsync(id, Ct))!.State == JobState.Failed, "the first attempt failed");
            await db.MoveBackAsync(id, "retry_at", 3600);
            await UntilAsync(node, () => Task.FromResult(started.Task.IsCompleted), "the second attempt started");

            // The clock stands still until the handler has written, so this is the time of the second attempt's lines.
            var writtenAt = node.Clock.GetUtcNow();
            write.SetResult();
            await written.Task.WaitAsync(_within, Ct);
            await UntilAsync(node, async () => (await reader.GetJobAsync(id, Ct))!.State == JobState.Succeeded, "the job succeeded");

            var log = (await reader.GetJobLogAsync(id, Ct))!;
            var handler = typeof(LogJobHandler).FullName!;
            log.Lines.Should().HaveCount(5, "the Debug line is below the capture level");
            var first = log.Lines[0];
            (first.Attempt, first.Level, first.Message).Should().Be((1, LogLevel.Information, "pg line 1001 via context"));
            first.At.Should().BeOnOrAfter(startedAt).And.BeOnOrBefore(writtenAt);
            var repaired = "before" + (char)0xFFFD + "after";
            log.Lines.Skip(1).Should().BeEquivalentTo(
                [
                    Line(writtenAt, LogLevel.Information, handler, "pg line 2001 via context", [new("Label", "pg"), new("Number", "2001"), new("Via", "context")]),
                    Line(writtenAt, LogLevel.Warning, typeof(LogScript).FullName!, "pg line 2002 via injected", [new("Label", "pg"), new("Number", "2002"), new("Via", "injected")]),
                    Line(writtenAt, LogLevel.Information, handler, repaired, [new("Text", repaired)]),
                    Line(writtenAt, LogLevel.Error, handler, "the export failed", [new("What", "the export")], failure!.ToString()),
                ],
                o => o.WithStrictOrdering());
            (log.Truncated, log.Size).Should().Be((false, log.Lines.Sum(l => l.Size)));

            (await node.Client.DeleteAsync(id, Ct)).Should().BeTrue();
            (await reader.GetJobLogAsync(id, Ct)).Should().BeNull("the log goes with the job");
        }
        finally
        {
            write.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public async Task AWorkersHandler_WritingSeveralTimesTheLimit_StoresTheFirstLinesThatFit_InOrder_WithinTheLimit_AndTheMark()
    {
        const int Lines = 200;
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var reader = db.CreateStore();
        var script = new LogScript().On("cut", (ctx, _, _) =>
        {
            for (var n = 0; n < Lines; n++)
            {
                LogLines.Line(ctx.Logger, LogLevel.Information, "cut", 1000 + n, "xx");
            }

            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddLogJobs(script), configuration: _smallLimit, clock: await db.NowAsync());

        var id = (await node.Client.EnqueueAsync(new LogJob("cut"), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct)).JobId;
        await UntilAsync(node, async () => (await reader.GetJobAsync(id, Ct))!.State == JobState.Succeeded, "the job succeeded");

        var log = (await reader.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().NotBeEmpty();
        (Lines * log.Lines[0].Size).Should().BeGreaterThan(5 * _limit, "the handler writes several times the limit");
        log.Lines.Select(l => l.Message).Should().Equal(
            Enumerable.Range(0, log.Lines.Count).Select(n => $"cut line {1000 + n} via xx"), "the stored lines are the first ones written, unbroken");
        log.Size.Should().Be(log.Lines.Sum(l => l.Size)).And.BeLessThanOrEqualTo(_limit);
        (log.Size + log.Lines[0].Size).Should().BeGreaterThan(_limit, "the first line that did not fit ended the log, and every line has the same size");
        log.Truncated.Should().BeTrue();
        node.Logged("CapturedLogTruncated").Should().ContainSingle().Which.Value("JobId").Should().Be(id);
    }

    private static Task UntilAsync(JobNode node, Func<Task<bool>> condition, string what) =>
        Polling.UntilAsync(
            async () =>
            {
                node.Clock.Advance(node.PollInterval);
                return await condition();
            },
            what);

    private static JobLogLine Line(
        DateTimeOffset at, LogLevel level, string category, string message, KeyValuePair<string, string?>[] properties, string? exception = null) => new()
        {
            At = at,
            Level = level,
            Category = category,
            Message = message,
            Properties = properties,
            Exception = exception,
            Attempt = 2,
        };

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
