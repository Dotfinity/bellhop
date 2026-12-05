using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// What a store keeps for a result: only text every store can keep, and a text form that never shows the result, which
/// is application data that ends up in logs and test output.
/// </summary>
public sealed class StoredResultTests
{
    private const string _secret = "iban DE89370400440532013000";

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    public void TheTextForm_GivesTheSizeAndWhetherTheResultWasDropped_NeverTheResult()
    {
        var kept = StoredResult.Of($"{{\"account\":\"{_secret}\"}}");

        kept.ToString().Should().NotContain(_secret).And.Contain($"Size = {kept.Size}").And.Contain("DroppedForSize = False");
        StoredResult.Dropped(2_000_000).ToString().Should().Contain("Size = 2000000").And.Contain("DroppedForSize = True");
        $"{kept}".Should().NotContain(_secret, "an interpolated result is its text form");
    }

    [Theory]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-31")]
    [InlineData("\"a\0b\"", "NUL character at position 2")]
    [InlineData("\"a<high>b\"", "unpaired surrogate at position 2")]
    [InlineData("\"<low>\"", "unpaired surrogate at position 1")]
    [InlineData("   ", "empty or white space")]
    public void AResultNoStoreCanKeep_IsRefused_NamingThePosition_NotTheText(string json, string problem)
    {
        // An attribute cannot hold an unpaired surrogate, so the cases name them and the test puts them in.
        json = json.Replace("<high>", "\ud800", StringComparison.Ordinal).Replace("<low>", "\udc00", StringComparison.Ordinal);
        FluentActions.Invoking(() => StoredResult.Of(json)).Should().Throw<ArgumentException>()
            .WithMessage($"*{problem}*").Which.ParamName.Should().Be("json");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    public void AResultWithAPairedSurrogate_IsKept_WithItsUtf8Size() =>
        StoredResult.Of("\"\ud83d\ude00\"").Size.Should().Be(6);
}
