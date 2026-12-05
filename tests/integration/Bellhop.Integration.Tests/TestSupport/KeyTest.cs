using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;

namespace Bellhop.Tests.TestSupport;

/// <summary>A client node over an in-memory store whose clock only the test moves, with an observer of its events.</summary>
internal sealed class KeyTest : IAsyncDisposable
{
    public const string Key = "order-42";

    /// <summary>The store's time when the test starts: the node's too, so <c>EnqueueTests.CreatingCalls</c> schedules ahead.</summary>
    public static readonly DateTimeOffset StoreStart = JobNode.Start;

    private KeyTest(InMemoryJobStore store, ManualClock clock, JobNode node, EventLog events)
    {
        Store = store;
        Clock = clock;
        Node = node;
        Events = events;
    }

    public InMemoryJobStore Store { get; }

    public ManualClock Clock { get; }

    public JobNode Node { get; }

    public EventLog Events { get; }

    /// <param name="nodeTime">The node's clock, which decides nothing about due times; the store's time when null.</param>
    public static async Task<KeyTest> StartAsync(Action<BellhopBuilder>? configure = null, DateTimeOffset? nodeTime = null)
    {
        var clock = new ManualClock(StoreStart);
        var store = new InMemoryJobStore(clock);
        var events = new EventLog();
        var node = await JobNode.StartAsync(
            store,
            clock: nodeTime ?? StoreStart,
            configure: bellhop =>
            {
                bellhop.AddObserver<RecordingObserver>(events);
                configure?.Invoke(bellhop);
            });
        return new KeyTest(store, clock, node, events);
    }

    public Task<JobId> HolderAsync(JobState state, string key = Key) => KeyHolders.CreateAsync(Store, Clock, state, key);

    public async Task<int> JobCountAsync() => (await KeyHolders.AllJobsAsync(Store)).Count;

    /// <summary>The job as stored, with how many transitions it has recorded.</summary>
    public (JobInfo Job, int Transitions) Snapshot(JobId id) => (Store.Job(id), Store.History(id).Count);

    public ValueTask DisposeAsync() => Node.DisposeAsync();
}
