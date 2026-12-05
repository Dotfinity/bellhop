using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The jobs list's tag and correlation-id filters over jobs tagged and correlated through the real paths: the enqueue
/// options, the running handler, and a child the handler enqueues; and the job detail shows the tags and correlation id.
/// A worker node and the dashboard's node share one in-memory store.
/// </summary>
public sealed class DashboardTagAndCorrelationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "INV-127")]
    public async Task TheTagAndCorrelationIdFilters_ListTheJobsTaggedAndCorrelatedThroughTheClientAndTheHandler()
    {
        await using var api = await MemoryJobsApi.StartAsync();
        var accessor = new FakeCorrelationIdAccessor { Value = "order-42" };
        var script = new FlowScript().On("parent", async (ctx, client, ct) =>
        {
            await ctx.AddTagAsync("handled:yes", ct);
            await client.EnqueueAsync(new FlowJob("child"), ct: ct);
        });
        await using var node = await JobNode.StartAsync(api.Store, worker: true, configure: b =>
        {
            b.Services.AddSingleton<ICorrelationIdAccessor>(accessor);
            b.AddFlowJobs(script);
        });

        var parent = (await node.Client.EnqueueAsync(new FlowJob("parent"), new EnqueueOptions { Tags = ["team:billing"] }, Ct)).JobId;
        accessor.Value = "order-43";
        var other = (await node.Client.EnqueueAsync(new FlowJob("other"), new EnqueueOptions { Tags = ["team:ops"] }, Ct)).JobId;
        await Eventually.Async(
            () => script.Ran.Contains("child") && script.Ran.Contains("other") && script.Ran.Contains("parent"),
            "every job ran",
            () => node.Clock.Advance(node.PollInterval));
        var child = script.Contexts["child"].JobId;

        (await api.ListAllAsync("tag=team%3Abilling")).Should().Equal(parent.Value);
        (await api.ListAllAsync("tag=handled%3Ayes")).Should().Equal([parent.Value], "a tag the handler set is filed too");
        (await api.ListAllAsync("tag=team")).Should().BeEmpty("a tag filter matches the exact tag");
        (await api.ListAllAsync("correlationId=order-42")).Should().BeEquivalentTo([parent.Value, child.Value], "the child carries its parent's id");
        (await api.ListAllAsync("correlationId=order-43")).Should().Equal(other.Value);
        (await api.ListAllAsync("tag=team%3Abilling&correlationId=order-43")).Should().BeEmpty();
        (await api.ListAllAsync("tag=team%3Aops&correlationId=order-43", limit: 1)).Should().Equal(other.Value);
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    public async Task TheJobDetail_ShowsTheTagsInOrder_AndTheCorrelationId_OrNullForAJobStoredWithout()
    {
        await using var api = await MemoryJobsApi.StartAsync();
        await using var node = await JobNode.StartAsync(api.Store, configure: b =>
        {
            b.Services.AddSingleton<ICorrelationIdAccessor>(new FakeCorrelationIdAccessor { Value = "order-42" });
            b.AddFlowJobs(new FlowScript());
        });

        var tagged = (await node.Client.EnqueueAsync(new TaggedFlowJob("detail"), new EnqueueOptions { Tags = ["urgent"] }, Ct)).JobId;
        var legacy = (await api.Store.CreateJobAsync(new NewJob("FlowJob", "{}", "default"), "older-node", Ct)).JobId;

        var detail = await api.DetailAsync(tagged);
        detail.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Should().Equal("urgent", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag);
        detail.GetProperty("correlationId").GetString().Should().Be("order-42");
        var none = await api.DetailAsync(legacy);
        none.GetProperty("tags").GetArrayLength().Should().Be(0);
        none.GetProperty("correlationId").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
