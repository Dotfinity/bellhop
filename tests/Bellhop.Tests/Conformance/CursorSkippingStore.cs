using Bellhop.Nodes;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose paged reads pass over the first record after the cursor, as a page that seeks one place too far does: a
/// walk by the last name of each page loses a record at every page boundary.
/// </summary>
internal sealed class CursorSkippingStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) =>
        Skip(after, await base.GetNodePageAsync(after, Math.Min(maxCount + 1, 1000), ct), maxCount);

    public override async Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) =>
        Skip(after, await base.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, Math.Min(maxCount + 1, 1000), ct), maxCount);

    public override async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
        Skip(after, await base.GetRecurringJobPageAsync(after, Math.Min(maxCount + 1, 1000), ct), maxCount);

    public override async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        Skip(after, await base.GetApiKeyPageAsync(dashboard, after, Math.Min(maxCount + 1, 1000), ct), maxCount);

    public override async Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) =>
        Skip(after, await base.GetQueuesAsync(after, Math.Min(maxCount + 1, 1000), ct), maxCount);

    private static IReadOnlyList<T> Skip<T>(string? after, IReadOnlyList<T> page, int maxCount) =>
        [.. page.Skip(after is null ? 0 : 1).Take(maxCount)];
}
