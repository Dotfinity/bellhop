using System.Collections.Concurrent;
using Medallion.Threading;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// An in-process stand-in for a DistributedLock provider: a lock is held until its handle is disposed. Acquiring a lock
/// that is held fails at once as a real provider does once its timeout has passed: <c>TryAcquire</c> returns null and
/// <c>Acquire</c> throws <see cref="TimeoutException"/>. It never waits, so a fake clock needs no part in it; an
/// acquire with no timeout on a held lock would wait forever, and throws instead.
/// </summary>
internal sealed class FakeDistributedLockProvider : IDistributedLockProvider
{
    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Name, TimeSpan? Timeout)> _requests = new();

    /// <summary>Every acquire, in order, with the timeout it was given.</summary>
    public IReadOnlyList<(string Name, TimeSpan? Timeout)> Requests => [.. _requests];

    public bool IsHeld(string name) => _held.ContainsKey(name);

    /// <summary>Takes the lock as another process would, until the returned handle is disposed.</summary>
    public IDisposable HoldElsewhere(string name) => CreateLock(name).Acquire(TimeSpan.Zero);

    public IDistributedLock CreateLock(string name) => new FakeLock(this, name);

    private IDistributedSynchronizationHandle? TryTake(string name, TimeSpan? timeout, bool throwWhenHeld)
    {
        _requests.Enqueue((name, timeout));
        if (_held.TryAdd(name, 0))
        {
            return new Handle(this, name);
        }

        if (!throwWhenHeld)
        {
            return null;
        }

        throw timeout is null || timeout == Timeout.InfiniteTimeSpan
            ? new InvalidOperationException($"The lock \"{name}\" is held and the acquire has no timeout, so it would wait forever.")
            : new TimeoutException($"Timeout exceeded when trying to acquire the lock \"{name}\".");
    }

    private sealed class FakeLock(FakeDistributedLockProvider provider, string name) : IDistributedLock
    {
        public string Name => name;

        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return provider.TryTake(name, timeout, throwWhenHeld: false);
        }

        public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return provider.TryTake(name, timeout, throwWhenHeld: true)!;
        }

        public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(TryAcquire(timeout, cancellationToken));

        public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Acquire(timeout, cancellationToken));
    }

    private sealed class Handle(FakeDistributedLockProvider provider, string name) : IDistributedSynchronizationHandle
    {
        private int _released;

        public CancellationToken HandleLostToken => CancellationToken.None;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                provider._held.TryRemove(name, out _);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
