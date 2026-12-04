using Bellhop.Dashboard.Views;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>Each captured line's level name in the JSON API: the level's name in camel case; None and any other value have none.</summary>
public sealed class LogLevelTextTests
{
    public static TheoryData<LogLevel> Levels => new(LineLevels);

    private static IEnumerable<LogLevel> LineLevels => Enum.GetValues<LogLevel>().Where(level => level != LogLevel.None);

    [Theory]
    [MemberData(nameof(Levels))]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-92")]
    public void EachLevelALineCanHave_IsWrittenInCamelCase(LogLevel level) =>
        LogLevelText.ToText(level).Should().Be(char.ToLowerInvariant(level.ToString()[0]) + level.ToString()[1..]);

    [Fact]
    [Trait("Req", "TECH-92")]
    public void NoTwoLevels_ShareAName() =>
        LineLevels.Select(LogLevelText.ToText).Should().OnlyHaveUniqueItems().And.HaveCount(6);

    [Theory]
    [InlineData((int)LogLevel.None)]
    [InlineData(42)]
    [InlineData(-1)]
    [Trait("Req", "TECH-92")]
    public void NoneOrAValueThatIsNoMember_HasNoName(int level) =>
        FluentActions.Invoking(() => LogLevelText.ToText((LogLevel)level)).Should().Throw<ArgumentOutOfRangeException>();
}
