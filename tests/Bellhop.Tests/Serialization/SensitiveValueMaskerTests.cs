using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// The masker of one payload's [Sensitive] values in another text, such as a log line: every occurrence of every value
/// becomes the mask, occurrences that overlap or touch become one mask, and a text that holds no value is left alone.
/// </summary>
public sealed class SensitiveValueMaskerTests
{
    public static TheoryData<string, string[], string, string> Cases => new()
    {
        { "every occurrence", ["abc"], "abc-abc xabcx abc", "***-*** x***x ***" },
        { "each of several values", ["key-1", "pin-22"], "key-1 then pin-22 then key-1", "*** then *** then ***" },
        { "values that overlap", ["abcd", "cdef"], "<abcdef>", "<***>" },
        { "a value that overlaps itself", ["aa"], "xaaay", "x***y" },
        { "values that touch", ["abc", "def"], "abcdef abc def", "*** *** ***" },
        { "a value inside another", ["secret", "cre"], "a secret and a crest", "a *** and a ***st" },
        { "a value the mask itself holds, which no inserted mask is searched for", ["**", "token"], "token", "***" },
        { "a star that was in the text", ["*"], "a*b", "a***b" },
        { "an empty value, which is ignored", ["", "zz"], "abc zz", "abc ***" },
        { "a value matched by its exact text only", ["Secret"], "secret SECRET Secret", "secret SECRET ***" },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Cases))]
    public void EveryOccurrenceOfEveryValue_IsMasked_AndOverlappingOrTouchingOnesBecomeOneMask(string what, string[] values, string text, string expected)
    {
        var masker = new SensitiveValueMasker(values);

        masker.Mask(text).Should().Be(expected, what);
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void ATextWithoutAnyValue_IsReturnedItself_AndNullOrEmptyStaysSo()
    {
        var masker = new SensitiveValueMasker(["secret-value", "4821"]);
        const string text = "nothing to hide: secret-valu 482";

        masker.Mask(text).Should().BeSameAs(text);
        masker.Mask(null).Should().BeNull();
        masker.Mask(string.Empty).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void OverRandomTextsAndValues_NoValueIsLeftInTheMaskedText_AndEveryUncoveredCharacterIsKeptInOrder()
    {
        RandomCases.ForAll(500, random =>
        {
            // A small alphabet, so values occur, overlap and touch often; no star, which the mask is made of.
            var values = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Text(random, random.Next(1, 4))).ToList();
            var text = Text(random, random.Next(0, 40));

            var masked = new SensitiveValueMasker(values).Mask(text);

            SecretScan.Find(masked, values).Should().BeEmpty("no value is left in \"{0}\" masked as \"{1}\" for [{2}]", text, masked, string.Join(", ", values));
            masked.Replace("***", string.Empty, StringComparison.Ordinal).Should().Be(Kept(text, values), "only covered characters are replaced, \"{0}\"", text);
            masked.Should().NotContain("******", "touching occurrences become one mask");
        });
    }

    private static string Text(Random random, int length) =>
        new([.. Enumerable.Range(0, length).Select(_ => "abc"[random.Next(3)])]);

    /// <summary>The characters of the text that no occurrence of any value covers, in order.</summary>
    private static string Kept(string text, IReadOnlyList<string> values)
    {
        var covered = new bool[text.Length];
        foreach (var value in values)
        {
            for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
            {
                Array.Fill(covered, true, at, value.Length);
            }
        }

        return new([.. text.Where((_, i) => !covered[i])]);
    }
}
