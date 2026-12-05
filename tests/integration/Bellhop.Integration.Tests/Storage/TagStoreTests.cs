using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Tests.Jobs;
using static Bellhop.Storage.Conformance.Checks.TagStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a job's tags, correlation id and parameters and files the job under each tag and its
/// correlation id in the same write: it runs the conformance suite's <see cref="TagConformance"/>. The cases after it
/// check the request the client hands every store.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class TagStoreTests : TagConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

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
}
