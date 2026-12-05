using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Logging;

/// <summary>
/// A line the capture cannot read, as a value's ToString throws, is kept in its place as a line that names only the
/// exception's type, with the line's time, level, category and attempt; the capture goes on with the next lines, and the
/// kept line counts against the log's limit like any other. Inline execution, so the clock stands still during the run.
/// </summary>
public sealed partial class UnreadableLineTests
{
    private const string _quoted = "quoted-by-the-exception";

    private static readonly string _category = typeof(LogJobHandler).FullName!;

    private static readonly string _placeholder = $"(Bellhop could not read this line: {typeof(FormatException).FullName})";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Cuts => new() { "the line after the kept one does not fit", "the kept line does not fit" };

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "INV-126")]
    public async Task ALineWhoseValueCannotBePrinted_IsKeptAsALineNamingTheExceptionsType_WithItsTimeLevelCategoryAndAttempt_AndTheLaterLinesAreKept()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution().AddLogJobs(UnreadableScript()));

        var id = (await node.Client.EnqueueAsync(new LogJob("unreadable"), ct: Ct)).JobId;

        store.Job(id).State.Should().Be(JobState.Succeeded, "the handler goes on after its logging call");
        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().BeEquivalentTo(
            [Line("before", LogLevel.Information, node), Kept(node), Line("after", LogLevel.Information, node)],
            o => o.WithStrictOrdering(),
            "the line is kept in its place, without its properties or its exception, which may quote its values");
        log.Truncated.Should().BeFalse("an unreadable line does not end the capture");
        log.Size.Should().Be(log.Lines.Sum(l => l.Size));
        node.Logged("CapturedLogWriteFailed").Should().BeEmpty("an unreadable line is not a failure to write the log");
    }

    [Theory]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "INV-126")]
    [MemberData(nameof(Cuts))]
    public async Task TheKeptLine_CountsAgainstTheLimit_SoTheFirstLineThatDoesNotFitAfterIt_OrItself_EndsTheLogWithTheMark(string cut)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var sizes = (Before: Line("before", LogLevel.Information, null).Size, Kept: Kept(null).Size, After: Line("after", LogLevel.Information, null).Size);
        var keptFits = cut == "the line after the kept one does not fit";
        var limit = sizes.Before + sizes.Kept - 1 + (keptFits ? sizes.After : 0);
        await using var node = await JobNode.StartAsync(store, configure: b =>
            b.EnableInlineExecution().AddLogJobs(UnreadableScript()).Configure(o => o.CapturedLogLimit = limit));

        var id = (await node.Client.EnqueueAsync(new LogJob("unreadable"), ct: Ct)).JobId;

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Message).Should().Equal(
            keptFits ? ["before", _placeholder] : ["before"],
            "the kept line is {0} bytes of a {1}-byte limit", sizes.Kept, limit);
        log.Truncated.Should().BeTrue("the first line that does not fit ends the log with the mark");
        log.Size.Should().Be(sizes.Before + (keptFits ? sizes.Kept : 0), "the kept line is counted as stored");
    }

    private static LogScript UnreadableScript() =>
        new LogScript().On("unreadable", (ctx, _, _) =>
        {
            LogLines.Text(ctx.Logger, "before");
            try
            {
                UnreadableLines.Value(ctx.Logger, LogLevel.Warning, new InvalidOperationException(_quoted), new Unprintable());
            }
            catch (AggregateException)
            {
                // The application's other providers cannot print it either, and the logger factory throws their failures.
            }

            LogLines.Text(ctx.Logger, "after");
            return Task.CompletedTask;
        });

    /// <summary>A line as <see cref="LogLines.Text"/> writes it; at the node's time, which stands still, when there is a node.</summary>
    private static JobLogLine Line(string text, LogLevel level, JobNode? node) => new()
    {
        At = node?.Clock.GetUtcNow() ?? JobNode.Start,
        Level = level,
        Category = _category,
        Message = text,
        Properties = [new("Text", text)],
        Attempt = 1,
    };

    private static JobLogLine Kept(JobNode? node) => new()
    {
        At = node?.Clock.GetUtcNow() ?? JobNode.Start,
        Level = LogLevel.Warning,
        Category = _category,
        Message = _placeholder,
        Attempt = 1,
    };

    private sealed class Unprintable
    {
        public override string ToString() => throw new FormatException("cannot print " + _quoted);
    }

    private static partial class UnreadableLines
    {
        [LoggerMessage(EventId = 1, EventName = "UnreadableValue", Message = "value {Value}")]
        public static partial void Value(ILogger logger, LogLevel level, Exception exception, Unprintable value);
    }
}
