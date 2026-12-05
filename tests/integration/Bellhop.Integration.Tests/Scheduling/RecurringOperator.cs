using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A started node with the client only, as an operator's application runs it, on an in-memory store whose clock the
/// test sets apart from the node's: a due time shows which clock decided it. No scheduler runs, so only the test and
/// the manager write the recurring jobs.
/// </summary>
internal sealed class RecurringOperator : IAsyncDisposable
{
    private RecurringOperator(ManualClock storeClock, InMemoryJobStore memory, JobNode node)
    {
        StoreClock = storeClock;
        Memory = memory;
        Node = node;
    }

    public ManualClock StoreClock { get; }

    /// <summary>The store itself, for the test's direct reads and writes, which <see cref="Store"/> does not count or hook.</summary>
    public InMemoryJobStore Memory { get; }

    public JobNode Node { get; }

    /// <summary>The store as the node sees it, whose hooks land other writes between the manager's read and its write.</summary>
    public ObservedStore Store => Node.Store;

    public IRecurringJobManager Manager => Node.Host.Services.GetRequiredService<IRecurringJobManager>();

    /// <param name="configure">More registrations for the node, such as an observer of job events.</param>
    public static async Task<RecurringOperator> StartAsync(DateTimeOffset storeNow, Action<BellhopBuilder>? configure = null)
    {
        var storeClock = new ManualClock(storeNow);
        var memory = new InMemoryJobStore(storeClock);
        return new RecurringOperator(storeClock, memory, await JobNode.StartAsync(memory, configure: configure));
    }

    /// <summary>Every stored recurring job, as the store has them now.</summary>
    public Task<IReadOnlyList<RecurringJobRecord>> StoredAsync() => ((IJobStore)Memory).GetRecurringJobsAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => Node.DisposeAsync();
}
