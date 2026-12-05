using Bellhop.Dashboard.Views;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>Each transition reason's name in the JSON API: the member's name in camel case.</summary>
public sealed class JobTransitionReasonTextTests
{
    public static TheoryData<JobTransitionReason> Reasons => new(Enum.GetValues<JobTransitionReason>());

    [Theory]
    [MemberData(nameof(Reasons))]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    public void EachReason_IsWrittenInCamelCase(JobTransitionReason reason) =>
        JobTransitionReasonText.ToText(reason).Should().Be(char.ToLowerInvariant(reason.ToString()[0]) + reason.ToString()[1..]);

    [Fact]
    [Trait("Req", "TECH-92")]
    public void NoTwoReasons_ShareAName() =>
        Enum.GetValues<JobTransitionReason>().Select(JobTransitionReasonText.ToText).Should().OnlyHaveUniqueItems();

    [Fact]
    [Trait("Req", "TECH-92")]
    public void AValueThatIsNoMember_HasNoName() =>
        FluentActions.Invoking(() => JobTransitionReasonText.ToText((JobTransitionReason)99)).Should().Throw<ArgumentOutOfRangeException>();
}
