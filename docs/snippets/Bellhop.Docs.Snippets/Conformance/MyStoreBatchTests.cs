using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Batches;

namespace Bellhop.Docs.Snippets.Conformance;

#region batch-suite
public sealed class MyStoreBatchTests : BatchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await MyConformanceStore.CreateAsync(ct);
}
#endregion
