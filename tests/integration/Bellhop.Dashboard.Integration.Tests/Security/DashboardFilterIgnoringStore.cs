using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Breaks one store rule on purpose: a page of API keys holds the keys of every dashboard, not only of the one asked
/// for, as a third party's store that ignored the dashboard would. Every other call reaches the wrapped store.
/// </summary>
internal sealed class DashboardFilterIgnoringStore(IJobStore inner, params string[] dashboards) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        [.. (await Inner.AllApiKeysAsync(ct, dashboards))
            .Where(k => after is null || string.CompareOrdinal(k.Name, after) > 0)
            .Take(maxCount)];
}
