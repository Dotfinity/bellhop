using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Job results, for a store that reports <see cref="StoreCapabilities.ResultStorage"/>: stored by the success write, read
/// back as written, and removed with the job.
/// </summary>
public abstract class ResultConformance : StoreConformance
{
    /// <summary>A result is stored by the success write, and read back as it was.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public Task AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWas() =>
        ContinuationCheckAsync(ResultStoreChecks.AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWasAsync, StoreCapabilities.ResultStorage);

    /// <summary>A dropped mark is stored with its size, and the job still succeeds.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-31")]
    public Task ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceeds() =>
        ContinuationCheckAsync(ResultStoreChecks.ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceedsAsync, StoreCapabilities.ResultStorage);

    /// <summary>A job without a result, or no job, reads as none.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    public Task AJobWithoutAResult_OrNoJob_ReadsAsNone() =>
        ContinuationCheckAsync(ResultStoreChecks.AJobWithoutAResult_OrNoJob_ReadsAsNoneAsync, StoreCapabilities.ResultStorage);

    /// <summary>A success write the lease does not cover changes nothing, and stores no result.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public Task ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResult() =>
        ContinuationCheckAsync(ResultStoreChecks.ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResultAsync, StoreCapabilities.ResultStorage);

    /// <summary>A success with a result stores parameters and resolves continuations as one without does.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "TECH-31")]
    public Task ParametersAndContinuations_AreResolvedAsASuccessWithoutAResultResolvesThem() =>
        ContinuationCheckAsync(ResultStoreChecks.ParametersAndContinuations_AreResolvedAsASuccessWithoutAResultResolvesThemAsync, StoreCapabilities.ResultStorage);

    /// <summary>The arguments are checked, and a null result is accepted and stores none.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    public Task TheArguments_AreChecked() =>
        ContinuationCheckAsync(ResultStoreChecks.TheArguments_AreCheckedAsync, StoreCapabilities.ResultStorage);

    /// <summary>A requeued job has no result until it succeeds again, which replaces it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-143")]
    public Task ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesIt() =>
        ContinuationCheckAsync(ResultStoreChecks.ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesItAsync, StoreCapabilities.ResultStorage);

    /// <summary>Delete and retention remove the result with its job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-145")]
    public Task DeleteAndRetention_RemoveTheResultWithItsJob() =>
        ContinuationCheckAsync(ResultStoreChecks.DeleteAndRetention_RemoveTheResultWithItsJobAsync, StoreCapabilities.ResultStorage);
}
