using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Every continuation and every job created during a job's execution carries its parent's correlation id, whatever a
/// configured source or the current Activity would give: one id finds a whole flow of jobs.
/// </summary>
public sealed class CorrelationInheritanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> HandlerCalls => new(
        "enqueue", "enqueue after a yield", "enqueue from Task.Run", "schedule at", "schedule after", "enqueue many");

    [Theory]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-154")]
    [MemberData(nameof(HandlerCalls))]
    public async Task AJobAHandlerCreates_CarriesTheRunningJobsCorrelationId_AndHasItAsParent_ThoughTheAccessorGivesAnother(string how)
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = "flow-1" };
        var children = new ConcurrentQueue<JobId>();
        var script = new FlowScript().On("root", async (ctx, client, ct) =>
        {
            accessor.Value = "another-request";
            foreach (var created in await CreateChildrenAsync(client, ctx, how, ct))
            {
                children.Enqueue(created);
            }
        });
        await using var node = await StartAsync(store, accessor, script: script, worker: true);
        using var activity = new Activity("request").Start();

        var root = (await node.Client.EnqueueAsync(new FlowJob("root"), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(root).State == JobState.Succeeded, "the root's handler ran");

        children.Should().NotBeEmpty();
        children.Should().AllSatisfy(child =>
            (store.Job(child).CorrelationId, store.Job(child).ParentId).Should().Be(("flow-1", (JobId?)root)));
        accessor.Reads.Should().Be(1, "a job created during an execution takes the running job's id without reading the accessor");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    public async Task AChildOfAJobStoredWithoutACorrelationId_CapturesItsOwn()
    {
        var store = NewStore();
        var children = new ConcurrentQueue<JobId>();
        var script = new FlowScript().On("legacy", async (ctx, client, ct) => children.Enqueue((await client.EnqueueAsync(new FlowJob("child"), ct: ct)).JobId));
        await using var node = await StartAsync(store, new FakeCorrelationIdAccessor { Value = "captured" }, script: script, worker: true);
        var legacy = (await store.CreateJobAsync(new NewJob("FlowJob", Payload(new FlowJob("legacy")), "default"), "older-node", Ct)).JobId;

        await node.RunUntilAsync(() => store.Job(legacy).State == JobState.Succeeded, "the legacy job ran");

        script.Contexts["legacy"].CorrelationId.Should().BeNull("an older version stored no correlation id");
        store.Job(children.Single()).CorrelationId.Should().Be("captured", "with no parent id to hand on, the child captures one");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    public async Task AContinuationCreatedOutsideAnyHandler_CarriesItsParentsCorrelationId_UnderAnotherActivityAndAccessorValue()
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = "order-7" };
        await using var node = await StartAsync(store, accessor);
        var parent = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        accessor.Value = "another-request";
        using var activity = new Activity("another-request").Start();
        var continuation = (await node.Client.ContinueWithAsync(parent, new PlainJob("ada", 2), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        (store.Job(continuation).CorrelationId, store.Job(continuation).ParentId).Should().Be(("order-7", (JobId?)parent));
    }

    [Fact]
    [Trait("Req", "INV-127")]
    public async Task AContinuationAHandlerCreatesOfAnotherJob_CarriesThatJobsCorrelationId_NotTheRunningJobs()
    {
        var store = NewStore();
        var other = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", JobNode.NoClaimsQueue, correlationId: "flow-other"), "test", Ct)).JobId;
        var created = new ConcurrentQueue<JobId>();
        var script = new FlowScript().On("runner", async (ctx, client, ct) =>
        {
            created.Enqueue((await client.ContinueWithAsync(other, new FlowJob("continuation"), ContinuationCondition.OnCompletion, ct: ct)).JobId);
            created.Enqueue((await client.ContinueWithAsync(ctx.JobId, new FlowJob("own"), ContinuationCondition.OnSuccess, ct: ct)).JobId);
        });
        await using var node = await StartAsync(store, script: script, worker: true);
        var runner = (await store.CreateJobAsync(new NewJob("FlowJob", Payload(new FlowJob("runner")), "default", correlationId: "flow-runner"), "test", Ct)).JobId;

        await node.RunUntilAsync(() => store.Job(runner).State == JobState.Succeeded && created.Count == 2, "the runner created its continuations");

        var (ofOther, ofItself) = (created.First(), created.Last());
        (store.Job(ofOther).CorrelationId, store.Job(ofOther).ParentId).Should().Be(("flow-other", (JobId?)other), "a continuation's parent is the job it continues");
        (store.Job(ofItself).CorrelationId, store.Job(ofItself).ParentId).Should().Be(("flow-runner", (JobId?)runner));
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-176")]
    public async Task EveryStepOfAChain_CarriesTheFirstStepsCorrelationId()
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Next = read => $"call-{read}" };
        await using var node = await StartAsync(store, accessor);

        var steps = await node.Client.ChainAsync(
            [new ChainStep(new PlainJob("ada", 1)), new ChainStep(new PlainJob("ada", 2)), new ChainStep(new PlainJob("ada", 3))], Ct);

        steps.Select(s => store.Job(s.JobId).CorrelationId).Should().AllBe("call-1");
        store.Job(steps[2].JobId).ParentId.Should().Be(steps[1].JobId, "each later step continues the one before it");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-176")]
    public async Task AChainAHandlerCreates_CarriesTheRunningJobsCorrelationId_InEveryStep()
    {
        var store = NewStore();
        IReadOnlyList<EnqueueResult> steps = [];
        var script = new FlowScript().On("root", async (ctx, client, ct) =>
            steps = await client.ChainAsync([new ChainStep(new FlowJob("s1")), new ChainStep(new FlowJob("s2")), new ChainStep(new FlowJob("s3"))], ct));
        await using var node = await StartAsync(store, new FakeCorrelationIdAccessor { Value = "another-request" }, script: script, worker: true);
        var root = (await store.CreateJobAsync(new NewJob("FlowJob", Payload(new FlowJob("root")), "default", correlationId: "flow-root"), "test", Ct)).JobId;

        // The chain can run to its end before the root handler gets back from ChainAsync, so the steps are read once the
        // root has succeeded, which it does only after its handler returned.
        await node.RunUntilAsync(() => script.Ran.Contains("s3") && store.Job(root).State == JobState.Succeeded, "the whole chain ran and its creator ended");

        steps.Select(s => store.Job(s.JobId).CorrelationId).Should().AllBe("flow-root");
        store.Job(steps[0].JobId).ParentId.Should().Be(root);
        script.Contexts["s3"].CorrelationId.Should().Be("flow-root", "the last step's handler sees the flow's id");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-150")]
    public async Task AChainStepAfterADuplicate_ContinuesTheJobHoldingTheKey_AndCarriesItsCorrelationId()
    {
        var store = NewStore();
        var accessor = new FakeCorrelationIdAccessor { Value = "holder-request" };
        await using var node = await StartAsync(store, accessor);
        var holder = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { UniqueKey = "export-7" }, Ct)).JobId;

        accessor.Value = "chain-request";
        var steps = await node.Client.ChainAsync(
            [new ChainStep(new PlainJob("ada", 2), new EnqueueOptions { UniqueKey = "export-7" }), new ChainStep(new PlainJob("ada", 3)), new ChainStep(new PlainJob("ada", 4))],
            Ct);

        (steps[0].JobId, steps[0].WasDuplicate).Should().Be((holder, true));
        store.Job(steps[1].JobId).ParentId.Should().Be(holder, "the step continues the job that holds the first step's key");
        steps.Skip(1).Select(s => store.Job(s.JobId).CorrelationId).Should().AllBe("holder-request", "the later steps carry the holder's id, not the call's");
        store.Job(holder).CorrelationId.Should().Be("holder-request", "nothing changes a stored job's correlation id");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-181")]
    public async Task ABatchAHandlerCreates_GivesItsMembersAndItsContinuationsTheRunningJobsCorrelationId()
    {
        var store = NewStore();
        BatchResult? batch = null;
        var script = new FlowScript().On("root", async (ctx, client, ct) =>
            batch = await client.CreateBatchAsync(
                "export",
                [new BatchJob(new FlowJob("m1")), new BatchJob(new FlowJob("m2"))],
                [new BatchContinuation(new FlowJob("after"), ContinuationCondition.OnBatchCompleted)],
                ct));
        await using var node = await StartAsync(store, new FakeCorrelationIdAccessor { Value = "another-request" }, script: script, worker: true);
        var root = (await store.CreateJobAsync(new NewJob("FlowJob", Payload(new FlowJob("root")), "default", correlationId: "flow-root"), "test", Ct)).JobId;

        // As for a chain: the batch can finish before the root handler gets back from CreateBatchAsync.
        await node.RunUntilAsync(() => script.Ran.Contains("after") && store.Job(root).State == JobState.Succeeded, "the batch's continuation ran and its creator ended");

        batch!.Jobs.Should().AllSatisfy(m => (store.Job(m.JobId).CorrelationId, store.Job(m.JobId).ParentId).Should().Be(("flow-root", (JobId?)root)));
        var continuation = store.Job(batch.Continuations.Single().JobId);
        (continuation.CorrelationId, continuation.ParentId).Should().Be(("flow-root", (JobId?)null), "a batch continuation has no parent and carries its call's id");
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-154")]
    public async Task HandlersWithDifferentCorrelationIdsRunningAtOnce_GiveEveryChildItsOwnParentsId()
    {
        const int parents = 16;
        var store = NewStore();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var children = new ConcurrentQueue<(string By, JobId Id)>();
        var script = new FlowScript
        {
            Default = async (label, ctx, client, ct) =>
            {
                if (!label.StartsWith("parent-", StringComparison.Ordinal))
                {
                    return;
                }

                if (Interlocked.Increment(ref entered) == parents)
                {
                    all.TrySetResult();
                }

                await all.Task.WaitAsync(ct);
                foreach (var how in new[] { "enqueue", "enqueue after a yield", "enqueue from Task.Run", "schedule after", "continuation", "chain", "batch" })
                {
                    foreach (var id in await CreateChildrenAsync(client, ctx, how, ct))
                    {
                        children.Enqueue((label, id));
                    }
                }
            },
        };
        await using var node = await StartAsync(
            store, new FakeCorrelationIdAccessor { Value = "another-request" }, script: script, worker: true, configure: b => b.AddWorker(o => o.Concurrency = parents + 8));
        var labels = new ConcurrentDictionary<JobId, string>();
        for (var n = 1; n <= parents; n++)
        {
            var id = (await store.CreateJobAsync(new NewJob("FlowJob", Payload(new FlowJob($"parent-{n}")), "default", correlationId: $"flow-{n}"), "test", Ct)).JobId;
            labels[id] = $"parent-{n}";
        }

        await node.RunUntilAsync(
            () => labels.Keys.All(id => store.Job(id).State == JobState.Succeeded), "every parent created its children", TimeSpan.FromMilliseconds(100));

        children.Should().HaveCount(parents * 9, "each parent made seven calls creating nine jobs");
        foreach (var (by, id) in children)
        {
            store.Job(id).CorrelationId.Should().Be("flow-" + by["parent-".Length..], $"job {id} was created by the handler of {by}");
        }
    }

    internal static string Payload(FlowJob job) => JsonSerializer.Serialize(job);

    /// <summary>The jobs one creating call of a handler makes, each a <see cref="FlowJob"/> with no step of its own.</summary>
    private static async Task<IReadOnlyList<JobId>> CreateChildrenAsync(IJobClient client, JobContext ctx, string how, CancellationToken ct)
    {
        var child = new FlowJob("child");
        switch (how)
        {
            case "enqueue":
                return [(await client.EnqueueAsync(child, ct: ct)).JobId];
            case "enqueue after a yield":
                await Task.Yield();
                await Task.Delay(1, ct);
                return [(await client.EnqueueAsync(child, ct: ct)).JobId];
            case "enqueue from Task.Run":
                return [(await Task.Run(() => client.EnqueueAsync(child, ct: ct), ct)).JobId];
            case "schedule at":
                return [(await client.ScheduleAsync(child, JobNode.Start.AddDays(1), ct: ct)).JobId];
            case "schedule after":
                return [(await client.ScheduleAsync(child, TimeSpan.FromDays(1), ct: ct)).JobId];
            case "enqueue many":
                return [.. (await client.EnqueueManyAsync([child, new FlowJob("child-2")], ct: ct)).Select(r => r.JobId)];
            case "continuation":
                return [(await client.ContinueWithAsync(ctx.JobId, child, ContinuationCondition.OnSuccess, ct: ct)).JobId];
            case "chain":
                return [.. (await client.ChainAsync([new ChainStep(child), new ChainStep(new FlowJob("child-2"))], ct)).Select(r => r.JobId)];
            default:
                var batch = await client.CreateBatchAsync(
                    "children", [new BatchJob(child)], [new BatchContinuation(new FlowJob("child-after"), ContinuationCondition.OnBatchCompleted)], ct);
                return [.. batch.Jobs.Concat(batch.Continuations).Select(r => r.JobId)];
        }
    }
}
