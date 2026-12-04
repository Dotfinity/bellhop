using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Jobs;

namespace Bellhop.Docs.Snippets.Conformance;

#region claim-suite
public sealed class MyStoreClaimTests : ClaimConformance
{
    // MyStore's calls are cheap, so more rounds meet rarer interleavings; a listing needs at least the defaults.
    protected override int RaceRounds => 50;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await MyConformanceStore.CreateAsync(ct);
}
#endregion
