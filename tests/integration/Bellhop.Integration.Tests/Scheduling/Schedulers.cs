using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Worker nodes that run the scheduler over one in-memory store whose clock the test sets apart from the nodes' own:
/// they trigger, promote and reconcile, but claim no job, so an occurrence's job stays as the store left it unless the
/// test moves it. Every node raises its recurring-missed events into <see cref="Missed"/>.
/// </summary>
internal sealed class Schedulers : IAsyncDisposable
{
    private Schedulers(ManualClock storeClock, InMemoryJobStore memory, IReadOnlyList<JobNode> nodes, MissedEvents missed)
    {
        StoreClock = storeClock;
        Memory = memory;
        Nodes = nodes;
        Missed = missed;
    }

    public ManualClock StoreClock { get; }

    public InMemoryJobStore Memory { get; }

    public IJobStore Store => Memory;

    public IReadOnlyList<JobNode> Nodes { get; }

    public JobNode Node => Nodes[0];

    /// <summary>The recurring-missed events every node raised, in the order they were raised.</summary>
    public MissedEvents Missed { get; }

    /// <summary>The recurring-missed events of the job every node raised, in the order they were raised.</summary>
    public IReadOnlyList<RecurringMissedEvent> MissedOf(string name) => [.. Missed.All.Where(e => e.RecurringJobName == name)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="configure">More registrations for every node.</param>
    /// <param name="configuration">Configuration for every node, such as Bellhop:MisfireThreshold.</param>
    public static async Task<Schedulers> StartAsync(
        DateTimeOffset storeNow, int nodes = 1, Action<BellhopBuilder>? configure = null, IDictionary<string, string?>? configuration = null)
    {
        var storeClock = new ManualClock(storeNow);
        var memory = new InMemoryJobStore(storeClock);
        var missed = new MissedEvents();
        var started = new List<JobNode>();
        for (var i = 0; i < nodes; i++)
        {
            started.Add(await JobNode.StartAsync(
                memory,
                worker: true,
                claims: false,
                configuration: configuration,
                configure: b =>
                {
                    RecordMisses(b, missed);
                    configure?.Invoke(b);
                }));
        }

        // A worker runs a trigger pass as it starts, on the thread pool: one that read the due jobs late would see a
        // store clock the test has already moved, and trigger on schedule an instant the test means to be untouched.
        // Every later pass waits for the test to move the node's clock.
        await Eventually.Async(() => started.All(n => n.Store.DueReads >= 1), "every node's start-up trigger pass read the due jobs");
        return new Schedulers(storeClock, memory, started, missed);
    }

    /// <summary>Registers an observer on the node that records its recurring-missed events in <paramref name="missed"/>.</summary>
    public static void RecordMisses(BellhopBuilder bellhop, MissedEvents missed)
    {
        bellhop.Services.AddSingleton(missed);
        bellhop.Services.AddSingleton<IJobEvents, MissedObserver>();
    }

    /// <summary>Stores an Active runtime recurring job of PlainJob, as an operator's add would, next due at <paramref name="nextRunAt"/>.</summary>
    public Task<RecurringJobRecord> AddAsync(
        string name,
        string schedule,
        DateTimeOffset nextRunAt,
        MisfirePolicy misfire = MisfirePolicy.RunOnce,
        OverlapPolicy overlap = OverlapPolicy.Skip,
        int maxRunAll = 1,
        int maxQueued = 1) =>
        Store.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = name,
            Origin = RecurringJobOrigin.Runtime,
            State = RecurringJobState.Active,
            JobName = "PlainJob",
            Schedule = schedule,
            MisfirePolicy = misfire,
            MaxRunAllOccurrences = maxRunAll,
            OverlapPolicy = overlap,
            MaxQueuedOccurrences = maxQueued,
            NextRunAt = nextRunAt,
        });

    /// <summary>Runs a whole trigger pass on every node that began after this call did.</summary>
    public Task RunTriggersAsync() => JobNode.RunTriggersAsync(Nodes);

    /// <summary>Sets the store's clock, then runs a whole trigger pass on every node.</summary>
    public Task PollAtAsync(DateTimeOffset storeNow)
    {
        StoreClock.Now = storeNow;
        return RunTriggersAsync();
    }

    public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => Store.AllOccurrencesAsync(name, Ct);

    /// <summary>The recorded misses of the job, oldest first; the nodes' code declares recurring jobs of its own.</summary>
    public async Task<IReadOnlyList<RecurringMiss>> MissesAsync(string name) =>
        [.. (await Store.GetRecurringMissesAsync(0, 1000, Ct)).Where(m => m.RecurringJobName == name)];

    public Task<RecurringJobRecord?> RecurringAsync(string name) => Store.RecurringAsync(name);

    /// <summary>What every node logged under the event name about the job, node by node.</summary>
    public IReadOnlyList<LogEntry> Logged(string eventName, string name) =>
        [.. Nodes.SelectMany(n => n.Logged(eventName)).Where(e => Equals(e.Value("RecurringJobName"), name))];

    public async ValueTask DisposeAsync()
    {
        foreach (var node in Nodes)
        {
            await node.DisposeAsync();
        }
    }

    /// <summary>The recurring-missed events raised, each with the node it was raised on.</summary>
    public sealed class MissedEvents
    {
        private readonly ConcurrentQueue<RecurringMissedEvent> _events = new();

        public IReadOnlyList<RecurringMissedEvent> All => [.. _events];

        public void Add(RecurringMissedEvent missed) => _events.Enqueue(missed);
    }

    private sealed class MissedObserver(MissedEvents missed) : IJobEvents
    {
        public Task OnRecurringMissed(RecurringMissedEvent recurringMissed, CancellationToken ct)
        {
            missed.Add(recurringMissed);
            return Task.CompletedTask;
        }
    }
}
