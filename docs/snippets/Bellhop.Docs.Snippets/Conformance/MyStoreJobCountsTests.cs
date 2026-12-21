using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Jobs;
using Xunit;

namespace Bellhop.Docs.Snippets.Conformance;

#region override-test
public sealed class MyStoreJobCountsTests : JobCountsConformance
{
    // MyStore's timestamps begin in 2000, so its history cannot be made fifty years old, as the suite's test makes it.
    // Twenty years still lie far outside every window the dashboard asks for.
    public override async Task AWindowLongerThanTheWholeHistory_CountsAllOfIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = await CreateStoreAsync(ct);
        var id = (await store.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", ct)).JobId;
        var claimed = (await store.Store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromMinutes(1), ct)).Claimed!;
        await store.Store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, null, ct);
        await store.PassTimeAsync(TimeSpan.FromDays(20 * 365), ct);

        var counts = await store.Store.GetJobCountsAsync(TimeSpan.MaxValue, ct);

        Assert.Equal(1, counts.Succeeded);
    }

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await MyConformanceStore.CreateAsync(ct);
}
#endregion
