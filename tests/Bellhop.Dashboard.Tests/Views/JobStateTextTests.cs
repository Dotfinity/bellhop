using Bellhop.Dashboard.Views;
using Bellhop.Jobs;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>Each job state's name in the JSON API: the member's name in camel case, read back only exactly.</summary>
public sealed class JobStateTextTests
{
    public static TheoryData<JobState> States => new(Enum.GetValues<JobState>());

    [Theory]
    [MemberData(nameof(States))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-92")]
    public void EachState_IsWrittenInCamelCase_AndReadBack(JobState state)
    {
        var text = JobStateText.ToText(state);

        text.Should().Be(char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..]);
        JobStateText.TryParse(text, out var parsed).Should().BeTrue();
        parsed.Should().Be(state);
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    public void NoTwoStates_ShareAName() =>
        Enum.GetValues<JobState>().Select(JobStateText.ToText).Should().OnlyHaveUniqueItems();

    [Theory]
    [InlineData("")]
    [InlineData("Enqueued")]
    [InlineData("ENQUEUED")]
    [InlineData(" enqueued")]
    [InlineData("enqueued ")]
    [InlineData("deadlettered")]
    [InlineData("dead_lettered")]
    [InlineData("1")]
    [InlineData("Unroutable")]
    [Trait("Req", "REQ-308")]
    public void AnyOtherText_IsNoState(string text) => JobStateText.TryParse(text, out _).Should().BeFalse();

    [Fact]
    [Trait("Req", "TECH-92")]
    public void AValueThatIsNoMember_HasNoName() =>
        FluentActions.Invoking(() => JobStateText.ToText((JobState)99)).Should().Throw<ArgumentOutOfRangeException>();
}
