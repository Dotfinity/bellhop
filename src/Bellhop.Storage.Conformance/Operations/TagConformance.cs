using Bellhop.Jobs;
using static Bellhop.Storage.Conformance.Checks.TagStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// Tags, correlation ids and parameters: stored by every creating member, filed in the job index, added while a run
/// holds the job, and removed with it.
/// </summary>
public abstract class TagConformance : StoreConformance
{
    // Each holds "zq", so a message can be searched for it.
    private static IReadOnlyList<string> MalformedTags =>
    [
        "", "zq:a:b", ":zq", "zq:", " zq", "zq ", "zq :v", "zq: v", "zq" + (char)1 + "v", "zq" + (char)0xDC00, "zq" + new string('v', NewJob.MaxTagLength - 1),
    ];

    /// <summary>Every creating member stores the tags, correlation id and parameters, and files the job under each.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-31")]
    public Task EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEach() =>
        ContinuationCheckAsync(EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEachAsync);

    /// <summary>A continuation and a later chain step take the correlation id of the job they continue over their own.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-127")]
    [Trait("Req", "TECH-32")]
    public Task AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwn() =>
        ContinuationCheckAsync(AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwnAsync);

    /// <summary>A continuation of a job stored without a correlation id keeps its own.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-127")]
    public Task AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwn() =>
        ContinuationCheckAsync(AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwnAsync);

    /// <summary>A job that is not created as a duplicate is filed under nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothing() =>
        ContinuationCheckAsync(AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothingAsync);

    /// <summary>AddJobTag, while the attempt holds the job, stores the tag after its others, and files it once.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnce() =>
        ContinuationCheckAsync(AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnceAsync);

    /// <summary>AddJobTag, when the attempt does not hold the job, answers false and changes nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothing() =>
        ContinuationCheckAsync(AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothingAsync);

    /// <summary>AddJobTag refuses a malformed tag and a new tag past the limit, changing nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothing() =>
        ContinuationCheckAsync(s => AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothingAsync(s, MalformedTags));

    /// <summary>AddJobTag refuses null arguments and a cancelled token, changing nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothing() =>
        ContinuationCheckAsync(AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothingAsync);

    /// <summary>Tags, correlation id and index entries outlive a failed attempt, a dead letter and a requeue.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    public Task TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeue() =>
        ContinuationCheckAsync(TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeueAsync);

    /// <summary>Deleting a job removes its index entries, and leaves other jobs' entries.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-144")]
    public Task DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntries() =>
        ContinuationCheckAsync(DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntriesAsync);

    /// <summary>Retention removing a job removes its index entries, the handler's tag included.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-145")]
    public Task RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncluded() =>
        ContinuationCheckAsync(RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncludedAsync);
}
