using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A result job's result, stored by the run that succeeds: at ResultSizeLimit or below it is kept whole, one byte above it
/// only the mark that it was dropped is kept, with one warning; a run that fails, loses its lease or cannot serialize
/// its result stores none; and a job without a result succeeds as before.
/// </summary>
public sealed class JobResultTests
{
    private const long _mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Writes non-ASCII characters as they are, so a result's UTF-8 bytes and its characters differ.</summary>
    private static readonly IJobSerializer _rawUnicode = new SystemTextJsonJobSerializer(new JsonSerializerOptions { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });

    /// <summary>A worker node with the result jobs on an in-memory store whose clock follows the node's, so retries come due.</summary>
    private static async Task<(JobNode Node, InMemoryJobStore Store)> StartAsync(
        Action<BellhopBuilder>? configure = null, IDictionary<string, string?>? configuration = null, StoreCapabilities? capabilities = null)
    {
        var clock = new FollowingClock();
        var store = new InMemoryJobStore(clock);
        var node = JobNode.Create(
            new ObservedStore(store) { Capabilities = capabilities },
            worker: true,
            configuration: configuration,
            configure: b =>
            {
                b.AddResultJobs();
                configure?.Invoke(b);
            });
        clock.Source = node.Clock;
        await node.Host.StartAsync(Ct);
        return (node, store);
    }

    private static async Task<JobId> RunAsync(JobNode node, object job, JobState until = JobState.Succeeded, EnqueueOptions? options = null)
    {
        var id = (await node.Client.EnqueueAsync(job, options, Ct)).JobId;
        await node.RunUntilAsync(() => node.Store.Inner.Job(id).State == until, $"job {id} is {until}", TimeSpan.FromSeconds(5));
        if (until == JobState.Succeeded)
        {
            // The store shows the success before the node has logged it, and a dropped result's warning comes just before.
            await Eventually.Async(
                () => node.Logged("JobSucceeded").Any(e => Equals(e.Value("JobId"), id)), $"job {id}'s success is logged");
        }

        return id;
    }

    /// <summary>A result job whose serialized result is <paramref name="bytes"/> UTF-8 bytes, quotes included, and the text it returns.</summary>
    private static (TextResultJob Job, string Text) ResultOf(long bytes, bool multiByte)
    {
        // A JSON string is its text in quotes; "é" is 2 bytes and one character, "x" one of each.
        var body = (int)bytes - 2;
        var job = multiByte ? new TextResultJob(body / 2, "é", body % 2 == 1 ? "x" : "") : new TextResultJob(body);
        return (job, string.Concat(Enumerable.Repeat(job.Unit, job.Count)) + job.Tail);
    }

    public static TheoryData<long?, bool> Limits => new()
    {
        { null, false },
        { null, true },
        { 100, false },
        { 100, true },
    };

    [Theory]
    [Trait("Req", "REQ-185")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    [MemberData(nameof(Limits))]
    public async Task AResultOfExactlyTheLimit_IsStoredWhole_WithNoMarkOrWarning_AndIsReadBack(long? limit, bool multiByte)
    {
        var bytes = limit ?? _mb;
        var (node, store) = await StartAsync(b =>
        {
            b.Services.AddSingleton(_rawUnicode);
            if (limit is { } given)
            {
                b.Configure(o => o.ResultSizeLimit = given);
            }
        });
        await using var _ = node;
        var (job, text) = ResultOf(bytes, multiByte);

        var id = await RunAsync(node, job);

        var stored = await store.GetJobResultAsync(id, Ct);
        (stored!.DroppedForSize, stored.Size).Should().Be((false, bytes), "a result of exactly the limit is kept");
        stored.Json!.Length.Should().Be(multiByte ? (int)(bytes / 2) + 1 : (int)bytes, "the limit is in bytes, not characters");
        (await node.Client.GetResultAsync<string>(id, Ct)).Should().Be(text);
        node.Logged("JobResultDroppedForSize").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-185")]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "REQ-127")]
    [MemberData(nameof(Limits))]
    public async Task AResultOneByteOverTheLimit_IsDropped_TheJobSucceeds_AndOneWarningGivesTheSizeAndTheLimit(long? limit, bool multiByte)
    {
        var bytes = limit ?? _mb;
        var (node, store) = await StartAsync(b =>
        {
            b.Services.AddSingleton(_rawUnicode);
            if (limit is { } given)
            {
                b.Configure(o => o.ResultSizeLimit = given);
            }
        });
        await using var _ = node;

        var id = await RunAsync(node, ResultOf(bytes + 1, multiByte).Job);

        (await store.GetJobResultAsync(id, Ct)).Should().Be(StoredResult.Dropped(bytes + 1), "no part of it is stored, only the mark");
        store.History(id)[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
        var read = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct)).Should().ThrowAsync<JobResultNotStoredException>()).Which;
        (read.JobId, read.Size, read.Limit).Should().Be((id, (long?)(bytes + 1), (long?)bytes));
        read.Message.Should().Contain($"{bytes + 1} bytes").And.Contain($"({bytes} bytes");
        var warning = node.Logged("JobResultDroppedForSize").Should().ContainSingle().Which;
        (warning.EventId.Id, warning.Level).Should().Be((2201, LogLevel.Warning));
        (warning.Value("JobId"), warning.Value("JobName"), warning.Value("Size"), warning.Value("Limit"))
            .Should().Be(((object?)id, (object?)"TextResultJob", (object?)(bytes + 1), (object?)bytes));
        node.Logged("JobSucceeded").Should().ContainSingle("the work was done, so the job still succeeds");
    }

    [Fact]
    [Trait("Req", "REQ-185")]
    public void TheDefaultLimit_Is1Mb_InBinaryUnits() => new BellhopOptions().ResultSizeLimit.Should().Be(1_048_576L);

    [Fact]
    [Trait("Req", "REQ-185")]
    public async Task TheLimit_IsBoundFromConfiguration()
    {
        var (node, store) = await StartAsync(configuration: new Dictionary<string, string?> { ["Bellhop:ResultSizeLimit"] = "10" });
        await using var _ = node;

        var kept = await RunAsync(node, new TextResultJob(8));
        var dropped = await RunAsync(node, new TextResultJob(9));

        (await store.GetJobResultAsync(kept, Ct)).Should().Be(StoredResult.Of("\"xxxxxxxx\""));
        (await store.GetJobResultAsync(dropped, Ct)).Should().Be(StoredResult.Dropped(11));
    }

    [Theory]
    [Trait("Req", "REQ-185")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task ALimitBelowOne_FailsTheHostsStart(string limit)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddClient(), new Dictionary<string, string?> { ["Bellhop:ResultSizeLimit"] = limit });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>()
            .WithMessage($"Bellhop:ResultSizeLimit is {limit}; it must be at least 1.*");
        host.Node().Store.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-185")]
    public async Task ALimitOfOne_IsValid_AndKeepsOnlyAOneByteResult()
    {
        var (node, store) = await StartAsync(b => b.Configure(o => o.ResultSizeLimit = 1));
        await using var _ = node;

        var id = await RunAsync(node, new PointResultJob(1, 2));

        (await store.GetJobResultAsync(id, Ct))!.DroppedForSize.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-129")]
    public async Task AHandlerThatThrows_StoresNoResult_AtAnyAttempt_ThroughToTheDeadLetter()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;

        var id = await RunAsync(node, new FlakyResultJob(int.MaxValue, "never"), JobState.DeadLettered,
            new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] });

        store.Job(id).Attempt.Should().Be(3);
        (await store.GetJobResultAsync(id, Ct)).Should().BeNull();
        var notFinished = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct)).Should().ThrowAsync<JobNotFinishedException>()).Which;
        (notFinished.JobId, notFinished.State).Should().Be((id, (JobState?)JobState.DeadLettered));
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-129")]
    public async Task ARetryThatSucceeds_StoresThatRunsResult()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;

        var id = await RunAsync(node, new FlakyResultJob(2, "done"), options: new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] });

        (await node.Client.GetResultAsync<string>(id, Ct)).Should().Be("done at attempt 3");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-184")]
    public async Task ARunWhoseLeaseWasTakenOver_StoresNoResult_AndLogsNoWarning_AndTheOtherRunsSuccessStands()
    {
        var gate = new WaitGate();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var claims = new ConcurrentQueue<ClaimedJob>();
        store.OnClaim = claimed =>
        {
            if (claimed is not null)
            {
                claims.Enqueue(claimed);
            }
        };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b
            .AddJob<GatedResultJob, GatedResultJobHandler>()
            .Configure(o => o.ResultSizeLimit = 100)
            .Services.AddSingleton(gate));
        try
        {
            var id = (await node.Client.EnqueueAsync(new GatedResultJob(1, 500), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the handler started");
            var theirs = StoredResult.Of("\"theirs\"");
            (await store.EndRunAsync(id, claims.Single().LeaseToken, "another-node", RunOutcome.Succeeded(result: theirs), Ct)).Should().NotBeNull();

            gate.Release(1);
            await node.RunUntilAsync(() => node.Logged("JobCompletionRefused").Count == 1, "the stale run's success write was refused");

            (await store.GetJobResultAsync(id, Ct)).Should().Be(theirs, "the stale run's result, over the limit as it is, is not stored");
            node.Logged("JobResultDroppedForSize").Should().BeEmpty("a refused write warns about no result");
            store.History(id)[^1].Node.Should().Be("another-node");
            (await node.Client.GetResultAsync<string>(id, Ct)).Should().Be("theirs");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    public async Task TheResult_IsStoredInTheStepThatMarksTheJobSucceeded()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;
        var seen = new ConcurrentQueue<(JobState State, StoredResult? Result)>();
        node.Store.OnCompleted = (id, marked) =>
            seen.Enqueue((store.Job(id).State, store.GetJobResultAsync(id, CancellationToken.None).GetAwaiter().GetResult()));

        await RunAsync(node, new PointResultJob(3, 4));

        seen.Should().ContainSingle("one success write, which carried the result").Which.Should().Be(
            (JobState.Succeeded, StoredResult.Of("{\"X\":3,\"Y\":4}")), "as soon as the job reads as succeeded its result is there");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    public async Task InlineExecution_StoresTheResultToo_AndWarnsOnceForOneTooLarge()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddResultJobs().EnableInlineExecution().Configure(o => o.ResultSizeLimit = 50));

        var kept = (await node.Client.EnqueueAsync(new PointResultJob(5, 6), ct: Ct)).JobId;
        var dropped = (await node.Client.EnqueueAsync(new TextResultJob(60), ct: Ct)).JobId;

        (await node.Client.GetResultAsync<ResultPoint>(kept, Ct)).Should().Be(new ResultPoint(5, 6));
        (await store.GetJobResultAsync(dropped, Ct)).Should().Be(StoredResult.Dropped(62));
        store.Job(dropped).State.Should().Be(JobState.Succeeded);
        node.Logged("JobResultDroppedForSize").Should().ContainSingle().Which.Value("JobId").Should().Be(dropped);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    public async Task AResultTheSerializerCannotWrite_IsNotStored_TheJobStillSucceeds_AndAWarningIsLogged()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;

        var id = await RunAsync(node, new UnwritableResultJob());

        store.Job(id).Attempt.Should().Be(1, "the work was done, so it is not run again");
        (await store.GetJobResultAsync(id, Ct)).Should().BeNull();
        var warning = node.Logged("JobResultNotSerialized").Should().ContainSingle().Which;
        (warning.EventId.Id, warning.Level, warning.Value("JobId"), warning.Value("JobName")).Should().Be(
            (2202, LogLevel.Warning, (object?)id, (object?)"UnwritableResultJob"));
        warning.Exception.Should().BeNull("the exception's message quotes the result");
        warning.Message.Should().Contain("System.InvalidOperationException from System.FormatException", "the failure is described by its types");
        node.Logs.Entries.Should().NotContain(
            e => e.Message.Contains(UnwritableResult.Content) ||
                (e.Exception != null && e.Exception.ToString().Contains(UnwritableResult.Content)) ||
                (e.State != null && e.State.Values.Any(v => v != null && v.ToString()!.Contains(UnwritableResult.Content))),
            "no log line, value or exception carries the result's content");
        node.Logged("JobResultDroppedForSize").Should().BeEmpty();
        var notStored = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<UnwritableResult>(id, Ct))
            .Should().ThrowAsync<JobResultNotStoredException>()).Which;
        (notStored.JobId, notStored.Size).Should().Be((id, (long?)null));
        notStored.Message.Should().Contain("succeeded but stored no result");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task ANullResult_IsStoredAsJsonNull_AndReadsBackAsNull()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;

        var id = await RunAsync(node, new TextResultJob(-1));

        (await store.GetJobResultAsync(id, Ct)).Should().Be(StoredResult.Of("null"));
        (await node.Client.GetResultAsync<string>(id, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task AJobWithoutAResult_SucceedsAsBefore_AndStoresNone()
    {
        var (node, store) = await StartAsync();
        await using var _ = node;

        var id = await RunAsync(node, new PlainJob("a", 1));

        store.History(id).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
            (JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded));
        (await store.GetJobResultAsync(id, Ct)).Should().BeNull();
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2201 || e.EventId.Id == 2202);
        node.Logged("JobSucceeded").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-33")]
    public async Task OnAStoreWithoutResultStorage_AResultJobStillSucceeds_WithoutItsResult()
    {
        var (node, store) = await StartAsync(capabilities: StoreCapabilities.None);
        await using var _ = node;

        var id = await RunAsync(node, new PointResultJob(1, 2));

        (await store.GetJobResultAsync(id, Ct)).Should().BeNull("the node does not ask such a store to keep a result");
        await FluentActions.Awaiting(() => node.Client.GetResultAsync<ResultPoint>(id, Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage($"The store {typeof(ObservedStore).FullName} does not keep job results*");
    }

    [Theory]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [InlineData("a NUL", "\"before\0after\"", "NUL character at position 7")]
    [InlineData("a lone surrogate", "\"before<high>after\"", "unpaired surrogate at position 7")]
    [InlineData("nothing", "", "empty or white space")]
    public async Task AResultTheSerializerWritesAsTextNoStoreCanKeep_IsNotStored_TheJobSucceedsAtItsFirstAttempt_AndTheWarningNamesTheProblem(
        string written, string text, string problem)
    {
        // An attribute cannot hold an unpaired surrogate, so the case names it and the test puts it in.
        text = text.Replace("<high>", "\ud800", StringComparison.Ordinal);
        var (node, store) = await StartAsync(b => b.Services.AddSingleton<IJobSerializer>(new ResultTextSerializer(text)));
        await using var _ = node;

        var id = await RunAsync(node, new TextResultJob(1));

        store.Job(id).Attempt.Should().Be(1, $"a result of {written} is dropped, not retried by a success write that always fails");
        (await store.GetJobResultAsync(id, Ct)).Should().BeNull();
        var warning = node.Logged("JobResultNotSerialized").Should().ContainSingle().Which;
        warning.Message.Should().Contain(typeof(ResultTextSerializer).FullName!).And.Contain(problem);
        node.Logs.Entries.Should().NotContain(e => e.Message.Contains("before", StringComparison.Ordinal), "no log line quotes the result");
        node.Logged("JobCompletionFailed").Should().BeEmpty("the success write was never refused");
    }

    [Fact]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-33")]
    public async Task OnAStoreWithoutResultStorage_AResultOverTheLimit_LogsNoDroppedWarning_AsNoResultWasToBeStored()
    {
        var (node, store) = await StartAsync(b => b.Configure(o => o.ResultSizeLimit = 5), capabilities: StoreCapabilities.None);
        await using var _ = node;

        var id = await RunAsync(node, new TextResultJob(20));

        (await store.GetJobResultAsync(id, Ct)).Should().BeNull();
        node.Logged("JobResultDroppedForSize").Should().BeEmpty("such a store is given no result, so none was dropped from it");
        node.Logged("JobSucceeded").Should().ContainSingle();
    }

    /// <summary>Writes jobs as the default serializer does, but every string result as the given text, as a custom serializer might.</summary>
    private sealed class ResultTextSerializer(string text) : IJobSerializer
    {
        private readonly SystemTextJsonJobSerializer _inner = new();

        public string Serialize(object job, Type jobType) => jobType == typeof(string) ? text : _inner.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => _inner.Deserialize(payload, jobType);
    }

    public sealed record GatedResultJob(int Number, int Count) : IJob<string>;

    public sealed class GatedResultJobHandler(WaitGate gate) : IJobHandler<GatedResultJob, string>
    {
        public async Task<string> HandleAsync(GatedResultJob job, JobContext ctx, CancellationToken ct)
        {
            gate.Enter(job.Number, ctx);
            try
            {
                await gate.WaitAsync(job.Number);
                return new string('x', job.Count);
            }
            finally
            {
                gate.Exit(job.Number);
            }
        }
    }
}
