using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Streaming;

/// <summary>
/// <c>GET {path}/api/jobs/{id}/events</c> over the in-memory store on a fake clock: what it answers when it cannot open,
/// that it sends nothing new while nothing changes, a store that returns fewer lines or only a new cut, a tick whose read
/// hangs or fails, a value it cannot show, a batch or parent removed while it is open, and lines a worker node's handler
/// writes reaching a dashboard-only node one PollInterval after the store holds them. The behaviour both stores share is in <see cref="JobsApiChecks"/>.
/// </summary>
public sealed partial class JobEventsTests
{
    private const string _writeFailed = "The dashboard could not show what the store returned; see the server's log.";

    private static readonly TimeSpan _keepAlive = TimeSpan.FromSeconds(15);

    /// <summary>The dashboard-only node's PollInterval, unlike any wait the worker node starts, so the stream's own wait can be told apart.</summary>
    private static readonly TimeSpan _dashboardPoll = TimeSpan.FromSeconds(3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> UnopenableStreams => ["the node is not running", "the job read fails", "the log read fails", "the job holds a value the dashboard cannot show"];

    [Theory]
    [MemberData(nameof(UnopenableStreams))]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "NFR-41")]
    public async Task AStreamThatCannotOpen_AnswersExactlyAsTheJobsDetail_BeforeAnyStreamByte(string why)
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        var expected = HttpStatusCode.ServiceUnavailable;
        switch (why)
        {
            case "the node is not running":
                app.App.App.Services.GetRequiredService<NodeStore>().StartFailed();
                break;
            case "the job read fails":
                app.Store.ReadFailure = new InvalidOperationException("The store at db-host-7 is down.");
                break;
            case "the log read fails":
                app.Store.LogReadFailure = new InvalidOperationException("The store at db-host-7 is down.");
                break;
            default:
                app.Store.ChangeJob = job => new JobInfo
                {
                    Id = job.Id, Name = job.Name, State = (JobState)99, Queue = job.Queue, Payload = job.Payload, CreatedAt = job.CreatedAt,
                };
                expected = HttpStatusCode.InternalServerError;
                break;
        }

        var stream = await AnswerAsync(app, $"jobs/{id.Value}/events");
        var detail = await AnswerAsync(app, $"jobs/{id.Value}");

        detail.Status.Should().Be(expected, why);
        stream.Should().Be(detail, "the stream answers as the detail when {0}", why);
        stream.Body.Should().NotContain("db-host-7", "the answer carries no store details");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "TECH-89")]
    public async Task WhileNothingChanges_EachTickReadsTheJobAgain_ButSendsNothing_SoTheNextMessageIsTheKeepAlive()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var (id, _) = await ProcessingAsync(app, "first", "second");
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        var reads = app.Store.JobReads;
        var opened = app.Clock.GetUtcNow();

        var next = await RunUntilNextMessageAsync(app, stream);

        next.Comment.Should().Be("keep-alive", "nothing changed, so the stream says only that it is open");
        (app.Clock.GetUtcNow() - opened).Should().BeGreaterThanOrEqualTo(_keepAlive);
        app.Store.JobReads.Should().BeGreaterThan(reads, "the ticks before the keep-alive read the job again");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    public async Task AStoreThatReturnsFewerLinesThanWereSent_GetsTheWholeLogAgainFrom0_AndTheLinesItAddsFollowFromThere()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var (id, _) = await ProcessingAsync(app, "first", "second", "third");
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        Messages(await stream.NextEventAsync("log")).Should().Equal("first", "second", "third");

        // As a store that lost lines it had given, such as one restored from an older copy.
        app.Store.ChangeLog = log => log is null ? null : new JobLog { Lines = [log.Lines[0]], Truncated = log.Truncated, Size = log.Size };
        var fewer = await RunUntilNextEventAsync(app, stream, "log");

        fewer.GetProperty("from").GetInt32().Should().Be(0, "the page's lines are no longer all the store holds");
        Messages(fewer).Should().Equal(["first"], "the whole log as the store now returns it");

        app.Store.ChangeLog = null;
        var more = await RunUntilNextEventAsync(app, stream, "log");

        more.GetProperty("from").GetInt32().Should().Be(1, "the lines follow the one sent");
        Messages(more).Should().Equal("second", "third");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "INV-126")]
    public async Task ACutWithoutANewLine_SendsALogEventOfNoLinesWithTheMark_AndNoJobEvent()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var (id, _) = await ProcessingAsync(app, "first", "second");
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        (await stream.NextEventAsync("log")).GetProperty("truncated").GetBoolean().Should().BeFalse();

        app.Store.ChangeLog = log => log is null ? null : new JobLog { Lines = log.Lines, Truncated = true, Size = log.Size };
        var cut = await RunUntilNextEventAsync(app, stream, "log");

        (cut.GetProperty("from").GetInt32(), cut.GetProperty("lines").GetArrayLength(), cut.GetProperty("truncated").GetBoolean())
            .Should().Be((2, 0, true), "only the mark changed");
        (await RunUntilNextMessageAsync(app, stream)).Comment.Should().Be("keep-alive", "the mark is sent once");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "TECH-89")]
    public async Task AReadThatHangs_IsCancelledAtTheKeepAliveDeadline_AKeepAliveIsWritten_AndTheNextTickSendsTheUpdate()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), options: OverviewApp.NoSamples, clock: clock);
        var (id, run) = await ProcessingAsync(app, "first");
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        var opened = clock.GetUtcNow();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await ParkedAsync(clock, app.PollInterval);
            app.Store.HoldReads = hold.Task;
            (await app.Memory.SetJobProgressAsync(id, run.LeaseToken, 0.6, "most of it", Ct)).Should().BeTrue();
            clock.Advance(app.PollInterval);
            await Eventually.Async(() => app.Store.ReadsHeldNow == 1, "the tick's read reaches the store and hangs there");

            // The tick waits for its read only until the keep-alive is due, 15 s after the stream last wrote.
            await ParkedAsync(clock, _keepAlive - app.PollInterval);
            clock.Advance(_keepAlive - app.PollInterval);
            var message = await stream.ReadAsync();

            message.Comment.Should().Be("keep-alive");
            (clock.GetUtcNow() - opened).Should().Be(_keepAlive);
            await Eventually.Async(() => app.Store.ReadsHeldNow == 0, "the hung read was cancelled, not left waiting");
            hold.Task.IsCompleted.Should().BeFalse("the store never answered it");

            app.Store.HoldReads = null;
            await ParkedAsync(clock, app.PollInterval);
            clock.Advance(app.PollInterval);
            var job = await stream.ReadAsync();

            job.Event.Should().Be("job", "the next tick sends what the hung one could not");
            using var data = JsonDocument.Parse(job.Data!);
            data.RootElement.GetProperty("progress").GetProperty("fraction").GetDouble().Should().Be(0.6);
            app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("a read cut off at the deadline is no store failure");
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "NFR-41")]
    public async Task AReadThatFails_SendsNothing_IsLoggedAsAFailedRead_AndTheNextTickSendsTheUpdate()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), options: OverviewApp.NoSamples, clock: clock);
        var (id, run) = await ProcessingAsync(app, "first");
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");

        await ParkedAsync(clock, app.PollInterval);
        app.Store.ReadFailure = new InvalidOperationException("The store at db-host-7 is down.");
        (await app.Memory.SetJobProgressAsync(id, run.LeaseToken, 0.4, "part-way", Ct)).Should().BeTrue();
        clock.Advance(app.PollInterval);
        await Eventually.Async(() => app.App.Logged("DashboardJobsReadFailed").Count == 1, "the tick's read fails");

        await ParkedAsync(clock, app.PollInterval);
        app.Store.ReadFailure = null;
        clock.Advance(app.PollInterval);
        var message = await stream.ReadAsync();

        message.Event.Should().Be("job", "the failed tick sent nothing, not even a comment, and the next one sends the change");
        message.Data.Should().Contain("\"fraction\":0.4").And.NotContain("db-host-7");
        app.App.Logged("DashboardJobsReadRecovered").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-309")]
    public async Task AValueTheDashboardCannotShow_EndsTheStream_IsLoggedOnce_AndAReconnectGetsTheDetails500()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var (id, _) = await ProcessingAsync(app, "first");
        var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");

        app.Store.ChangeJob = job => new JobInfo
        {
            Id = job.Id, Name = job.Name, State = job.State, Queue = job.Queue, Payload = job.Payload, CreatedAt = job.CreatedAt,
            Progress = new JobProgress { Fraction = double.NaN, Attempt = 1, ReportedAt = OverviewApp.Start },
        };

        (await RunUntilEndedAsync(app, stream)).Should().BeTrue("the stream ends rather than send a job it cannot write");
        await stream.DisposeAsync();
        var error = app.App.Logged("DashboardJobsWriteFailed").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level).Should().Be((3011, LogLevel.Error));
        var reconnect = await AnswerAsync(app, $"jobs/{id.Value}/events");
        reconnect.Should().Be(await AnswerAsync(app, $"jobs/{id.Value}"));
        reconnect.Status.Should().Be(HttpStatusCode.InternalServerError);
        using var problem = JsonDocument.Parse(reconnect.Body);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(_writeFailed);
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-165")]
    public async Task ALineAHandlerWritesOnAWorkerNode_ReachesADashboardOnlyNodesStream_OnePollIntervalAfterTheStoreHoldsIt()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var gates = new LineGates();
        await using var worker = await OverviewApp.StartAsync(
            b =>
            {
                b.Services.AddSingleton(gates);
                b.AddWorker().AddJob<LineJob, LineJobHandler>();
            },
            mapped: false,
            clock: clock);
        await using var dashboard = await OverviewApp.StartAsync(b => b.AddClient(), options: o => o.PollInterval = _dashboardPoll, shared: worker);
        try
        {
            var id = (await worker.App.App.Services.GetRequiredService<IJobClient>().EnqueueAsync(new LineJob("ln-7"), ct: Ct)).JobId;
            await Eventually.Async(() => gates.Started.Task.IsCompleted, "the worker runs the job", () => clock.Advance(worker.PollInterval));
            await Eventually.Async(() => worker.Store.LogAppendAnswers.Count == 1, "the store holds the handler's first line");

            await using var stream = await dashboard.App.OpenJobStreamAsync(id);
            (await stream.NextEventAsync("job")).GetProperty("state").GetString().Should().Be("processing");
            Messages(await stream.NextEventAsync("log")).Should().Equal(["ln-7 wrote line 1"], "the line the worker stored");

            gates.Second.SetResult();
            await Eventually.Async(() => worker.Store.LogAppendAnswers.Count == 2, "the store holds the handler's second line");
            await ParkedAsync(clock, _dashboardPoll);
            clock.Advance(_dashboardPoll);
            var added = await stream.NextEventAsync("log");

            added.GetProperty("from").GetInt32().Should().Be(1);
            Messages(added).Should().Equal(["ln-7 wrote line 2"], "one PollInterval after the store holds it, the line is on the stream");

            gates.Finish.SetResult();
            await Eventually.Async(() => State(worker, id) == JobState.Succeeded, "the job succeeds");
            await ParkedAsync(clock, _dashboardPoll);
            clock.Advance(_dashboardPoll);

            (await stream.NextEventAsync("job")).GetProperty("state").GetString().Should().Be("succeeded", "the worker's outcome reaches the stream too");
        }
        finally
        {
            gates.Second.TrySetResult();
            gates.Finish.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-315")]
    public async Task ABatchOrParentRemovedWhileTheStreamIsOpen_SendsTheJobAgain_KeepingTheIdWithNoBatchOrParent()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var creation = await app.Memory.CreateBatchAsync(
            new NewBatch(
                "nightly-export",
                [new NewJob("PlainJob", "{}", "batch")],
                [new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchSucceeded)]),
            "client",
            Ct);
        var member = creation.Members[0].JobId;
        var continuation = creation.Continuations[0].JobId;
        var child = (await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: continuation), "node-a", Ct)).JobId;
        var run = (await app.Memory.ClaimJobByIdAsync(member, "node-a", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        (await app.Memory.EndRunAsync(member, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        await using var stream = await app.App.OpenJobStreamAsync(continuation);
        await using var childStream = await app.App.OpenJobStreamAsync(child);
        var opened = await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        (await childStream.NextEventAsync("job")).GetProperty("parent").GetProperty("id").GetString().Should().Be(continuation.Value);
        await childStream.NextEventAsync("log");
        opened.GetProperty("batch").GetProperty("state").GetString().Should().Be("succeeded");

        app.Clock.Advance(TimeSpan.FromSeconds(2));
        var removed = await app.Memory.RemoveExpiredBatchesAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 10, "cleaner", Ct);
        removed.Should().ContainSingle().Which.Batch.Id.Should().Be(creation.BatchId);
        var resent = await RunUntilNextEventAsync(app, stream, "job");

        (resent.GetProperty("batchId").GetString(), resent.GetProperty("batch").ValueKind).Should().Be(
            (creation.BatchId, JsonValueKind.Null), "the batch is no longer stored, and the job keeps its id");

        (await app.Memory.DeleteJobAsync(continuation, "operator", Ct)).Should().NotBeNull();
        var orphaned = await RunUntilNextEventAsync(app, childStream, "job");

        (orphaned.GetProperty("parentId").GetString(), orphaned.GetProperty("parent").ValueKind).Should().Be(
            (continuation.Value, JsonValueKind.Null), "the parent is no longer stored, and the job keeps its id");
        (await RunUntilEndedAsync(app, stream)).Should().BeTrue("the deleted job's own stream ends");
    }

    /// <summary>A job claimed through the store under a lease no test outlasts, whose run appended a line of each message.</summary>
    private static async Task<(JobId Id, ClaimedJob Run)> ProcessingAsync(OverviewApp app, params string[] messages)
    {
        var id = (await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var run = (await app.Memory.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromDays(1), Ct)).Claimed!;
        JobLogLine[] lines =
        [
            .. messages.Select(m => new JobLogLine
            {
                At = OverviewApp.Start,
                Level = LogLevel.Information,
                Category = "Tests.Handler",
                Message = m,
                Attempt = 1,
            }),
        ];
        (await app.Memory.AppendJobLogAsync(id, run.LeaseToken, new JobLogAppend { Lines = lines, Limit = 1024 * 1024 }, Ct))
            .Should().Be(JobLogAppendOutcome.Appended);
        return (id, run);
    }

    /// <summary>Waits until the stream has started a wait of <paramref name="due"/> at the clock's current time, so moving the clock by it fires it.</summary>
    private static Task ParkedAsync(WaitRecordingClock clock, TimeSpan due) =>
        Eventually.Async(
            () => clock.Started.Any(w => w.DueTime == due && w.StartedAt == clock.GetUtcNow()),
            $"a {due} wait has started at {clock.GetUtcNow():O}");

    /// <summary>Runs the clock on a PollInterval at a time, as time passes for an open page, until the stream's next message.</summary>
    private static async Task<EventStream.Message> RunUntilNextMessageAsync(OverviewApp app, EventStream stream)
    {
        var next = stream.ReadAsync();
        await RunUntilAsync(app, next);
        return await next;
    }

    /// <summary>As <see cref="RunUntilNextMessageAsync"/>, for a message that must be an event named <paramref name="name"/>; its data parsed.</summary>
    private static async Task<JsonElement> RunUntilNextEventAsync(OverviewApp app, EventStream stream, string name)
    {
        var message = await RunUntilNextMessageAsync(app, stream);
        message.Event.Should().Be(name, "the change is sent before the next keep-alive is due");
        using var data = JsonDocument.Parse(message.Data!);
        return data.RootElement.Clone();
    }

    private static async Task<bool> RunUntilEndedAsync(OverviewApp app, EventStream stream)
    {
        var ended = stream.EndedAsync();
        await RunUntilAsync(app, ended);
        return await ended;
    }

    private static async Task RunUntilAsync(OverviewApp app, Task until)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!until.IsCompleted)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the stream answers while the clock runs on");
            app.Clock.Advance(app.PollInterval);
            await Task.Delay(2, Ct);
        }
    }

    private static List<string?> Messages(JsonElement log) =>
        [.. log.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("message").GetString())];

    private static JobState State(OverviewApp app, JobId id) => app.Memory.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()!.State;

    private static async Task<Answer> AnswerAsync(OverviewApp app, string relative)
    {
        using var response = await app.App.GetAsync(TestApp.Path + "/api/" + relative);
        return new Answer(response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync(Ct));
    }

    public sealed record LineJob(string Label) : IJob;

    /// <summary>Where <see cref="LineJobHandler"/> waits between its lines, and says it started.</summary>
    public sealed class LineGates
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Writes a line through the job-scoped logger, then another once let, then ends once let.</summary>
    public sealed class LineJobHandler(LineGates gates) : IJobHandler<LineJob>
    {
        public async Task HandleAsync(LineJob job, JobContext ctx, CancellationToken ct)
        {
            Lines.Wrote(ctx.Logger, job.Label, 1);
            gates.Started.TrySetResult();
            await gates.Second.Task.WaitAsync(ct);
            Lines.Wrote(ctx.Logger, job.Label, 2);
            await gates.Finish.Task.WaitAsync(ct);
        }
    }

    private static partial class Lines
    {
        [LoggerMessage(EventId = 1, EventName = "LineWritten", Level = LogLevel.Information, Message = "{Label} wrote line {Number}")]
        public static partial void Wrote(ILogger logger, string label, int number);
    }

    private sealed record Answer(HttpStatusCode Status, string? MediaType, string Body);
}
