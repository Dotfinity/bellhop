using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Execution;

/// <summary>
/// Under inline execution a job is stored with its tags and correlation id before it runs in the call: its handler sees
/// them, can add a tag through the inline claim's lease, and the jobs it creates carry its correlation id.
/// </summary>
public sealed class InlineTagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-146")]
    public async Task AnInlineJob_SeesItsTagsAndCorrelationId_AddsATag_AndItsChildCarriesItsId()
    {
        var store = NewStore();
        JobId? child = null;
        var script = new FlowScript().On("inline", async (ctx, client, ct) =>
        {
            await ctx.AddTagAsync("inline:added", ct);
            child = (await client.EnqueueAsync(new FlowJob("inline-child"), ct: ct)).JobId;
        });
        var accessor = new FakeCorrelationIdAccessor { Value = "inline-flow" };
        await using var node = await StartAsync(store, accessor, script: script, configure: b =>
        {
            b.EnableInlineExecution();
            b.Services.AddSingleton<IEnqueueMiddleware>(Jobs.TagTests.Stamp("stamped"));
        });

        var id = (await node.Client.EnqueueAsync(new TaggedFlowJob("inline"), new EnqueueOptions { Tags = ["urgent"] }, Ct)).JobId;

        script.Ran.Should().Equal(["inline", "inline-child"], "both jobs ran inside the call");
        script.TagsAtStart["inline"].Should().Equal("urgent", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag, "stamped");
        script.Contexts["inline"].CorrelationId.Should().Be("inline-flow");
        var job = store.Job(id);
        job.State.Should().Be(JobState.Succeeded);
        job.Tags.Should().Equal("urgent", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag, "stamped", "inline:added");
        (await store.TaggedAsync("inline:added")).Should().Equal(id);
        (store.Job(child!).CorrelationId, store.Job(child!).ParentId).Should().Be(("inline-flow", (JobId?)id));
        script.Contexts["inline-child"].CorrelationId.Should().Be("inline-flow");
        (await store.CorrelatedAsync("inline-flow")).Should().BeEquivalentTo([id, child!]);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-146")]
    public async Task AfterAnInlineRunEnds_AddTagAsyncOnItsContextThrows_AndStoresNothing()
    {
        var store = NewStore();
        var script = new FlowScript();
        await using var node = await StartAsync(store, script: script, configure: b => b.EnableInlineExecution());

        var id = (await node.Client.EnqueueAsync(new FlowJob("inline"), ct: Ct)).JobId;

        await FluentActions.Awaiting(() => script.Contexts["inline"].AddTagAsync("late", Ct)).Should().ThrowAsync<InvalidOperationException>();
        store.Job(id).Tags.Should().BeEmpty();
    }
}
