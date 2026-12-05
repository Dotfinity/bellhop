using Bellhop.Redis.Storage;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// A key part as the store encodes it into a key name and reads it back: <see cref="RedisText.Unpart"/> gives exactly
/// the text <see cref="RedisText.Part"/> encoded, whatever escapes and lone percent signs the text holds itself.
/// </summary>
public sealed class RedisTextTests
{
    public static TheoryData<string> Texts => new(
        "billing", "team:ops", "a:b:c", "{x}", "}{", "%", "50%", "%%", "%25", "%3A", "%7B%7D", "%3a", "%7b", "%2", "%41", "%%3A",
        "100%:{off}", "::", "日本:タグ", "\U0001F600:{x}%");

    [Theory]
    [Trait("Req", "TECH-56")]
    [MemberData(nameof(Texts))]
    public void Unpart_OfAPart_IsTheTextEncoded(string text)
    {
        var part = RedisText.Part(text);

        part.Should().NotContainAny([":", "{", "}"], "a part holds no colon or brace");
        RedisText.Unpart(part).Should().Be(text);
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    public void Unpart_OfAPart_IsTheTextEncoded_ForEveryTextOfTheEncodedCharactersAndTheirEscapesDigits()
    {
        // Texts built from the characters the encoding turns into escapes and those its escapes are made of, so every
        // overlap of a literal "%" with what follows it comes up.
        const string alphabet = "%:{}2357ABDa";
        var random = new Random(70);
        for (var i = 0; i < 5000; i++)
        {
            var text = new string([.. Enumerable.Range(0, random.Next(0, 9)).Select(_ => alphabet[random.Next(alphabet.Length)])]);

            RedisText.Unpart(RedisText.Part(text)).Should().Be(text, "the text was \"{0}\"", text);
        }
    }

    [Theory]
    [Trait("Req", "TECH-56")]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData("%")]
    [InlineData("ab%")]
    [InlineData("ab%3")]
    [InlineData("%41%42")]
    [InlineData("%3a%7b%7d")]
    public void Unpart_OfTextNoPartHolds_LeavesEveryPercentThatStartsNoEscapeOfTheEncoding(string text)
    {
        RedisText.Unpart(text).Should().Be(text, "only %25, %3A, %7B and %7D are escapes, in capitals as Part writes them");
    }
}
