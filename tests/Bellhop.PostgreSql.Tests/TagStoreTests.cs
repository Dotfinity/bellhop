using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using static Bellhop.Storage.Conformance.Checks.TagStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps a job's tags, correlation id and parameters, and its index entries, as the in-memory store
/// does, each check on a database of its own: the checks are shared, see <see cref="TagStoreChecks"/>.
/// </summary>
public sealed class TagStoreTests(PostgresServer server)
{
    /// <summary>One tag of each malformed kind, each holding "zq" so a message can be searched for it.</summary>
    private static readonly IReadOnlyList<string> MalformedTags =
    [
        "", "zq:a:b", ":zq", "zq:", " zq", "zq ", "zq :v", "zq: v", "zq" + (char)1 + "v", "zq" + (char)0xDC00, "zq" + new string('v', NewJob.MaxTagLength - 1),
    ];

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-31")]
    public Task EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEach() =>
        RunAsync(EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEachAsync);

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "TECH-32")]
    public Task AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwn() =>
        RunAsync(AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwnAsync);

    [Fact]
    [Trait("Req", "INV-127")]
    public Task AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwn() =>
        RunAsync(AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwnAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothing() =>
        RunAsync(AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothingAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnce() =>
        RunAsync(AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnceAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothing() =>
        RunAsync(AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothing() =>
        RunAsync(s => AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothingAsync(s, MalformedTags));

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothing() =>
        RunAsync(AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothingAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    public Task TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeue() =>
        RunAsync(TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeueAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-144")]
    public Task DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntries() =>
        RunAsync(DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntriesAsync);

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-145")]
    public Task RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncluded() =>
        RunAsync(RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncludedAsync);

    private async Task RunAsync(Func<ContinuationStore, Task> check)
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await check(s);
    }
}
