using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// A job created with no parent to take a correlation id from captures one once per creating call: from the application's
/// accessor when it has a valid value, else from the configured request header, else from the caller's current Activity,
/// else a new random id. A source that gives nothing or an invalid value falls through; one that throws fails the call.
/// </summary>
public sealed class CorrelationIdTests
{
    private const string Header = "X-Correlation-Id";

    private const string Hex32 = "^[0-9a-f]{32}$";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task TheAccessor_WinsOverTheHeaderAndTheCurrentActivity()
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = "from-accessor" };
        var headers = HeadersWith("from-header");
        await using var node = await StartAsync(store, accessor, headers, Header);
        using var activity = new Activity("request").Start();

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        store.Job(id).CorrelationId.Should().Be("from-accessor", "explicit configuration beats ambient context");
        headers.Reads.Should().BeEmpty("the header is read only when the accessor gives no id");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task WithOnlyAHeaderConfigured_TheHeaderWinsOverTheCurrentActivity()
    {
        var store = NewStore();
        var headers = HeadersWith("from-header");
        await using var node = await StartAsync(store, headers: headers, header: Header);
        using var activity = new Activity("request").Start();

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        store.Job(id).CorrelationId.Should().Be("from-header");
        headers.Reads.Should().Equal([Header], "the configured header is the one read");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task WithNeitherConfigured_TheCurrentActivitysTraceIdIsTaken_AndJobsUnderOneTraceShareIt()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        using var request = new Activity("request").Start();

        var first = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        var second = (await node.Client.EnqueueAsync(new PlainJob("ada", 2), ct: Ct)).JobId;
        JobId nested;
        using (new Activity("inner-span").Start())
        {
            nested = (await node.Client.EnqueueAsync(new PlainJob("ada", 3), ct: Ct)).JobId;
        }

        var traceId = request.TraceId.ToHexString();
        traceId.Should().MatchRegex(Hex32);
        store.Job(first).CorrelationId.Should().Be(traceId, "the W3C trace id is captured, as 32 lowercase hex digits");
        store.Job(second).CorrelationId.Should().Be(traceId, "two jobs enqueued under one Activity share its id");
        store.Job(nested).CorrelationId.Should().Be(traceId, "a span inside the same trace has the same trace id");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task UnderADifferentActivity_AJobGetsThatActivitysTraceId()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        Activity.Current = null;

        JobId first, second;
        string firstTrace, secondTrace;
        using (var one = new Activity("request-1").Start())
        {
            first = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
            firstTrace = one.TraceId.ToHexString();
        }

        using (var two = new Activity("request-2").Start())
        {
            second = (await node.Client.EnqueueAsync(new PlainJob("ada", 2), ct: Ct)).JobId;
            secondTrace = two.TraceId.ToHexString();
        }

        (store.Job(first).CorrelationId, store.Job(second).CorrelationId).Should().Be((firstTrace, secondTrace));
        firstTrace.Should().NotBe(secondTrace);
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task AHierarchicalActivity_GivesItsRootId()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        Activity.Current = null;
        var legacy = new Activity("legacy-request");
        legacy.SetIdFormat(ActivityIdFormat.Hierarchical);
        using var started = legacy.Start();

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        legacy.IdFormat.Should().Be(ActivityIdFormat.Hierarchical);
        store.Job(id).CorrelationId.Should().Be(legacy.RootId, "a hierarchical Activity has no trace id; its whole tree shares the root id");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task WithNoSourceAtAll_EachCallGetsANewRandomId_ShapedLikeATraceId()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        Activity.Current = null;

        var ids = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            var id = (await node.Client.EnqueueAsync(new PlainJob("ada", i), ct: Ct)).JobId;
            ids.Add(store.Job(id).CorrelationId!);
        }

        ids.Should().AllSatisfy(id => id.Should().MatchRegex(Hex32).And.NotBe(new string('0', 32)));
        ids.Should().OnlyHaveUniqueItems("each call with nothing to capture gets an id of its own");
        node.Logged("CorrelationIdSourceRejected").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task TheCapture_IsMadeBeforeBellhopsProducerSpanStarts_SoItIsNotThatSpansTrace()
    {
        using var spans = new RecordingActivityListener();
        var store = NewStore();
        await using var node = await StartAsync(store);
        Activity.Current = null;

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        var job = store.Job(id);
        job.TraceParent.Should().NotBeNull("the listener samples the producer span, whose context the job carries");
        var producerTrace = job.TraceParent!.Split('-')[1];
        job.CorrelationId.Should().MatchRegex(Hex32).And.NotBe(producerTrace, "the caller had no Activity; Bellhop's own span is not the caller's");
    }

    [Theory]
    [Trait("Req", "REQ-168")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ASourceThatGivesNothing_FallsThroughToTheNext_WithoutAWarning(string? nothing)
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = nothing };
        var headers = HeadersWith("from-header");
        await using var node = await StartAsync(store, accessor, headers, Header);
        using var activity = new Activity("request").Start();

        var fromHeader = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        headers.Headers[Header] = nothing;
        var fromActivity = (await node.Client.EnqueueAsync(new PlainJob("ada", 2), ct: Ct)).JobId;

        store.Job(fromHeader).CorrelationId.Should().Be("from-header", "the accessor gave nothing");
        store.Job(fromActivity).CorrelationId.Should().Be(activity.TraceId.ToHexString(), "neither the accessor nor the header gave anything");
        node.Logged("CorrelationIdSourceRejected").Should().BeEmpty("a source with nothing to give is not a mistake");
    }

    public static TheoryData<string, string> InvalidValues()
    {
        var data = new TheoryData<string, string>();
        foreach (var source in new[] { "accessor", "header" })
        {
            foreach (var kind in new[] { "too long", "control character", "leading white space", "trailing white space", "unpaired surrogate" })
            {
                data.Add(source, kind);
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-168")]
    [MemberData(nameof(InvalidValues))]
    public async Task ASourceThatGivesAnInvalidValue_FallsThroughToTheNext_WithAWarningThatNeverQuotesTheValue(string source, string kind)
    {
        var invalid = Invalid(kind);
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = source == "accessor" ? invalid : null };
        var headers = HeadersWith(source == "header" ? invalid : null);
        await using var node = await StartAsync(store, accessor, headers, Header);
        using var activity = new Activity("request").Start();

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        store.Job(id).CorrelationId.Should().Be(activity.TraceId.ToHexString(), "the invalid value is skipped for the next source");
        var warning = node.Logged("CorrelationIdSourceRejected").Should().ContainSingle().Subject;
        (warning.Level, warning.EventId.Id).Should().Be((LogLevel.Warning, 2280));
        warning.Value("Source").Should().BeOfType<string>().Which.Should().Contain(source == "accessor" ? nameof(ICorrelationIdAccessor) : Header);
        warning.Value("Problem").Should().BeOfType<string>().Which.Should().NotBeNullOrWhiteSpace();
        warning.Message.Should().NotContain("secret", "the value may be a client's header text");
        warning.State!.Values.OfType<string>().Should().NotContain(v => v.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task ACorrelationIdOfTheLongestLength_IsTaken()
    {
        var longest = new string('c', NewJob.MaxCorrelationIdLength);
        var store = NewStore();
        await using var node = await StartAsync(store, new FakeCorrelationIdAccessor { Value = longest });

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        store.Job(id).CorrelationId.Should().Be(longest);
        node.Logged("CorrelationIdSourceRejected").Should().BeEmpty();
    }

    public static TheoryData<string, string> ThrowingSources()
    {
        var data = new TheoryData<string, string>();
        foreach (var source in new[] { "accessor", "header" })
        {
            foreach (var call in new[] { "enqueue", "schedule", "enqueue many", "continuation", "chain", "batch" })
            {
                data.Add(source, call);
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-168")]
    [MemberData(nameof(ThrowingSources))]
    public async Task AnAccessorOrHeaderReaderThatThrows_FailsTheCall_AndStoresNothing(string source, string call)
    {
        var store = NewStore();
        var outage = new InvalidOperationException("the request context is gone");
        var accessor = source == "accessor" ? new FakeCorrelationIdAccessor() : null;
        var headers = new FakeRequestHeaders();
        await using var node = await StartAsync(store, accessor, headers, source == "header" ? Header : null);
        var parent = call == "continuation" ? (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "test", Ct)).JobId : null;
        var before = store.ListJobs().Count;
        if (accessor is not null)
        {
            accessor.Failure = outage;
        }
        else
        {
            headers.Failure = outage;
        }

        var client = node.Client;
        Func<Task> act = call switch
        {
            "enqueue" => () => client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct),
            "schedule" => () => client.ScheduleAsync(new PlainJob("ada", 1), TimeSpan.FromHours(1), ct: Ct),
            "enqueue many" => () => client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2)], ct: Ct),
            "continuation" => () => client.ContinueWithAsync(parent!, new PlainJob("ada", 1), ContinuationCondition.OnSuccess, ct: Ct),
            "chain" => () => client.ChainAsync([new ChainStep(new PlainJob("ada", 1)), new ChainStep(new PlainJob("ada", 2))], Ct),
            _ => () => client.CreateBatchAsync(
                "export", [new BatchJob(new PlainJob("ada", 1))], [new BatchContinuation(new PlainJob("ada", 2), ContinuationCondition.OnBatchCompleted)], Ct),
        };

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(outage);
        store.ListJobs().Should().HaveCount(before, "a call whose capture failed stores nothing");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task AHeaderConfiguredWithoutARequestHeaderReader_FailsTheHostsStart_SayingWhatToRegister()
    {
        await using var node = JobNode.Create(NewStore(), configuration: new Dictionary<string, string?> { ["Bellhop:CorrelationIdHeader"] = Header });

        var failure = await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        failure.Which.ToString().Should().Contain(nameof(BellhopOptions.CorrelationIdHeader)).And.Contain(nameof(IRequestHeaders));
    }

    [Theory]
    [Trait("Req", "REQ-168")]
    [InlineData("X Correlation Id")]
    [InlineData("X-Correlation-Id:")]
    [InlineData("X-Corrélation")]
    public async Task AHeaderNameThatIsNotAToken_FailsTheHostsStart(string name)
    {
        await using var node = JobNode.Create(
            NewStore(),
            configure: b => b.Services.AddSingleton<IRequestHeaders>(new FakeRequestHeaders()),
            configuration: new Dictionary<string, string?> { ["Bellhop:CorrelationIdHeader"] = name });

        var failure = await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>();

        failure.Which.Message.Should().Contain(nameof(BellhopOptions.CorrelationIdHeader)).And.Contain("header name");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task EveryJobOfOneCall_SharesOneCapture_AndEachCallCapturesOnce()
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Next = read => $"call-{read}" };
        await using var node = await StartAsync(store, accessor);

        var many = await node.Client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2), new PlainJob("ada", 3)], ct: Ct);
        var chain = await node.Client.ChainAsync([new ChainStep(new PlainJob("bo", 1)), new ChainStep(new PlainJob("bo", 2)), new ChainStep(new PlainJob("bo", 3))], Ct);
        var batch = await node.Client.CreateBatchAsync(
            "export",
            [new BatchJob(new PlainJob("cy", 1)), new BatchJob(new PlainJob("cy", 2))],
            [new BatchContinuation(new PlainJob("cy", 3), ContinuationCondition.OnBatchCompleted)],
            Ct);

        many.Select(r => store.Job(r.JobId).CorrelationId).Should().AllBe("call-1");
        chain.Select(r => store.Job(r.JobId).CorrelationId).Should().AllBe("call-2");
        batch.Jobs.Concat(batch.Continuations).Select(r => store.Job(r.JobId).CorrelationId).Should().AllBe("call-3", "a batch continuation carries its call's id");
        accessor.Reads.Should().Be(3, "the accessor is read once per call, not once per job");
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task EveryJobOfOneCall_SharesOneRandomId_WhenThereIsNoSource()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        Activity.Current = null;

        var first = await node.Client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2), new PlainJob("ada", 3)], ct: Ct);
        var second = await node.Client.EnqueueManyAsync([new PlainJob("bo", 1), new PlainJob("bo", 2)], ct: Ct);

        var firstIds = first.Select(r => store.Job(r.JobId).CorrelationId).Distinct().ToList();
        var secondIds = second.Select(r => store.Job(r.JobId).CorrelationId).Distinct().ToList();
        firstIds.Should().ContainSingle().Which.Should().MatchRegex(Hex32);
        secondIds.Should().ContainSingle().Which.Should().NotBe(firstIds[0]);
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "TECH-32")]
    public async Task TheHandler_SeesTheCapturedIdOnItsContext_AndAQueryOfTheIndexByItReturnsTheJob()
    {
        var store = NewStore();
        var script = new FlowScript();
        await using var node = await StartAsync(store, new FakeCorrelationIdAccessor { Value = "order-42" }, script: script, worker: true);

        var id = (await node.Client.EnqueueAsync(new FlowJob("root"), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        script.Contexts["root"].CorrelationId.Should().Be("order-42");
        (await store.CorrelatedAsync("order-42")).Should().Equal(id);
        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "order-42", Ct)).Should().Be(1);
        store.Job(id).CorrelationId.Should().Be("order-42");
    }

    internal static InMemoryJobStore NewStore() => new(new ManualClock(JobNode.Start));

    internal static FakeRequestHeaders HeadersWith(string? value)
    {
        var headers = new FakeRequestHeaders();
        headers.Headers[Header] = value;
        return headers;
    }

    /// <summary>A node with the flow jobs and the given correlation-id sources registered.</summary>
    internal static Task<JobNode> StartAsync(
        IJobStore store,
        FakeCorrelationIdAccessor? accessor = null,
        FakeRequestHeaders? headers = null,
        string? header = null,
        FlowScript? script = null,
        bool worker = false,
        Action<BellhopBuilder>? configure = null) =>
        JobNode.StartAsync(
            store,
            worker: worker,
            configure: b =>
            {
                if (accessor is not null)
                {
                    b.Services.AddSingleton<ICorrelationIdAccessor>(accessor);
                }

                if (headers is not null)
                {
                    b.Services.AddSingleton<IRequestHeaders>(headers);
                }

                b.AddFlowJobs(script ?? new FlowScript());
                configure?.Invoke(b);
            },
            configuration: header is null ? null : new Dictionary<string, string?> { ["Bellhop:CorrelationIdHeader"] = header });

    private static string Invalid(string kind) => kind switch
    {
        "too long" => "zq-secret" + new string('z', NewJob.MaxCorrelationIdLength + 1 - "zq-secret".Length),
        "control character" => "zq" + (char)7 + "secret",
        "leading white space" => " zq-secret",
        "trailing white space" => "zq-secret ",
        "unpaired surrogate" => "zq-secret" + (char)0xD800,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
