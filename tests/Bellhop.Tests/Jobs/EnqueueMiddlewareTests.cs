using System.Collections.Concurrent;
using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Jobs.CorrelationIdTests;
using static Bellhop.Tests.Jobs.TagTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Enqueue middleware registered in dependency injection stamps every job an application creates, through each creating
/// method of the client and from a handler: a tag, filed in the index, and a typed parameter the handler reads back. It
/// sees the job before it is stored, cannot change its correlation id, runs in registration order, and a failure in it
/// stores nothing. Jobs Bellhop creates itself, the occurrences of recurring jobs, are not stamped.
/// </summary>
public sealed class EnqueueMiddlewareTests
{
    private const string _stampTag = "tenant:acme";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-29")]
    [Trait("Req", "TECH-124")]
    public void IEnqueueMiddleware_IsAPublicInterfaceOfTheCorePackage_InTheRootNamespace()
    {
        var contract = typeof(IEnqueueMiddleware);

        (contract.IsInterface, contract.IsPublic, contract.Namespace).Should().Be((true, true, "Bellhop"));
        contract.Assembly.Should().BeSameAs(typeof(IJobClient).Assembly, "it ships in the Bellhop core package");
        var member = contract.GetMethods().Should().ContainSingle().Subject;
        (member.Name, member.ReturnType).Should().Be((nameof(IEnqueueMiddleware.OnEnqueueAsync), typeof(Task)));
        member.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(EnqueueContext), typeof(CancellationToken));
        (typeof(EnqueueContext).IsPublic, typeof(EnqueueContext).Namespace, typeof(EnqueueContext).IsSealed).Should().Be((true, "Bellhop", true));
        typeof(EnqueueContext).GetConstructors().Should().BeEmpty("only Bellhop builds the context of a job it is about to store");
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    [Trait("Req", "INV-127")]
    public void EnqueueContext_LetsNoMiddlewareChangeACorrelationId()
    {
        var correlationId = typeof(EnqueueContext).GetProperty(nameof(EnqueueContext.CorrelationId))!;

        correlationId.CanWrite.Should().BeFalse("a correlation id is set once, by the inheritance and capture rules");
        typeof(EnqueueContext).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).Should().BeEmpty();
        typeof(EnqueueOptions).GetProperty("CorrelationId").Should().BeNull("a caller cannot give a correlation id either");
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-19")]
    public async Task MiddlewareInDependencyInjection_StampsATagAndATenantId_OnEveryJobOfEveryCreatingMethod_AndFromAHandler()
    {
        var store = NewStore();
        var tenants = new ConcurrentDictionary<JobId, TenantId>();
        var fromHandler = new ConcurrentQueue<JobId>();
        var script = new FlowScript
        {
            Default = (_, ctx, _, _) =>
            {
                tenants[ctx.JobId] = ctx.Parameters.Get<TenantId>("tenant");
                return Task.CompletedTask;
            },
        }.On("spawner", async (ctx, client, ct) =>
        {
            tenants[ctx.JobId] = ctx.Parameters.Get<TenantId>("tenant");
            fromHandler.Enqueue((await client.EnqueueAsync(new FlowJob("handler-child"), ct: ct)).JobId);
            foreach (var step in await client.ChainAsync([new ChainStep(new FlowJob("handler-chain-1")), new ChainStep(new FlowJob("handler-chain-2"))], ct))
            {
                fromHandler.Enqueue(step.JobId);
            }
        });
        await using var node = await StartAsync(store, script: script, worker: true, configure: b => b.Services.AddSingleton<IEnqueueMiddleware, TenantStamp>());
        var client = node.Client;

        var created = new List<JobId>
        {
            (await client.EnqueueAsync(new FlowJob("enqueue"), ct: Ct)).JobId,
            (await client.ScheduleAsync(new FlowJob("schedule-at"), JobNode.Start, ct: Ct)).JobId,
            (await client.ScheduleAsync(new FlowJob("schedule-after"), TimeSpan.Zero, ct: Ct)).JobId,
        };
        created.AddRange((await client.EnqueueManyAsync([new FlowJob("many-1"), new FlowJob("many-2")], ct: Ct)).Select(r => r.JobId));
        created.Add((await client.ContinueWithAsync(created[0], new FlowJob("continuation"), ContinuationCondition.OnSuccess, ct: Ct)).JobId);
        created.AddRange((await client.ChainAsync([new ChainStep(new FlowJob("chain-1")), new ChainStep(new FlowJob("chain-2"))], Ct)).Select(r => r.JobId));
        var batch = await client.CreateBatchAsync(
            "export",
            [new BatchJob(new FlowJob("member-1")), new BatchJob(new FlowJob("member-2"))],
            [new BatchContinuation(new FlowJob("batch-continuation"), ContinuationCondition.OnBatchSucceeded)],
            Ct);
        created.AddRange(batch.Jobs.Concat(batch.Continuations).Select(r => r.JobId));
        created.Add((await client.EnqueueAsync(new FlowJob("spawner"), ct: Ct)).JobId);

        await node.RunUntilAsync(
            () => fromHandler.Count == 3 && created.Concat(fromHandler).All(id => store.Job(id).State == JobState.Succeeded), "every job ran");

        var every = created.Concat(fromHandler).ToList();
        every.Should().HaveCount(15);
        every.Should().AllSatisfy(id =>
        {
            store.Job(id).Tags.Should().Equal(_stampTag);
            tenants[id].Should().Be(new TenantId("acme"), "the handler reads back the typed parameter the middleware set");
        });
        (await store.TaggedAsync(_stampTag)).Should().BeEquivalentTo(every, "every stamped job is filed under the tag");
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    public async Task TheMiddleware_SeesTheJobAsItWillBeStored_WithItsCorrelationIdAndTheTagsSoFar()
    {
        var store = NewStore();
        var seen = new RecordingEnqueueMiddleware("seen");
        var accessor = new FakeCorrelationIdAccessor { Value = "order-42" };
        await using var node = await StartAsync(store, accessor, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(seen));
        var job = new TaggedFlowJob("job");

        var id = (await node.Client.EnqueueAsync(job, new EnqueueOptions { Tags = ["urgent"], Queue = "reports" }, Ct)).JobId;
        var continuation = (await node.Client.ContinueWithAsync(id, new FlowJob("next"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        var first = seen.Jobs[0];
        first.Job.Should().BeSameAs(job);
        (first.JobType, first.JobName, first.Queue, first.ParentId).Should().Be((typeof(TaggedFlowJob), "TaggedFlowJob", "reports", (JobId?)null));
        first.CorrelationId.Should().Be(store.Job(id).CorrelationId).And.Be("order-42");
        first.Tags.Should().Equal("urgent", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag);
        (seen.Jobs[1].ParentId, seen.Jobs[1].JobName, seen.Jobs[1].Queue).Should().Be(((JobId?)id, "FlowJob", "default"));
        store.Job(continuation).CorrelationId.Should().Be("order-42");
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    public async Task EveryRegisteredMiddleware_RunsOncePerJob_InRegistrationOrder_EachSeeingTheTagsOfThoseBefore()
    {
        var store = NewStore();
        var order = new ConcurrentQueue<string>();
        var first = new RecordingEnqueueMiddleware("first", (ctx, _) => Add(ctx, "first"), order);
        var second = new RecordingEnqueueMiddleware("second", (ctx, _) => Add(ctx, "second"), order);
        await using var node = await StartAsync(store, configure: b =>
            b.Services.AddSingleton<IEnqueueMiddleware>(first).AddSingleton<IEnqueueMiddleware>(second));

        var results = await node.Client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2)], _ => new EnqueueOptions { Tags = ["given"] }, Ct);

        order.Should().Equal("first", "second", "first", "second");
        second.Jobs.Should().AllSatisfy(job => job.Tags.Should().Equal("given", "first"));
        results.Should().AllSatisfy(r => store.Job(r.JobId).Tags.Should().Equal("given", "first", "second"));

        static Task Add(EnqueueContext ctx, string tag)
        {
            ctx.AddTag(tag);
            return Task.CompletedTask;
        }
    }

    public static TheoryData<string> Calls => new("enqueue", "enqueue many", "chain", "batch member", "batch continuation");

    [Theory]
    [Trait("Req", "TECH-29")]
    [MemberData(nameof(Calls))]
    public async Task AMiddlewareThatThrows_FailsTheCall_AndNothingOfItIsStored(string call)
    {
        var store = NewStore();
        var failure = new InvalidOperationException("the tenant is unknown");
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(new RecordingEnqueueMiddleware(
            "strict", (ctx, _) => ctx.Job is PlainJob { Count: 2 } ? Task.FromException(failure) : Task.CompletedTask)));
        var client = node.Client;
        Func<Task> act = call switch
        {
            "enqueue" => () => client.EnqueueAsync(new PlainJob("ada", 2), ct: Ct),
            "enqueue many" => () => client.EnqueueManyAsync([new PlainJob("ada", 1), new PlainJob("ada", 2), new PlainJob("ada", 3)], ct: Ct),
            "chain" => () => client.ChainAsync([new ChainStep(new PlainJob("ada", 1)), new ChainStep(new PlainJob("ada", 2))], Ct),
            "batch member" => () => client.CreateBatchAsync("export", [new BatchJob(new PlainJob("ada", 1)), new BatchJob(new PlainJob("ada", 2))], ct: Ct),
            _ => () => client.CreateBatchAsync(
                "export", [new BatchJob(new PlainJob("ada", 1))], [new BatchContinuation(new PlainJob("ada", 2), ContinuationCondition.OnBatchCompleted)], Ct),
        };

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        store.ListJobs().Should().BeEmpty("the middleware runs before anything of the call is stored");
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    public async Task AMiddlewareThatReturnsNoTask_FailsTheCall_AndNothingIsStored()
    {
        var store = NewStore();
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware, NoTaskMiddleware>());

        var refused = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain(nameof(NoTaskMiddleware)).And.Contain("nothing was stored");
        store.ListJobs().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-29")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    public async Task ARecurringOccurrence_IsNotStamped_AndCarriesItsTypesTags_AndACapturedCorrelationId()
    {
        var store = NewStore();
        var stamp = Stamp("stamped");
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(stamp));
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();
        await manager.AddAsync("nightly-tagged", "0 3 * * *", new TaggedFlowJob("occurrence"), ct: Ct);

        var occurrence = await manager.TriggerAsync("nightly-tagged", ct: Ct);

        var job = store.Job(occurrence.JobId!);
        stamp.Jobs.Should().BeEmpty("enqueue middleware does not run for jobs Bellhop creates itself");
        job.Tags.Should().Equal(TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag);
        (await store.TaggedAsync(TaggedFlowJob.TeamTag)).Should().Equal(job.Id);
        job.CorrelationId.Should().NotBeNullOrEmpty();
        (await store.CorrelatedAsync(job.CorrelationId!)).Should().Equal(job.Id);
    }

    public sealed record TenantId(string Value);

    /// <summary>A broken middleware that returns no task.</summary>
    public sealed class NoTaskMiddleware : IEnqueueMiddleware
    {
        public Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct) => null!;
    }

    /// <summary>Stamps every job with the tenant's tag and its id, as an application's middleware would.</summary>
    public sealed class TenantStamp : IEnqueueMiddleware
    {
        public Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct)
        {
            ctx.AddTag(_stampTag);
            ctx.Parameters.Set("tenant", new TenantId("acme"));
            return Task.CompletedTask;
        }
    }
}
