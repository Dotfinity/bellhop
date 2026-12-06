using System.Collections.Concurrent;
using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests.Tags;

/// <summary>
/// Tags and correlation ids end to end on PostgreSQL: a node enqueues through its client and runs the jobs, and a store
/// of its own reads what was stored, through the secondary index and the jobs list.
/// </summary>
public sealed class TagNodeTests(PostgresServer server)
{
    private const int _seeds = 4;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tag property on PostgreSQL, the run shared with the in-memory store's test: see <see cref="TagPropertyRun"/>.</summary>
    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-308")]
    public async Task OverRandomJobsAndTagSources_AQueryByATag_ItsCount_AndTheListFilteredByIt_GiveExactlyTheJobsCarryingIt()
    {
        var seen = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(_seeds, async random =>
        {
            var run = new TagPropertyRun(random, seen);
            await using var db = await server.CreateDatabaseAsync();
            await using var store = await db.CreateMigratedStoreAsync();
            await using var reader = db.CreateStore();
            await using var node = await JobNode.StartAsync(
                store,
                worker: true,
                configure: b =>
                {
                    b.AddFlowJobs(run.Script);
                    b.Services.AddSingleton(run.Middleware);
                },
                clock: await db.NowAsync());
            await run.RunAsync(
                node.Client,
                reader,
                minJobs: 4,
                maxJobs: 12,
                ids => Polling.UntilAsync(
                    async () =>
                    {
                        node.Clock.Advance(node.PollInterval);
                        foreach (var id in ids)
                        {
                            if ((await reader.GetJobAsync(id, Ct))!.State != JobState.Succeeded)
                            {
                                return false;
                            }
                        }

                        return true;
                    },
                    "every job ran"));
        });

        foreach (var source in TagPropertyRun.Sources)
        {
            seen.GetValueOrDefault(source).Should().BeGreaterThan(3, $"every source is exercised; seen {string.Join(", ", seen)}");
        }
    }

    [Fact]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-308")]
    public async Task AJobEnqueuedUnderAnActivity_CarriesItsTraceId_TheHandlerSeesIt_AndTheIndexAndTheListFindTheJobByIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var reader = db.CreateStore();
        var script = new FlowScript();
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(script), clock: await db.NowAsync());
        await using var other = await JobNode.StartAsync(db.CreateStore(), configure: b => b.AddFlowJobs(new FlowScript()), clock: await db.NowAsync());

        JobId id;
        string traceId;
        using (var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            traceId = request.TraceId.ToHexString();
            id = (await node.Client.EnqueueAsync(new FlowJob("root"), ct: Ct)).JobId;
        }

        JobId unrelated;
        using (new Activity("another-request").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            unrelated = (await other.Client.EnqueueAsync(new FlowJob("unrelated"), ct: Ct)).JobId;
        }

        await Polling.UntilAsync(
            async () =>
            {
                node.Clock.Advance(node.PollInterval);
                return (await reader.GetJobAsync(id, Ct))!.State == JobState.Succeeded
                    && (await reader.GetJobAsync(unrelated, Ct))!.State == JobState.Succeeded;
            },
            "both jobs ran");

        script.Contexts["root"].CorrelationId.Should().Be(traceId, "the handler sees the id captured from the enqueuing Activity");
        (await reader.GetJobAsync(id, Ct))!.CorrelationId.Should().Be(traceId);
        (await reader.IndexedAsync(IJobIndex.CorrelationIdIndex, traceId)).Should().Equal(id);
        (await reader.CountAsync(IJobIndex.CorrelationIdIndex, traceId, Ct)).Should().Be(1);
        (await reader.QueryJobsAsync(new JobQuery(correlationId: traceId), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal(id);
        (await reader.GetJobAsync(unrelated, Ct))!.CorrelationId.Should().NotBe(traceId, "a job enqueued under another Activity has another id");
    }
}
