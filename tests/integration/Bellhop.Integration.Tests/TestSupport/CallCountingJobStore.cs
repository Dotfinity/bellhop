using System.Collections.Concurrent;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>Passes every call to the store it wraps and counts it by member name in <paramref name="calls"/>.</summary>
/// <param name="inner">The store the calls go to.</param>
/// <param name="calls">The count of calls per member, shared by every store of a run.</param>
internal sealed class CallCountingJobStore(IJobStore inner, ConcurrentDictionary<string, int> calls) : ForwardingJobStore(inner)
{
    protected override void Called(string member) => calls.AddOrUpdate(member, 1, (_, count) => count + 1);
}
