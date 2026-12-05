using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose throttle keys count as running only the store namespace's holders, as a query that filters the running
/// jobs by namespace does, though a key's Max is judged across every namespace.
/// </summary>
internal sealed class NamespaceRunningStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) =>
        [.. (await base.GetThrottleKeysAsync(after, maxCount, ct)).Select(k => new ThrottleKeyState
        {
            Key = k.Key,
            ConcurrencyKeyMax = k.ConcurrencyKeyMax,
            RateLimit = k.RateLimit,
            Running = k.Holders.Count,
            Holders = k.Holders,
            Waiting = k.Waiting,
            WaitingSince = k.WaitingSince,
        })];
}
