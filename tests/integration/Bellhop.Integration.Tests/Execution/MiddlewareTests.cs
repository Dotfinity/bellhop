using System.Reflection;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>Execution middleware runs around the handler, in registration order, per job type, in the execution's scope.</summary>
public sealed class MiddlewareTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-28")]
    public async Task MiddlewareRegisteredAThenB_RunsAsABHandlerBA_OnEveryExecution()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<MiddlewareA>().UseMiddleware<MiddlewareB>());

        var ids = new List<JobId>();
        for (var number = 1; number <= 3; number++)
        {
            ids.Add((await node.Client.EnqueueAsync(new PipeJob(number), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

        for (var number = 1; number <= 3; number++)
        {
            log.StepsOf(number).Should().Equal(
                "MiddlewareA before", "MiddlewareB before", "handler", "MiddlewareB after", "MiddlewareA after");
        }
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    public async Task MiddlewareFilteredToJobTypeX_RunsForX_AndNeverForY()
    {
        var log = new PipelineLog();
        var asked = new List<Type>();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            worker: true,
            configure: b => b.AddPipeJobs(log).UseMiddleware<OnlyPipeJobsMiddleware>(type =>
            {
                lock (asked)
                {
                    asked.Add(type);
                }

                return type == typeof(PipeJob);
            }));

        var ids = new List<JobId>();
        for (var number = 1; number <= 4; number++)
        {
            ids.Add((await node.Client.EnqueueAsync(new PipeJob(number), ct: Ct)).JobId);
            ids.Add((await node.Client.EnqueueAsync(new OtherPipeJob(100 + number), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

        for (var number = 1; number <= 4; number++)
        {
            log.StepsOf(number).Should().Equal("OnlyPipeJobsMiddleware before", "handler", "OnlyPipeJobsMiddleware after");
            log.StepsOf(100 + number).Should().Equal(["handler"], "the middleware never runs for another job type");
        }

        asked.Should().BeEquivalentTo([typeof(PipeJob), typeof(OtherPipeJob)], "the filter is asked once per job type");
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    public async Task FilterThatThrowsOnce_FailsThatExecutionOnly_AndIsAskedAgainForTheNext()
    {
        var log = new PipelineLog();
        var calls = 0;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            worker: true,
            configure: b => b.AddPipeJobs(log).UseMiddleware<OnlyPipeJobsMiddleware>(type =>
                Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("configuration not loaded yet") : type == typeof(PipeJob)));

        var first = (await node.Client.EnqueueAsync(new PipeJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobExecutionFailed").Count == 1, "the first execution failed");
        var second = (await node.Client.EnqueueAsync(new PipeJob(2), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(second).State == JobState.Succeeded, "the next job of the type succeeded");

        node.Logged("JobExecutionFailed").Single().Message.Should().Contain(first.Value);
        log.StepsOf(1).Should().BeEmpty();
        log.StepsOf(2).Should().Equal("OnlyPipeJobsMiddleware before", "handler", "OnlyPipeJobsMiddleware after");
        Volatile.Read(ref calls).Should().Be(2, "a filter that threw is asked again, and its answer is then kept");
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "INV-122")]
    public async Task MiddlewareWithAScopedDependency_GetsANewInstanceEachExecution_AndTheHandlersWithinOne()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<ProbeMiddleware>());

        var ids = new List<JobId>();
        for (var number = 1; number <= 3; number++)
        {
            ids.Add((await node.Client.EnqueueAsync(new PipeJob(number), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

        var perExecution = Enumerable.Range(1, 3).Select(n => log.Probes[$"ProbeMiddleware {n}"]).ToList();
        perExecution.Should().OnlyHaveUniqueItems("each execution resolves its middleware in a scope of its own");
        for (var number = 1; number <= 3; number++)
        {
            log.Probes[$"handler {number}"].Should().Be(log.Probes[$"ProbeMiddleware {number}"], "middleware and handler share the scope");
            log.Probes[$"ProbeMiddleware services {number}"].Should().Be(log.Probes[$"ProbeMiddleware {number}"]);
        }
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "REQ-129")]
    public async Task MiddlewareThatThrows_FailsTheExecution_AsAThrowingHandlerDoes_AndTheHandlerNeverRuns()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<ThrowingMiddleware>());

        var id = (await node.Client.EnqueueAsync(new PipeJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Failed, "the execution failed");

        var failed = node.Logged("JobExecutionFailed").Single();
        failed.Message.Should().Contain(id.Value);
        failed.Exception!.Message.Should().Be("the middleware fails");
        log.Steps.Should().BeEmpty();
        store.History(id).Should().NotContain(t => t.To == JobState.Succeeded, "a failed execution is not marked succeeded");
        store.History(id)[^1].Failure!.Message.Should().Be("the middleware fails", "a middleware's exception is stored as the handler's would be");
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    public async Task MiddlewareThatNeverCallsNext_EndsTheExecutionWithoutTheHandler_AndTheJobSucceeds()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<MiddlewareA>().UseMiddleware<ShortCircuitMiddleware>());

        var id = (await node.Client.EnqueueAsync(new PipeJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        log.StepsOf(1).Should().Equal("MiddlewareA before", "short-circuit", "MiddlewareA after");
        var skipped = node.Logged("HandlerNotCalled").Should().ContainSingle().Subject;
        (skipped.EventId.Id, skipped.Level).Should().Be((2053, LogLevel.Debug));
        skipped.Message.Should().Contain(id.Value);
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    public void SameMiddlewareAddedTwice_IsRefused_AndALaterRegistrationOfTheTypeByTheApplicationWins()
    {
        var services = new ServiceCollection();
        services.AddSingleton<MiddlewareB>();

        services.AddBellhop(b => b.UseMiddleware<MiddlewareA>().UseMiddleware<MiddlewareB>());

        FluentActions.Invoking(() => services.AddBellhop(b => b.UseMiddleware<MiddlewareA>(_ => true)))
            .Should().Throw<InvalidOperationException>().WithMessage("*MiddlewareA is already added*");
        services.Should().ContainSingle(d => d.ServiceType == typeof(MiddlewareA)).Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
        services.Should().ContainSingle(d => d.ServiceType == typeof(MiddlewareB))
            .Which.Lifetime.Should().Be(ServiceLifetime.Singleton, "the application's own registration is kept");
    }

    [Fact]
    [Trait("Req", "TECH-28")]
    public void Inspection_IJobMiddlewareHasTheSpecifiedShape_AndNoAttributeRunsCode()
    {
        var invoke = typeof(IJobMiddleware).GetMethods().Should().ContainSingle().Subject;
        invoke.Name.Should().Be("InvokeAsync");
        invoke.ReturnType.Should().Be<Task>();
        invoke.GetParameters().Select(p => (p.ParameterType, p.Name)).Should().Equal(
            (typeof(JobExecutionContext), "ctx"), (typeof(JobExecutionDelegate), "next"));
        typeof(JobExecutionDelegate).IsSubclassOf(typeof(Delegate)).Should().BeTrue();
        var delegateInvoke = typeof(JobExecutionDelegate).GetMethod("Invoke")!;
        delegateInvoke.ReturnType.Should().Be<Task>();
        delegateInvoke.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(JobExecutionContext));

        var attributes = typeof(IJob).Assembly.GetExportedTypes().Where(t => t.IsSubclassOf(typeof(Attribute))).ToList();
        attributes.Should().NotBeEmpty();
        attributes.Should().AllSatisfy(attribute =>
        {
            attribute.Should().NotImplement<IJobMiddleware>();
            attribute.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .Should().BeEmpty($"{attribute.Name} is data only: it declares nothing but properties");
        });
    }
}
