using Bellhop.Storage;
using Bellhop.Tests.Jobs;
using static Bellhop.Storage.Conformance.Checks.TagStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a job's tags, correlation id and parameters and files the job under each tag and its
/// correlation id in the same write: the checks are shared with the PostgreSQL store's tests, see
/// <see cref="TagStoreChecks"/>. The cases after them check the request the client hands every store.
/// </summary>
public sealed class TagStoreTests
{
    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-30")]
    public Task EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEach() =>
        EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEachAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "TECH-32")]
    public Task AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwn() =>
        AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwnAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-127")]
    public Task AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwn() =>
        AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwnAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothing() =>
        AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothingAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public Task AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnce() =>
        AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnceAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothing() =>
        AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothingAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothing() =>
        AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothingAsync(new MemoryContinuationStore(), MalformedTags);

    [Fact]
    [Trait("Req", "REQ-167")]
    public Task AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothing() =>
        AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothingAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "TECH-32")]
    public Task TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeue() =>
        TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeueAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-144")]
    public Task DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntries() =>
        DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntriesAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-145")]
    public Task RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncluded() =>
        RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncludedAsync(new MemoryContinuationStore());

    public static TheoryData<string> MalformedKinds => TagTests.MalformedKinds;

    [Theory]
    [Trait("Req", "REQ-167")]
    [MemberData(nameof(MalformedKinds))]
    public void NewJob_RefusesAMalformedTag_WithAMessageThatNeverQuotesIt(string kind)
    {
        var tag = TagTests.Malformed(kind);

        var refused = FluentActions.Invoking(() => Tagged(["fine", tag])).Should().Throw<ArgumentException>();

        refused.Which.ParamName.Should().Be("tags");
        refused.Which.Message.Should().Contain("index 1");
        TagTests.NeverQuotes(refused.Which.Message, tag);
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    public void NewJob_KeepsEachTagOnce_InTheOrderFirstGiven_AndRefusesANullTagOrMoreThanTwenty()
    {
        Tagged(["b", "a", "b", "k:v", "a"]).Tags.Should().Equal("b", "a", "k:v");
        Tagged().Tags.Should().BeEmpty();
        Tagged(TagTests.Tags("t", NewJob.MaxTagCount).Concat(["t:1"]).ToList()).Tags.Should().HaveCount(NewJob.MaxTagCount);

        FluentActions.Invoking(() => Tagged(["a", null!])).Should().Throw<ArgumentException>().WithMessage("*index 1 is null*");
        FluentActions.Invoking(() => Tagged(TagTests.Tags("t", NewJob.MaxTagCount + 1))).Should().Throw<ArgumentException>()
            .WithMessage("*more than 20 distinct tags*at most 20*");
    }

    [Theory]
    [Trait("Req", "REQ-168")]
    [InlineData("blank")]
    [InlineData("padded")]
    [InlineData("control character")]
    [InlineData("unpaired surrogate")]
    [InlineData("too long")]
    public void NewJob_RefusesACorrelationIdNoStoreCanKeep_WithoutQuotingIt(string kind)
    {
        var correlationId = kind switch
        {
            "blank" => "  ",
            "padded" => " zq-flow",
            "control character" => "zq" + (char)10 + "flow",
            "unpaired surrogate" => "zq-flow" + (char)0xD800,
            _ => "zq" + new string('f', NewJob.MaxCorrelationIdLength - 1),
        };

        var refused = FluentActions.Invoking(() => Tagged(correlationId: correlationId)).Should().Throw<ArgumentException>();

        refused.Which.ParamName.Should().Be("correlationId");
        refused.Which.Message.Should().NotContain("zq");
        Tagged(correlationId: new string('f', NewJob.MaxCorrelationIdLength)).CorrelationId.Should().HaveLength(NewJob.MaxCorrelationIdLength);
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public void NewJob_RefusesParametersNoStoreCanKeep()
    {
        FluentActions.Invoking(() => Tagged(parameters: new Dictionary<string, string> { [" padded"] = "1" })).Should().Throw<ArgumentException>()
            .Which.ParamName.Should().Be("parameters");
        FluentActions.Invoking(() => Tagged(parameters: new Dictionary<string, string> { ["tenant"] = null! })).Should().Throw<ArgumentException>();
        Tagged(parameters: new Dictionary<string, string> { ["tenant"] = "\"acme\"" }).Parameters.Should().ContainKey("tenant");
        Tagged().Parameters.Should().BeEmpty();
    }

    /// <summary>One tag of each malformed kind, for the store checks, which cannot take a theory.</summary>
    private static IReadOnlyList<string> MalformedTags => [.. TagTests.MalformedKindNames.Select(TagTests.Malformed)];
}
