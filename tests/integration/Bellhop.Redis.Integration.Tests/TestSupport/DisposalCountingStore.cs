using Bellhop.Storage;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A store that passes every call to another and counts how often it is disposed, for who owns it.</summary>
internal sealed class DisposalCountingStore(IJobStore inner) : ForwardingJobStore(inner), IDisposable
{
    private int _disposals;

    public int Disposals => Volatile.Read(ref _disposals);

    public void Dispose() => Interlocked.Increment(ref _disposals);
}
