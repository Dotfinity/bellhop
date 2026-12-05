using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// A job's tags come from its EnqueueOptions, its type's [Tag] attributes, enqueue middleware and its running handler:
/// every one is stored on the job and the job filed under it in the index. A malformed tag, or more than 20 on one job,
/// is refused with a message that never quotes the tag, and nothing is stored.
/// </summary>
public sealed class TagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Sources => new("options", "attribute", "middleware", "handler");

    [Theory]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [MemberData(nameof(Sources))]
    public async Task ATagFromOneSourceOnItsOwn_IsCarriedByTheJob_AndAQueryOfTheIndexByItReturnsTheJob(string source)
    {
        var store = NewStore();
        var tag = source == "attribute" ? TaggedFlowJob.TeamTag : $"source:{source}";
        var script = new FlowScript().On("job", (ctx, _, ct) => source == "handler" ? ctx.AddTagAsync(tag, ct) : Task.CompletedTask);
        await using var node = await StartAsync(store, script: script, worker: true, configure: b =>
        {
            if (source == "middleware")
            {
                b.Services.AddSingleton<IEnqueueMiddleware>(Stamp(tag));
            }
        });

        var id = source switch
        {
            "options" => (await node.Client.EnqueueAsync(new FlowJob("job"), new EnqueueOptions { Tags = [tag] }, Ct)).JobId,
            "attribute" => (await node.Client.EnqueueAsync(new TaggedFlowJob("job"), ct: Ct)).JobId,
            _ => (await node.Client.EnqueueAsync(new FlowJob("job"), ct: Ct)).JobId,
        };
        if (source != "handler")
        {
            store.Job(id).Tags.Should().Contain(tag, "a tag set before the job is stored is stored with it");
        }

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        store.Job(id).Tags.Should().Equal(source == "attribute" ? [TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag] : [tag]);
        (await store.TaggedAsync(tag)).Should().Equal(id);
        (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public async Task AKeyTagAndAKeyValueTag_AreBothCarried_AndAQueryForEachReturnsTheJob_ButAKeyMatchesOnlyItself()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);

        var both = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Tags = ["tenant", "tenant:acme"] }, Ct)).JobId;
        var valueOnly = (await node.Client.EnqueueAsync(new PlainJob("ada", 2), new EnqueueOptions { Tags = ["tenant:acme"] }, Ct)).JobId;

        store.Job(both).Tags.Should().Equal("tenant", "tenant:acme");
        (await store.TaggedAsync("tenant")).Should().Equal([both], "a query by tag matches the exact string, so 'tenant' does not find 'tenant:acme'");
        (await store.TaggedAsync("tenant:acme")).Should().BeEquivalentTo([both, valueOnly]);
        (await store.TaggedAsync("acme")).Should().BeEmpty();
    }

    public static TheoryData<string> ValidTags => new(
        "billing", "tenant:acme", "team:payments.eu-1", "billing run", "é:ü", "a", "k:v", new string('t', NewJob.MaxTagLength));

    [Theory]
    [Trait("Req", "REQ-167")]
    [MemberData(nameof(ValidTags))]
    public async Task AValidTag_IsStoredAsGiven_AndFindsItsJob(string tag)
    {
        var store = NewStore();
        await using var node = await StartAsync(store);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Tags = [tag] }, Ct)).JobId;

        store.Job(id).Tags.Should().Equal(tag);
        (await store.TaggedAsync(tag)).Should().Equal(id);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task TagsFromEverySource_AreAllCarried_InTheOrderTheyWereFirstSet()
    {
        var store = NewStore();
        var script = new FlowScript().On("job", (ctx, _, ct) => ctx.AddTagAsync("run:1", ct));
        await using var node = await StartAsync(store, script: script, worker: true, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(Stamp("stamped")));

        var id = (await node.Client.EnqueueAsync(new TaggedFlowJob("job"), new EnqueueOptions { Tags = ["urgent"] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        string[] stored = ["urgent", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag, "stamped"];
        script.TagsAtStart["job"].Should().Equal(stored, "the handler sees the tags the job was stored with");
        store.Job(id).Tags.Should().Equal([.. stored, "run:1"]);
        script.Contexts["job"].Tags.Should().Equal(store.Job(id).Tags);
        foreach (var tag in store.Job(id).Tags)
        {
            (await store.TaggedAsync(tag)).Should().Equal([id], $"the job is filed under {tag}");
        }
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task ATagGivenTwiceOrByTwoSources_IsCarriedOnce_AndFiledOnce()
    {
        var store = NewStore();
        var script = new FlowScript().On("job", async (ctx, _, ct) =>
        {
            await ctx.AddTagAsync(TaggedFlowJob.AreaTag, ct);
            await ctx.AddTagAsync("stamped", ct);
        });
        await using var node = await StartAsync(store, script: script, worker: true, configure: b =>
            b.Services.AddSingleton<IEnqueueMiddleware>(Stamp("stamped", TaggedFlowJob.TeamTag, "stamped")));

        var id = (await node.Client.EnqueueAsync(
            new TaggedFlowJob("job"), new EnqueueOptions { Tags = [TaggedFlowJob.AreaTag, TaggedFlowJob.AreaTag, "urgent"] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        store.Job(id).Tags.Should().Equal(TaggedFlowJob.AreaTag, "urgent", TaggedFlowJob.TeamTag, "stamped");
        (await store.CountAsync(IJobIndex.TagIndex, TaggedFlowJob.AreaTag, Ct)).Should().Be(1);
        (await store.CountAsync(IJobIndex.TagIndex, "stamped", Ct)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task AHandlersTag_IsStoredAndFiledAtOnce_WhileTheJobRuns_AndKeptWhenTheAttemptFails()
    {
        var store = NewStore();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new FlowScript().On("job", async (ctx, _, ct) =>
        {
            await ctx.AddTagAsync("attempt:1", ct);
            await release.Task.WaitAsync(ct);
            throw new InvalidOperationException("the attempt fails after tagging");
        });
        await using var node = await StartAsync(store, script: script, worker: true);
        var id = (await node.Client.EnqueueAsync(new FlowJob("job"), ct: Ct)).JobId;

        await node.RunUntilAsync(() => store.Job(id).Tags.Contains("attempt:1"), "the handler tagged the job");
        store.Job(id).State.Should().Be(JobState.Processing, "the tag is stored while the job runs, not with the attempt's outcome");
        script.Contexts["job"].Tags.Should().Equal("attempt:1");
        (await store.TaggedAsync("attempt:1")).Should().Equal(id);

        release.SetResult();
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Failed, "the attempt failed");

        store.Job(id).Tags.Should().Equal(["attempt:1"], "a tag set in a failed attempt is kept");
        (await store.TaggedAsync("attempt:1")).Should().Equal(id);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-142")]
    public async Task ABulkRequeueByTag_RequeuesTheDeadLettersAHandlerTagged_AndNoOther()
    {
        var store = NewStore();
        var script = new FlowScript
        {
            Default = async (label, ctx, _, ct) =>
            {
                if (label == "tagged")
                {
                    await ctx.AddTagAsync("failure:carrier", ct);
                }

                throw new PermanentJobFailureException("the carrier refused");
            },
        };
        await using var node = await StartAsync(store, script: script, worker: true);
        var tagged = (await node.Client.EnqueueAsync(new FlowJob("tagged"), ct: Ct)).JobId;
        var untagged = (await node.Client.EnqueueAsync(new FlowJob("untagged"), ct: Ct)).JobId;
        await node.RunUntilAsync(
            () => store.Job(tagged).State == JobState.DeadLettered && store.Job(untagged).State == JobState.DeadLettered, "both jobs were dead-lettered");
        await node.DisposeAsync();
        await using var operatorNode = await StartAsync(store);

        var result = await operatorNode.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Tag = "failure:carrier" }, Ct);

        result.Requeued.Should().Be(1);
        store.Job(tagged).State.Should().Be(JobState.Enqueued);
        store.Job(tagged).Tags.Should().Equal(["failure:carrier"], "a requeue keeps the job's tags");
        store.Job(untagged).State.Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task AddTag_AfterTheAttemptNoLongerHoldsTheJob_Throws_AndStoresNothing()
    {
        var store = NewStore();
        var script = new FlowScript();
        await using var node = await StartAsync(store, script: script, worker: true);
        var id = (await node.Client.EnqueueAsync(new FlowJob("job"), new EnqueueOptions { Tags = ["kept"] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");
        var finished = script.Contexts["job"];

        var refused = await FluentActions.Awaiting(() => finished.AddTagAsync("late", Ct)).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain("no longer holds the job").And.NotContain("late");
        store.Job(id).Tags.Should().Equal("kept");
        finished.Tags.Should().Equal("kept");
        (await store.TaggedAsync("late")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task AHandlerAddingTagsFromManyThreadsAtOnce_StoresEachOnce()
    {
        var store = NewStore();
        var script = new FlowScript().On("job", (ctx, _, ct) => Task.WhenAll(
            Enumerable.Range(0, 24).Select(i => Task.Run(() => ctx.AddTagAsync(i % 3 == 0 ? "same" : $"t:{i % 6}", ct), ct))));
        await using var node = await StartAsync(store, script: script, worker: true);

        var id = (await node.Client.EnqueueAsync(new FlowJob("job"), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        store.Job(id).Tags.Should().BeEquivalentTo(["same", "t:1", "t:2", "t:4", "t:5"]);
        script.Contexts["job"].Tags.Should().BeEquivalentTo(store.Job(id).Tags);
        (await store.CountAsync(IJobIndex.TagIndex, "same", Ct)).Should().Be(1);
    }

    internal static readonly string[] MalformedKindNames =
    [
        "empty", "two colons", "empty key", "empty value", "leading white space", "trailing white space", "white space before the colon",
        "white space after the colon", "control character", "unpaired surrogate", "too long",
    ];

    public static TheoryData<string> MalformedKinds => new(MalformedKindNames);

    [Theory]
    [Trait("Req", "REQ-167")]
    [MemberData(nameof(MalformedKinds))]
    public async Task AMalformedTagInTheOptions_FailsEveryCreatingCall_WithAMessageThatNeverQuotesIt_AndStoresNothing(string kind)
    {
        var tag = Malformed(kind);
        var store = NewStore();
        await using var node = await StartAsync(store);
        var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "test", Ct)).JobId;
        var options = new EnqueueOptions { Tags = ["fine", tag] };
        var client = node.Client;
        Func<Task>[] calls =
        [
            () => client.EnqueueAsync(new PlainJob("ada", 1), options, Ct),
            () => client.ScheduleAsync(new PlainJob("ada", 1), TimeSpan.FromHours(1), options, Ct),
            () => client.EnqueueManyAsync([new PlainJob("ada", 1)], _ => options, Ct),
            () => client.ContinueWithAsync(parent, new PlainJob("ada", 1), ContinuationCondition.OnSuccess, options, Ct),
            () => client.ChainAsync([new ChainStep(new PlainJob("ada", 1)), new ChainStep(new PlainJob("ada", 2), options)], Ct),
            () => client.CreateBatchAsync("export", [new BatchJob(new PlainJob("ada", 1), options)], ct: Ct),
            () => client.CreateBatchAsync(
                "export", [new BatchJob(new PlainJob("ada", 1))], [new BatchContinuation(new PlainJob("ada", 2), ContinuationCondition.OnBatchCompleted, options)], Ct),
        ];

        foreach (var call in calls)
        {
            var refused = await call.Should().ThrowAsync<ArgumentException>();
            NeverQuotes(refused.Which.Message, tag);
        }

        store.ListJobs().Select(j => j.Id).Should().Equal([parent], "no call stored anything");
    }

    [Theory]
    [Trait("Req", "REQ-167")]
    [MemberData(nameof(MalformedKinds))]
    public async Task AMalformedTagFromMiddleware_IsRefusedByAddTag_AndTheCallStoresNothing(string kind)
    {
        var tag = Malformed(kind);
        var store = NewStore();
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(Stamp(tag)));

        var refused = await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2)], ct: Ct))
            .Should().ThrowAsync<ArgumentException>();

        NeverQuotes(refused.Which.Message, tag);
        store.ListJobs().Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-167")]
    [MemberData(nameof(MalformedKinds))]
    public async Task AMalformedTagFromTheHandler_IsRefusedByAddTagAsync_AndNothingIsAdded(string kind)
    {
        var tag = Malformed(kind);
        var store = NewStore();
        Exception? refused = null;
        var script = new FlowScript().On("job", async (ctx, _, ct) =>
        {
            try
            {
                await ctx.AddTagAsync(tag, ct);
            }
            catch (ArgumentException exception)
            {
                refused = exception;
            }
        });
        await using var node = await StartAsync(store, script: script, worker: true);

        var id = (await node.Client.EnqueueAsync(new FlowJob("job"), new EnqueueOptions { Tags = ["kept"] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        refused.Should().NotBeNull();
        NeverQuotes(refused!.Message, tag);
        store.Job(id).Tags.Should().Equal("kept");
        script.Contexts["job"].Tags.Should().Equal("kept");
    }

    public static TheoryData<Type> BadlyTaggedTypes => new(
        typeof(TwoColonTagJob), typeof(EmptyTagJob), typeof(PaddedTagJob), typeof(TabTagJob), typeof(TwentyOneTagsJob));

    [Theory]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-17")]
    [MemberData(nameof(BadlyTaggedTypes))]
    public void AMalformedTagAttribute_FailsTheTypesRegistration_WithAMessageThatNeverQuotesIt(Type jobType)
    {
        var registry = new JobRegistry();

        var refused = FluentActions.Invoking(() => registry.Register(jobType, Handlers.Noop(jobType))).Should().Throw<InvalidOperationException>();

        refused.Which.Message.Should().StartWith($"The job type {jobType.FullName} has invalid metadata:").And.Contain("[Tag] is not valid");
        refused.Which.Message.Should().NotContain("zq");
        registry.Registrations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task AMalformedTagAttribute_FailsTheHostsStart()
    {
        var act = async () =>
        {
            await using var node = await JobNode.StartAsync(NewStore(), configure: b => b.AddJob<TwoColonTagJob, NoopHandler<TwoColonTagJob>>());
        };

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("[Tag] is not valid");
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task TwentyTagsFromTheSourcesTogether_AreStored_AndOneMoreFailsTheCall_StoringNothing()
    {
        var store = NewStore();
        var stamps = new List<string>();
        await using var node = await StartAsync(store, configure: b =>
            b.Services.AddSingleton<IEnqueueMiddleware>(new RecordingEnqueueMiddleware("stamp", (ctx, _) =>
            {
                foreach (var tag in stamps)
                {
                    ctx.AddTag(tag);
                }

                return Task.CompletedTask;
            })));

        var twenty = (await node.Client.EnqueueAsync(new TaggedFlowJob("job"), new EnqueueOptions { Tags = Tags("o", 18) }, Ct)).JobId;
        store.Job(twenty).Tags.Should().HaveCount(NewJob.MaxTagCount);

        var optionsOver = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Tags = Tags("o", 21) }, Ct))
            .Should().ThrowAsync<ArgumentException>();
        optionsOver.Which.Message.Should().Contain("more than 20 distinct tags");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new TaggedFlowJob("job"), new EnqueueOptions { Tags = Tags("o", 19) }, Ct))
            .Should().ThrowAsync<ArgumentException>("19 tags with the type's two make 21");

        stamps.AddRange(Tags("m", 3));
        var middlewareOver = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new TaggedFlowJob("job"), new EnqueueOptions { Tags = Tags("o", 16) }, Ct))
            .Should().ThrowAsync<ArgumentException>();
        middlewareOver.Which.Message.Should().Contain("21 distinct tags").And.Contain("at most 20");

        store.ListJobs().Select(j => j.Id).Should().Equal([twenty], "a call refused for its tag count stores nothing");
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public async Task AHandlerOfAJobWithTwentyTags_CanRepeatOne_ButAddingAnotherThrows_AndNothingIsAdded()
    {
        var store = NewStore();
        Exception? refused = null;
        var script = new FlowScript().On("job", async (ctx, _, ct) =>
        {
            await ctx.AddTagAsync("o:1", ct);
            try
            {
                await ctx.AddTagAsync("one-too-many", ct);
            }
            catch (InvalidOperationException exception)
            {
                refused = exception;
            }
        });
        await using var node = await StartAsync(store, script: script, worker: true);

        var id = (await node.Client.EnqueueAsync(new FlowJob("job"), new EnqueueOptions { Tags = Tags("o", 20) }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job ran");

        refused.Should().NotBeNull("a job carries at most 20 tags");
        refused!.Message.Should().Contain("20").And.NotContain("one-too-many");
        store.Job(id).Tags.Should().Equal(Tags("o", 20));
        (await store.TaggedAsync("one-too-many")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-16")]
    public async Task InATestContext_AddTagAsync_ChecksTheTagAndAddsItToTheContextOnly()
    {
        var ctx = JobContext.CreateForTest(tags: ["kept", "kept", "team:payments"]);

        ctx.Tags.Should().Equal("kept", "team:payments");
        await ctx.AddTagAsync("added", Ct);
        await ctx.AddTagAsync("kept", Ct);
        ctx.Tags.Should().Equal("kept", "team:payments", "added");

        await FluentActions.Awaiting(() => ctx.AddTagAsync("zq:a:b", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => ctx.AddTagAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => ctx.AddTagAsync("never", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        ctx.Tags.Should().Equal("kept", "team:payments", "added");
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-16")]
    public async Task InATestContext_TheTwentyTagLimitHolds_AndMalformedTagsAreRefused()
    {
        var full = JobContext.CreateForTest(tags: Tags("o", 20));

        await full.AddTagAsync("o:3", Ct);
        await FluentActions.Awaiting(() => full.AddTagAsync("new", Ct)).Should().ThrowAsync<InvalidOperationException>();
        full.Tags.Should().HaveCount(20);

        FluentActions.Invoking(() => JobContext.CreateForTest(tags: ["fine", " zq"])).Should().Throw<ArgumentException>()
            .Which.Message.Should().Contain("index 1").And.NotContain("zq");
        FluentActions.Invoking(() => JobContext.CreateForTest(tags: Tags("o", 21))).Should().Throw<ArgumentException>();
    }

    internal static RecordingEnqueueMiddleware Stamp(params string[] tags) =>
        new("stamp", (ctx, _) =>
        {
            foreach (var tag in tags)
            {
                ctx.AddTag(tag);
            }

            return Task.CompletedTask;
        });

    internal static string[] Tags(string key, int count) => [.. Enumerable.Range(1, count).Select(i => $"{key}:{i}")];

    /// <summary>A tag that breaks the rule as <paramref name="kind"/> says, holding "zq" so a message can be searched for it.</summary>
    internal static string Malformed(string kind) => kind switch
    {
        "empty" => "",
        "two colons" => "zq:a:b",
        "empty key" => ":zq",
        "empty value" => "zq:",
        "leading white space" => " zq",
        "trailing white space" => "zq ",
        "white space before the colon" => "zq :v",
        "white space after the colon" => "zq: v",
        "control character" => "zq" + (char)1 + "v",
        "unpaired surrogate" => "zq" + (char)0xDC00,
        "too long" => "zq" + new string('v', NewJob.MaxTagLength - 1),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    internal static void NeverQuotes(string message, string tag)
    {
        message.Should().NotContain("zq", "a tag is application data and never quoted");
        if (tag.Trim().Length > 2)
        {
            message.Should().NotContain(tag);
        }
    }

    [Tag("zq:a:b")]
    public sealed record TwoColonTagJob : IJob;

    [Tag("")]
    public sealed record EmptyTagJob : IJob;

    [Tag("fine")]
    [Tag(" zq")]
    public sealed record PaddedTagJob : IJob;

    [Tag("zq\tv")]
    public sealed record TabTagJob : IJob;

    [Tag("t:1")]
    [Tag("t:2")]
    [Tag("t:3")]
    [Tag("t:4")]
    [Tag("t:5")]
    [Tag("t:6")]
    [Tag("t:7")]
    [Tag("t:8")]
    [Tag("t:9")]
    [Tag("t:10")]
    [Tag("t:11")]
    [Tag("t:12")]
    [Tag("t:13")]
    [Tag("t:14")]
    [Tag("t:15")]
    [Tag("t:16")]
    [Tag("t:17")]
    [Tag("t:18")]
    [Tag("t:19")]
    [Tag("t:20")]
    [Tag("t:21")]
    public sealed record TwentyOneTagsJob : IJob;
}
