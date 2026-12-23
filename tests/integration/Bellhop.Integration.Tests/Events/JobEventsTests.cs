using System.Collections.Concurrent;
using System.Reflection;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Events;

/// <summary>
/// IJobEvents observers hear each transition once, on the node that made it, after the store write committed, and
/// never change a job.
/// </summary>
public sealed class JobEventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task OneObserver_HearsEnqueuedStartedAndSucceeded_OnceEach_WithThatJob()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddObserver<RecordingObserver>(events));

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 3, "three events were raised");
        await SettleAsync(node);

        events.Of(id).Select(e => e.Event).Should().BeEquivalentTo("OnEnqueued", "OnStarted", "OnSucceeded");
        events.Of(id).Should().AllSatisfy(e =>
        {
            (e.Job.JobName, e.Job.Queue, e.Job.Node, e.Job.Exception).Should().Be(("PlainJob", "default", node.Id, (Exception?)null));
            e.Observer.Should().Be(nameof(RecordingObserver));
        });
        events.Of(id).Single(e => e.Event == "OnEnqueued").Job.Attempt.Should().Be(0);
        events.Of(id).Where(e => e.Event != "OnEnqueued").Should().AllSatisfy(e => e.Job.Attempt.Should().Be(1));
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2050 && e.EventId.Id <= 2052);
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task TwoObservers_EachHearEveryTransitionOnce_InRegistrationOrder()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddObserver<RecordingObserver>(events).AddObserver<SecondObserver>(events));

        var ids = new[]
        {
            (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId,
            (await node.Client.ScheduleAsync(new PlainJob("bob", 2), TimeSpan.Zero, ct: Ct)).JobId,
        };
        await node.RunUntilAsync(() => ids.All(id => events.Of(id).Count == 6), "both observers heard every transition");
        await SettleAsync(node);

        foreach (var id in ids)
        {
            foreach (var name in new[] { "OnEnqueued", "OnStarted", "OnSucceeded" })
            {
                events.Of(id).Where(e => e.Event == name).Select(e => e.Observer)
                    .Should().Equal([nameof(RecordingObserver), nameof(SecondObserver)], $"{name} reaches each observer once, in order");
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    public async Task JobEnqueuedOnAClientNode_AndRunOnAWorker_RaisesEachEventOnTheNodeThatMadeTheTransition()
    {
        var clientEvents = new EventLog();
        var workerEvents = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddObserver<RecordingObserver>(clientEvents));
        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddObserver<RecordingObserver>(workerEvents));

        var id = (await client.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await worker.RunUntilAsync(() => workerEvents.Of(id).Count == 2, "the worker raised its events");
        await SettleAsync(worker);

        clientEvents.Of(id).Select(e => (e.Event, e.Job.Node)).Should().Equal([("OnEnqueued", client.Id)]);
        workerEvents.Of(id).Select(e => (e.Event, e.Job.Node)).Should().Equal(("OnStarted", worker.Id), ("OnSucceeded", worker.Id));
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    public async Task ObserverThatReadsTheJobWhenCalled_SeesTheStateTheTransitionWrote()
    {
        var events = new EventLog();
        var claimsAnswered = 0;
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            OnClaim = _ => Interlocked.Increment(ref claimsAnswered),
        };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddObserver<StoreReadingObserver>(events));

        // Otherwise the worker's first claim can take the job before OnEnqueued reads it.
        await Eventually.Async(() => Volatile.Read(ref claimsAnswered) > 0, "the worker's first claim found nothing");
        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 3, "three events were raised");

        events.States.Should().BeEquivalentTo(new Dictionary<string, (JobState, int)>
        {
            ["OnEnqueued"] = (JobState.Enqueued, 0),
            ["OnStarted"] = (JobState.Processing, 1),
            ["OnSucceeded"] = (JobState.Succeeded, 1),
        });
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    public async Task WritesThatFail_RaiseNoEvent()
    {
        var events = new EventLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddObserver<RecordingObserver>(events));

        store.CreateFailure = new InvalidOperationException("the store is down");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).Should().ThrowAsync<InvalidOperationException>();
        store.CreateFailure = null;

        store.CompletionFailure = new InvalidOperationException("the store is down");
        var id = (await node.Client.EnqueueAsync(new PlainJob("bob", 2), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobCompletionAbandoned").Count == 1, "the success write was given up");

        events.All.Select(e => (e.Event, e.Job.JobId)).Should().Equal(("OnEnqueued", id), ("OnStarted", id));
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    public async Task SuccessWriteRefusedForAStaleLeaseToken_RaisesNoSucceededEvent()
    {
        var events = new EventLog();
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
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(gate).AddObserver<RecordingObserver>(events));
        try
        {
            var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => gate.Running == 1, "the handler started");
            (await store.Inner.EndRunAsync(id, claims.Single().LeaseToken, "another-node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            gate.Release(1);
            await node.RunUntilAsync(() => node.Logged("JobCompletionRefused").Count == 1, "the success write was refused");
            await SettleAsync(node);

            events.Of(id).Select(e => e.Event).Should().Equal("OnEnqueued", "OnStarted");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "INV-136")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "NFR-51")]
    public async Task ObserverThatThrowsFromEveryMethod_ChangesNothing_AndEachExceptionIsLoggedWithTheJobsId()
    {
        var withObserver = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var without = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var events = new EventLog();
        await using var observed = await JobNode.StartAsync(withObserver, worker: true, configure: b => b.AddObserver<ThrowingObserver>(events));
        await using var plain = await JobNode.StartAsync(without, worker: true);

        var id = (await observed.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        var plainId = (await plain.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await observed.RunUntilAsync(() => observed.Logged("JobEventObserverFailed").Count == 3, "every event's failure was logged");
        await plain.RunUntilAsync(() => without.Job(plainId).State == JobState.Succeeded, "the plain job succeeded");

        id.Should().Be(plainId, "the enqueue still returned the job's id");
        Shape(withObserver.History(id)).Should().Equal(Shape(without.History(plainId)));
        withObserver.Job(id).State.Should().Be(JobState.Succeeded);
        var failures = observed.Logged("JobEventObserverFailed");
        failures.Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level).Should().Be((2050, LogLevel.Error));
            entry.Message.Should().Contain(id.Value).And.Contain(typeof(ThrowingObserver).FullName!);
            entry.Exception.Should().BeOfType<InvalidOperationException>();
        });
        failures.Select(e => e.Message).Should().ContainSingle(m => m.Contains("OnEnqueued", StringComparison.Ordinal))
            .And.ContainSingle(m => m.Contains("OnStarted", StringComparison.Ordinal))
            .And.ContainSingle(m => m.Contains("OnSucceeded", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "INV-136")]
    [Trait("Req", "REQ-169")]
    public async Task FirstObserverThrows_TheSecondIsStillCalledForTheSameTransition()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddObserver<ThrowingObserver>(events).AddObserver<RecordingObserver>(events));

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count(e => e.Observer == nameof(RecordingObserver)) == 3, "the second observer heard everything");

        events.Of(id).Where(e => e.Observer == nameof(RecordingObserver)).Select(e => e.Event)
            .Should().BeEquivalentTo("OnEnqueued", "OnStarted", "OnSucceeded");
    }

    [Fact]
    [Trait("Req", "INV-136")]
    public async Task ObserversThatCannotBeResolved_AreLogged_AndChangeNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.Services.AddScoped<IJobEvents>(_ => throw new InvalidOperationException("cannot build")));

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobEventObserversUnresolved").Count == 3, "every event's failure was logged");

        store.Job(id).State.Should().Be(JobState.Succeeded);
        node.Logged("JobEventObserversUnresolved").Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level).Should().Be((2051, LogLevel.Error));
            entry.Message.Should().Contain(id.Value);
        });
    }

    [Fact]
    [Trait("Req", "INV-136")]
    public async Task Property_RunsWithObserversThatThrowAtRandom_HaveTheStateHistoryOfTheSameRunsWithout()
    {
        await RandomCases.ForAllAsync(6, async random =>
        {
            var jobs = Enumerable.Range(1, random.Next(1, 7)).Select(n => new PipeJob(n, Throw: random.Next(4) == 0)).ToList();
            var withObserver = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var without = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var chaos = new ChaosObserver(random.Next());
            await using var observed = await JobNode.StartAsync(
                withObserver, worker: true, configure: b => b.AddPipeJobs(new PipelineLog()).AddObserver(chaos, new EventLog()));
            await using var plain = await JobNode.StartAsync(without, worker: true, configure: b => b.AddPipeJobs(new PipelineLog()));

            var observedIds = new List<JobId>();
            var plainIds = new List<JobId>();
            foreach (var job in jobs)
            {
                observedIds.Add((await observed.Client.EnqueueAsync(job, ct: Ct)).JobId);
                plainIds.Add((await plain.Client.EnqueueAsync(job, ct: Ct)).JobId);
            }

            var failing = jobs.Count(j => j.Throw);
            await observed.RunUntilAsync(() => Done(observed, withObserver, observedIds, failing), "the observed run ended");
            await plain.RunUntilAsync(() => Done(plain, without, plainIds, failing), "the plain run ended");
            var raised = (2 * jobs.Count) + jobs.Count - failing;
            await observed.RunUntilAsync(() => chaos.Calls == raised, "every event was raised");
            await observed.RunUntilAsync(() => observed.Logged("JobEventObserverFailed").Count == chaos.Thrown, "every throw was logged");
            await SettleAsync(observed);

            for (var i = 0; i < jobs.Count; i++)
            {
                withObserver.Job(observedIds[i]).State.Should().Be(without.Job(plainIds[i]).State);
                Shape(withObserver.History(observedIds[i])).Should().Equal(Shape(without.History(plainIds[i])), $"job {i + 1}'s history");
            }

            chaos.Calls.Should().Be(raised, "each transition is raised once");
            observed.Logged("JobEventObserverFailed").Should().HaveCount(chaos.Thrown, "every throw is logged");
        });

        static bool Done(JobNode node, InMemoryJobStore store, List<JobId> ids, int failing) =>
            node.Logged("JobExecutionFailed").Count == failing
            && ids.Count(id => store.Job(id).State == JobState.Succeeded) == ids.Count - failing;
    }

    [Fact]
    [Trait("Req", "TECH-27")]
    public async Task WithNoObserverRegistered_TransitionsBehaveAsBefore()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        Shape(store.History(id)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
            (JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded));
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2050 && e.EventId.Id <= 2052);
    }

    [Fact]
    [Trait("Req", "TECH-27")]
    public void Inspection_IJobEventsDefinesTheSevenEvents_EachReturningATask()
    {
        typeof(IJobEvents).IsPublic.Should().BeTrue();
        typeof(IJobEvents).Assembly.Should().BeSameAs(typeof(IJob).Assembly, "it is in the core package");
        var methods = typeof(IJobEvents).GetMethods(BindingFlags.Public | BindingFlags.Instance);

        methods.Select(m => m.Name).Should().BeEquivalentTo(
            "OnEnqueued", "OnStarted", "OnSucceeded", "OnFailed", "OnDeadLettered", "OnCancelled", "OnRecurringMissed");
        methods.Should().AllSatisfy(m =>
        {
            m.ReturnType.Should().Be<Task>();
            m.GetParameters()[^1].ParameterType.Should().Be<CancellationToken>();
        });
        methods.Where(m => m.Name != "OnRecurringMissed").Should().AllSatisfy(m => m.GetParameters()[0].ParameterType.Should().Be<JobEvent>());
    }

    private static (JobState? From, JobState To, JobTransitionReason Reason)[] Shape(IReadOnlyList<JobTransition> history) =>
        [.. history.Select(t => (t.From, t.To, t.Reason))];

    // Gives an event raised after the last awaited condition time to arrive, before the test checks that none came.
    private static async Task SettleAsync(JobNode node)
    {
        for (var i = 0; i < 20; i++)
        {
            node.Clock.Advance(node.PollInterval);
            await Task.Delay(5, Ct);
        }
    }
}

/// <summary>What the observers of one host heard, in order.</summary>
public sealed class EventLog
{
    public ConcurrentQueue<(string Event, JobEvent Job, string Observer)> All { get; } = new();

    /// <summary>The state and attempt each event's observer read from the store, by event.</summary>
    public ConcurrentDictionary<string, (JobState State, int Attempt)> States { get; } = new();

    public IReadOnlyList<(string Event, JobEvent Job, string Observer)> Of(JobId id) => [.. All.Where(e => e.Job.JobId == id)];

    public Task Record(string name, JobEvent jobEvent, object observer)
    {
        All.Enqueue((name, jobEvent, observer.GetType().Name));
        return Task.CompletedTask;
    }
}

public class RecordingObserver(EventLog log) : IJobEvents
{
    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnEnqueued), jobEvent, this);

    public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnStarted), jobEvent, this);

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnSucceeded), jobEvent, this);

    public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnCancelled), jobEvent, this);
}

public sealed class SecondObserver(EventLog log) : RecordingObserver(log);

/// <summary>Reads the job through the client when it hears of it, as an application's observer would.</summary>
public sealed class StoreReadingObserver(EventLog log, IJobClient client) : IJobEvents
{
    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnEnqueued), jobEvent, ct);

    public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnStarted), jobEvent, ct);

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnSucceeded), jobEvent, ct);

    private async Task ReadAsync(string name, JobEvent jobEvent, CancellationToken ct)
    {
        var job = await client.GetAsync(jobEvent.JobId, ct);
        log.States[name] = (job!.State, job.Attempt);
        await log.Record(name, jobEvent, this);
    }
}

public sealed class ThrowingObserver : IJobEvents
{
    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => throw new InvalidOperationException("OnEnqueued fails");

    public async Task OnStarted(JobEvent jobEvent, CancellationToken ct)
    {
        await Task.Yield();
        throw new InvalidOperationException("OnStarted fails");
    }

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => Task.FromException(new InvalidOperationException("OnSucceeded fails"));

    public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => throw new InvalidOperationException("OnFailed fails");

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => throw new InvalidOperationException("OnDeadLettered fails");

    public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => throw new InvalidOperationException("OnCancelled fails");

    public Task OnRecurringMissed(RecurringMissedEvent missed, CancellationToken ct) => throw new InvalidOperationException("OnRecurringMissed fails");
}

/// <summary>Throws at random, in each of the ways an observer can fail, and counts its throws.</summary>
public sealed class ChaosObserver(int seed) : IJobEvents
{
    private readonly Random _random = new(seed);
    private int _thrown;
    private int _calls;

    public int Thrown => Volatile.Read(ref _thrown);

    public int Calls => Volatile.Read(ref _calls);

    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => Maybe();

    public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => Maybe();

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => Maybe();

    private Task Maybe()
    {
        Interlocked.Increment(ref _calls);
        int roll;
        lock (_random)
        {
            roll = _random.Next(4);
        }

        if (roll == 0)
        {
            return Task.CompletedTask;
        }

        Interlocked.Increment(ref _thrown);
        return roll switch
        {
            1 => throw new InvalidOperationException("thrown at once"),
            2 => Task.FromException(new InvalidOperationException("faulted")),
            _ => null!,
        };
    }
}

internal static class EventTesting
{
    /// <summary>Registers an observer type, and the host's event log, which every observer on it records to.</summary>
    public static BellhopBuilder AddObserver<TObserver>(this BellhopBuilder bellhop, EventLog log)
        where TObserver : class, IJobEvents
    {
        bellhop.Services.TryAddSingletonLog(log);
        bellhop.Services.AddScoped<IJobEvents, TObserver>();
        return bellhop;
    }

    /// <summary>Registers an observer instance.</summary>
    public static BellhopBuilder AddObserver(this BellhopBuilder bellhop, IJobEvents observer, EventLog log)
    {
        bellhop.Services.TryAddSingletonLog(log);
        bellhop.Services.AddSingleton(observer);
        return bellhop;
    }

    private static void TryAddSingletonLog(this IServiceCollection services, EventLog log)
    {
        if (!services.Any(d => d.ServiceType == typeof(EventLog)))
        {
            services.AddSingleton(log);
        }
    }
}
