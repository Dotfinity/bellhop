using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A worker node of a reset test as one store of the scope with a log of its own, so the test can tell which node
/// reported what; its claims name it. The store is disposed with the scope.
/// </summary>
internal sealed class ResetNode : IDisposable
{
    private readonly ILoggerFactory _factory;

    /// <param name="scope">The test's scope, which creates and disposes the store.</param>
    /// <param name="name">The node's id, as its claims give it.</param>
    /// <param name="leaseDuration">The node's LeaseDuration, which a reconciliation waits for.</param>
    /// <param name="namespaceName">The store's namespace.</param>
    public ResetNode(RedisTestScope scope, string name, TimeSpan leaseDuration, string namespaceName = StoreNamespace.Default)
    {
        Name = name;
        _factory = LoggerFactory.Create(b => b.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Store = scope.CreateStore(namespaceName, loggerFactory: _factory, bellhop: new BellhopOptions { LeaseDuration = leaseDuration });
        Store.WorkerStarting();
    }

    public string Name { get; }

    public RedisJobStore Store { get; }

    public CapturingLoggerProvider Logs { get; } = new();

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    /// <summary>A claim from the queues, of the fixture job, under a lease of <paramref name="lease"/>.</summary>
    public Task<ClaimedJob?> ClaimAsync(TimeSpan lease, params string[] queues) =>
        Store.ClaimJobAsync(new JobClaim(Name, queues, ["PlainJob"], lease), TestContext.Current.CancellationToken);

    /// <summary>A claim from a queue no job is in: it reads the marker and claims nothing.</summary>
    public Task<ClaimedJob?> IdleClaimAsync() => ClaimAsync(TimeSpan.FromMinutes(5), "idle");

    /// <summary>Re-seeds at once, as a node's reconcile pass does once it stored its code-defined recurring jobs.</summary>
    public void Reseed() => Store.Reseeded(Store.ReseedPassStarting());

    public void Dispose()
    {
        _factory.Dispose();
        Logs.Dispose();
    }
}
