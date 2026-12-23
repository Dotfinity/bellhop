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
        var succeeded = await ClaimedAsync(store.Store, ct);
        await store.Store.EndRunAsync(succeeded.Job.Id, succeeded.LeaseToken, "node-a", RunOutcome.Succeeded(), ct);
        var failed = await ClaimedAsync(store.Store, ct);
        var failure = new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()");
        var outcome = RunOutcome.Failed(failure, retryDelay: null, JobTransitionReason.AttemptsExhausted);
        await store.Store.EndRunAsync(failed.Job.Id, failed.LeaseToken, "node-a", outcome, ct);
        await store.PassTimeAsync(TimeSpan.FromDays(20 * 365), ct);

        var counts = await store.Store.GetJobCountsAsync(TimeSpan.MaxValue, ct);

        Assert.Equal((1L, 1L, TimeSpan.MaxValue), (counts.Succeeded, counts.FailedAttempts, counts.Window));
    }

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await MyConformanceStore.CreateAsync(ct);

    private static async Task<ClaimedJob> ClaimedAsync(IJobStore store, CancellationToken ct)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), null, "client", ct)).JobId;
        return (await store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromMinutes(1), ct)).Claimed!;
    }
}
#endregion
