using Bellhop.Hosting;

namespace Bellhop.Tests.Hosting;

/// <summary>Values from configuration quoted for problems and logs: nothing that could disguise or split a log line.</summary>
public sealed class ConfigurationTextTests
{
    [Theory]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "REQ-232")]
    [InlineData("a\u001bb", "\"a\\u001bb\"")]
    [InlineData("left\u202eright", "\"left\\u202eright\"")]
    [InlineData("one\u2028two\u2029three", "\"one\\u2028two\\u2029three\"")]
    [InlineData("zero\u200bwidth", "\"zero\\u200bwidth\"")]
    [InlineData("plain é", "\"plain é\"")]
    public void Quote_EscapesControlFormatAndSeparatorCharacters_AndKeepsTheRest(string value, string quoted) =>
        ConfigurationText.Quote(value).Should().Be(quoted);
}
