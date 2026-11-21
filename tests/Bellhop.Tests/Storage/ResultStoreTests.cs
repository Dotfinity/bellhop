namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's job results. The checks are every store's, see <see cref="ResultStoreChecks"/>; the store's
/// clock is a manual one, so ageing a job for retention moves its time on.
/// </summary>
public sealed class ResultStoreTests
{
    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public async Task AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWas()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWasAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-31")]
    public async Task ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceeds()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceedsAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public async Task AJobWithoutAResult_OrNoJob_ReadsAsNone()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.AJobWithoutAResult_OrNoJob_ReadsAsNoneAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public async Task ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResult()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResultAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public async Task ParametersAndContinuations_AreResolvedAsMarkJobSucceededResolvesThem()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.ParametersAndContinuations_AreResolvedAsMarkJobSucceededResolvesThemAsync(s);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task TheArguments_AreChecked()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.TheArguments_AreCheckedAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-143")]
    public async Task ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesIt()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesItAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-145")]
    public async Task DeleteAndRetention_RemoveTheResultWithItsJob()
    {
        await using var s = new MemoryContinuationStore();
        await ResultStoreChecks.DeleteAndRetention_RemoveTheResultWithItsJobAsync(s);
    }
}
