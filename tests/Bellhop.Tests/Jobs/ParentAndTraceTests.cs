using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Jobs;

/// <summary>A job a handler enqueues or schedules is the running job's child and carries its trace context.</summary>
public sealed class ParentAndTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string _traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    [Fact]
    [Trait("Req", "REQ-154")]
    [Trait("Req", "TECH-16")]
    public async Task JobEnqueuedByAHandler_HasTheRunningJobAsParent_AndCarriesItsTraceContext()
    {
        var spawned = new SpawnLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parent = (await store.CreateJobAsync(
            new NewJob("SpawnJob", Payload(new SpawnJob(1, [SpawnHow.Enqueue])), "default", traceParent: _traceParent, traceState: "vendor=a"), "test", Ct)).JobId;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSpawnJobs(spawned));

        await node.RunUntilAsync(() => spawned.Children.Count == 1 && store.Job(spawned.Children.Single().Id).State == JobState.Succeeded, "the child ran");

        var child = store.Job(spawned.Children.Single().Id);
        child.ParentId.Should().Be(parent);
        (child.TraceParent, child.TraceState).Should().Be((_traceParent, "vendor=a"));

        var parentContext = spawned.Contexts[1];
        ActivityContext.TryParse(_traceParent, "vendor=a", isRemote: true, out var stored).Should().BeTrue();
        parentContext.TraceContext.Should().Be(stored);
        parentContext.ParentId.Should().BeNull("the parent was created outside any execution");
        var childContext = spawned.ChildContexts.Single();
        childContext.ParentId.Should().Be(parent, "the child's JobContext shows its parent");
        childContext.TraceContext.Should().Be(parentContext.TraceContext, "the child carries the context the parent's JobContext exposes");
    }

    [Theory]
    [Trait("Req", "REQ-154")]
    [InlineData(SpawnHow.ScheduleAt)]
    [InlineData(SpawnHow.ScheduleAfter)]
    public async Task JobScheduledByAHandler_WithATimeOrADelay_HasTheRunningJobAsParent_AndCarriesItsTraceContext(SpawnHow how)
    {
        var spawned = new SpawnLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parent = (await store.CreateJobAsync(
            new NewJob("SpawnJob", Payload(new SpawnJob(1, [how])), "default", traceParent: _traceParent), "test", Ct)).JobId;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSpawnJobs(spawned));

        await node.RunUntilAsync(() => spawned.Children.Count == 1, "the handler scheduled its child");

        var child = store.Job(spawned.Children.Single().Id);
        child.State.Should().Be(JobState.Scheduled);
        (child.ParentId, child.TraceParent, child.TraceState).Should().Be((parent, _traceParent, (string?)null));
    }

    [Fact]
    [Trait("Req", "REQ-154")]
    public async Task JobEnqueuedOutsideAnyHandler_HasNoParent_EvenWhileAHandlerRunsOnTheSameNode()
    {
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var running = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "a handler is running");

            var outside = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

            (store.Job(outside).ParentId, store.Job(outside).TraceParent).Should().Be(((JobId?)null, (string?)null));
            store.Job(running).ParentId.Should().BeNull();
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-154")]
    public async Task ManyHandlersAtOnce_EnqueuingAlsoFromCodeTheyAwait_GiveEveryChildItsOwnParentAndTrace()
    {
        const int parents = 24;
        var spawned = new SpawnLog { Barrier = parents };
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parentIds = new Dictionary<int, JobId>();
        var traces = new Dictionary<int, string>();
        var hows = Enum.GetValues<SpawnHow>();
        for (var number = 1; number <= parents; number++)
        {
            traces[number] = $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-0{number % 2}";
            parentIds[number] = (await store.CreateJobAsync(
                new NewJob("SpawnJob", Payload(new SpawnJob(number, [.. hows, .. hows])), "default", traceParent: traces[number]), "test", Ct)).JobId;
        }

        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddSpawnJobs(spawned).AddWorker(o => o.Concurrency = parents + 8));

        await node.RunUntilAsync(
            () => spawned.Children.Count == parents * hows.Length * 2, "every handler created its children", TimeSpan.FromMilliseconds(100));

        foreach (var (by, id) in spawned.Children)
        {
            var child = store.Job(id);
            child.ParentId.Should().Be(parentIds[by], $"child {id} was created by the handler of job {by}");
            child.TraceParent.Should().Be(traces[by]);
        }
    }

    [Fact]
    [Trait("Req", "REQ-154")]
    public async Task Store_KeepsTheParentAndTraceContextItIsGiven()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parent = new JobId("parent-1");

        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent, traceParent: _traceParent, traceState: "a=1,b=2"), "n", Ct)).JobId;
        var plain = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "n", Ct)).JobId;

        (store.Job(id).ParentId, store.Job(id).TraceParent, store.Job(id).TraceState).Should().Be((parent, _traceParent, "a=1,b=2"));
        (store.Job(plain).ParentId, store.Job(plain).TraceParent, store.Job(plain).TraceState).Should().Be(((JobId?)null, (string?)null, (string?)null));
    }

    [Theory]
    [Trait("Req", "REQ-154")]
    [InlineData("not-a-traceparent", null)]
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01", null)]
    [InlineData("00\u00000af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", null)]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c\nb7ad6b7169203331-01", null)]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331X01", null)]
    [InlineData(_traceParent, "line\nbreak")]
    [InlineData(null, "vendor=a")]
    public void NewJob_RefusesATraceContextThatIsNotW3C(string? traceParent, string? traceState)
    {
        FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", traceParent: traceParent, traceState: traceState))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", traceParent: _traceParent, traceState: new string('a', NewJob.MaxTraceStateLength + 1)))
            .Should().Throw<ArgumentException>();
    }

    [Theory]
    [Trait("Req", "REQ-154")]
    [InlineData("garbage")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331X01")]
    public async Task TraceContextStoredInvalidByAnotherWriter_IsLogged_AndTheJobRunsWithout(string corrupt)
    {
        var spawned = new SpawnLog();
        var inner = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var store = new ObservedStore(inner) { CorruptTraceParent = corrupt };
        var parent = (await inner.CreateJobAsync(new NewJob("SpawnJob", Payload(new SpawnJob(1, [SpawnHow.Enqueue])), "default", traceParent: _traceParent), "t", Ct)).JobId;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSpawnJobs(spawned));

        await node.RunUntilAsync(() => spawned.Children.Count == 1, "the handler ran");

        spawned.Contexts[1].TraceContext.Should().Be(default(ActivityContext));
        inner.Job(spawned.Children.Single().Id).TraceParent.Should().BeNull();
        // The child may be claimed too, through the same corrupting store, so only the parent's entry is counted.
        node.Logged("StoredTraceContextInvalid").Where(e => e.Message.Contains(parent.Value, StringComparison.Ordinal))
            .Should().ContainSingle("the parent's stored trace context is invalid");
    }

    [Fact]
    [Trait("Req", "REQ-154")]
    [Trait("Req", "REQ-169")]
    public async Task JobAnObserverEnqueuesWhenAHandlersChildIsEnqueued_HasNoParent_AndTheHandlerKeepsItsContext()
    {
        var spawned = new SpawnLog();
        var audits = new AuditLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parent = (await store.CreateJobAsync(
            new NewJob("SpawnJob", Payload(new SpawnJob(1, [SpawnHow.Enqueue, SpawnHow.Enqueue])), "default", traceParent: _traceParent), "test", Ct)).JobId;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.AddSpawnJobs(spawned).AddJob<PlainJob, PlainJobHandler>();
            b.Services.AddSingleton(audits).AddScoped<IJobEvents, AuditingObserver>();
        });

        await node.RunUntilAsync(() => audits.Created.Count == 2, "the observer enqueued an audit job for each child");

        audits.Seen.Should().Equal([null, null], "OnEnqueued runs outside the execution, though a handler made the call");
        audits.Created.Should().AllSatisfy(id =>
            (store.Job(id).ParentId, store.Job(id).TraceParent).Should().Be(((JobId?)null, (string?)null)));
        spawned.Children.Should().HaveCount(2).And.AllSatisfy(child =>
            (store.Job(child.Id).ParentId, store.Job(child.Id).TraceParent).Should().Be((parent, _traceParent), "the handler's flow keeps its context"));
    }

    private static string Payload(SpawnJob job) => JsonSerializer.Serialize(job);
}

/// <summary>What <see cref="AuditingObserver"/> saw and created.</summary>
public sealed class AuditLog
{
    public ConcurrentQueue<JobContext?> Seen { get; } = new();

    public ConcurrentQueue<JobId> Created { get; } = new();
}

/// <summary>Enqueues an audit job when a child job is enqueued, as an application's observer might.</summary>
public sealed class AuditingObserver(AuditLog log, IJobClient client, IJobContextAccessor accessor) : IJobEvents
{
    public async Task OnEnqueued(JobEvent jobEvent, CancellationToken ct)
    {
        if (jobEvent.JobName != "ChildJob")
        {
            return;
        }

        log.Seen.Enqueue(accessor.JobContext);
        log.Created.Enqueue((await client.EnqueueAsync(new PlainJob("audit", 1), ct: ct)).JobId);
    }
}

public enum SpawnHow
{
    Enqueue,
    EnqueueAfterYield,
    EnqueueFromTaskRun,
    ScheduleAt,
    ScheduleAfter,
}

/// <summary>A job whose handler creates one child per entry of <paramref name="How"/>, each in its own way.</summary>
public sealed record SpawnJob(int Number, SpawnHow[] How) : IJob;

/// <summary>A child, which says which handler created it.</summary>
public sealed record ChildJob(int By) : IJob;

public sealed class SpawnLog
{
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _entered;

    /// <summary>How many handlers wait until all of them run before they create their children; none when 0.</summary>
    public int Barrier { get; init; }

    public ConcurrentQueue<(int By, JobId Id)> Children { get; } = new();

    public ConcurrentDictionary<int, JobContext> Contexts { get; } = new();

    public ConcurrentQueue<JobContext> ChildContexts { get; } = new();

    public async Task EnterAsync()
    {
        var entered = Interlocked.Increment(ref _entered);
        if (Barrier == 0)
        {
            return;
        }

        if (entered >= Barrier)
        {
            _all.TrySetResult();
        }

        await _all.Task;
    }
}

public sealed class SpawnJobHandler(SpawnLog log, IJobClient client) : IJobHandler<SpawnJob>
{
    public async Task HandleAsync(SpawnJob job, JobContext ctx, CancellationToken ct)
    {
        log.Contexts[job.Number] = ctx;
        await log.EnterAsync();
        var child = new ChildJob(job.Number);
        foreach (var how in job.How)
        {
            var created = how switch
            {
                SpawnHow.Enqueue => await client.EnqueueAsync(child, ct: ct),
                SpawnHow.EnqueueAfterYield => await EnqueueAfterYieldAsync(child, ct),
                SpawnHow.EnqueueFromTaskRun => await Task.Run(() => client.EnqueueAsync(child, ct: ct), ct),
                SpawnHow.ScheduleAt => await client.ScheduleAsync(child, JobNode.Start.AddDays(1), ct: ct),
                _ => await client.ScheduleAsync(child, TimeSpan.FromDays(1), ct: ct),
            };
            log.Children.Enqueue((job.Number, created.JobId));
        }
    }

    private async Task<EnqueueResult> EnqueueAfterYieldAsync(ChildJob child, CancellationToken ct)
    {
        await Task.Yield();
        await Task.Delay(1, ct);
        return await client.EnqueueAsync(child, ct: ct);
    }
}

public sealed class ChildJobHandler(SpawnLog log) : IJobHandler<ChildJob>
{
    public Task HandleAsync(ChildJob job, JobContext ctx, CancellationToken ct)
    {
        log.ChildContexts.Enqueue(ctx);
        return Task.CompletedTask;
    }
}

internal static class SpawnTesting
{
    public static BellhopBuilder AddSpawnJobs(this BellhopBuilder bellhop, SpawnLog log)
    {
        bellhop.Services.AddSingleton(log);
        return bellhop.AddJob<SpawnJob, SpawnJobHandler>().AddJob<ChildJob, ChildJobHandler>();
    }
}
