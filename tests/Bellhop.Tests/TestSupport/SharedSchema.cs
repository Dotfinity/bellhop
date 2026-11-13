using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The schema of one database that several nodes' stores share, with the store's migration lock. MigrateAsync keeps
/// the contract a real store keeps: it waits for the lock, reads the stored version again under it, applies only the
/// missing migrations, one version each, and releases the lock before it returns or throws.
/// </summary>
/// <remarks>
/// It also checks what the core must guarantee around the lock: a node that holds it is Starting from the moment it
/// takes it until it has released it (<see cref="StateOf"/>). Every breach is recorded in <see cref="Violations"/>.
/// </remarks>
internal sealed class SharedSchema(int storedVersion, int expectedVersion) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentQueue<(int Version, IJobStore By)> _applied = new();
    private int _stored = storedVersion;
    private int _waiting;
    private IJobStore? _holder;

    public int ExpectedVersion { get; } = expectedVersion;

    public int StoredVersion => Volatile.Read(ref _stored);

    /// <summary>The calls waiting for the lock now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>The store whose MigrateAsync holds the lock now; null when it is free.</summary>
    public IJobStore? Holder => Volatile.Read(ref _holder);

    /// <summary>Every migration applied, in order, with the store whose call applied it.</summary>
    public IReadOnlyList<(int Version, IJobStore By)> Applied => [.. _applied];

    /// <summary>Breaches of the lock's rules, in the words of the rule broken.</summary>
    public ConcurrentQueue<string> Violations { get; } = new();

    /// <summary>The state of the node that uses a store, so the lock can check that its holder is Starting.</summary>
    public Func<IJobStore, NodeState>? StateOf { get; set; }

    /// <summary>
    /// Awaited under the lock before each version is applied, with the calling store, the version and the call's
    /// token; it may hold the migration or throw to fail it.
    /// </summary>
    public Func<IJobStore, int, CancellationToken, Task>? BeforeApply { get; set; }

    public StoreSchema Read() => new(StoredVersion, ExpectedVersion);

    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(IJobStore caller, CancellationToken ct)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _lock.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        try
        {
            Volatile.Write(ref _holder, caller);
            CheckStarting(caller, "took the migration lock");
            var applied = new List<SchemaMigration>();
            while (StoredVersion < ExpectedVersion)
            {
                var next = StoredVersion + 1;
                if (BeforeApply is { } hook)
                {
                    await hook(caller, next, ct);
                }

                if (Holder != caller)
                {
                    Violations.Enqueue($"version {next} was applied by a call that does not hold the migration lock");
                }

                CheckStarting(caller, $"applied version {next}");
                Volatile.Write(ref _stored, next);
                _applied.Enqueue((next, caller));
                applied.Add(new SchemaMigration(next, $"step {next}"));
            }

            return applied;
        }
        finally
        {
            CheckStarting(caller, "released the migration lock");
            Volatile.Write(ref _holder, null);
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();

    private void CheckStarting(IJobStore caller, string what)
    {
        if (StateOf?.Invoke(caller) is { } state && state != NodeState.Starting)
        {
            Violations.Enqueue($"a node that was {state}, not Starting, {what}");
        }
    }
}
