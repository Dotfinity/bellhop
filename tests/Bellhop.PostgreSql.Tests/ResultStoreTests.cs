namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's job results, kept on the job's row. The checks are every store's, see
/// <see cref="ResultStoreChecks"/>; ageing a job for retention moves its stored times back.
/// </summary>
public sealed class ResultStoreTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public async Task AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWas()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWasAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-31")]
    public async Task ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceeds()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceedsAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public async Task AJobWithoutAResult_OrNoJob_ReadsAsNone()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.AJobWithoutAResult_OrNoJob_ReadsAsNoneAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public async Task ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResult()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResultAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public async Task ParametersAndContinuations_AreResolvedAsMarkJobSucceededResolvesThem()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.ParametersAndContinuations_AreResolvedAsMarkJobSucceededResolvesThemAsync(s);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task TheArguments_AreChecked()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.TheArguments_AreCheckedAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-143")]
    public async Task ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesIt()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesItAsync(s);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-145")]
    public async Task DeleteAndRetention_RemoveTheResultWithItsJob()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await ResultStoreChecks.DeleteAndRetention_RemoveTheResultWithItsJobAsync(s);
    }
}
