using System.Text.RegularExpressions;
using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The key's text, its form check and its hash: keys from the CSPRNG never repeat and carry 32 random bytes in full,
/// the hash is SHA-256 of the key's text, and the hash comparison takes only two well-formed equal hashes.
/// </summary>
public sealed partial class ApiKeyTextTests
{
    private const int _generated = 2000;

    [Fact]
    [Trait("Req", "NFR-62")]
    [Trait("Req", "REQ-337")]
    public void KeysGeneratedInALoop_AreAllDistinct_EachThePrefixAnd64LowercaseHexDigits_Of32RandomBytes()
    {
        var keys = Enumerable.Range(0, _generated).Select(_ => ApiKeyText.Generate()).ToList();

        keys.Should().OnlyHaveUniqueItems();
        keys.Should().AllSatisfy(k => KeyForm().IsMatch(k).Should().BeTrue("{0} is bellhop_ and 64 lowercase hex digits", k));
        var bytes = keys.Select(k => Convert.FromHexString(k["bellhop_".Length..])).ToList();
        bytes.Should().AllSatisfy(b => b.Should().HaveCount(32));

        // Nothing is constant: every one of the 32 bytes takes many values over the loop, so no part is a fixed filler.
        for (var i = 0; i < 32; i++)
        {
            bytes.Select(b => b[i]).Distinct().Count().Should().BeGreaterThan(100, "byte {0} is random in every key", i);
        }
    }

    public static TheoryData<string, string> KnownHashes => new()
    {
        { "bellhop_" + new string('0', 64), "38f6affab21dd2fa389cbbd7024fffe3ba7fae2341cffc7f6de7b3c89cdaa820" },
        { "bellhop_" + string.Concat(Enumerable.Repeat("0123456789abcdef", 4)), "2baafd4d51581eb043cae2880eadafc27a72f1e52813afa52813db9412beb8ec" },
        { "bellhop_" + new string('f', 64), "734aa15accc5b04b353b3afcacfb91719e2e72ba816c8b6ac48c4ba7fcbab172" },
    };

    [Theory]
    [MemberData(nameof(KnownHashes))]
    [Trait("Req", "REQ-337")]
    public void Hash_IsTheSha256OfTheKeysText_As64LowercaseHexDigits(string key, string expected)
    {
        ApiKeyText.Hash(key).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    public void Hash_OfGeneratedKeys_IsTheirSha256_AndNeverHoldsTheKeysRandomPart()
    {
        foreach (var key in Enumerable.Range(0, 100).Select(_ => ApiKeyText.Generate()))
        {
            var hash = ApiKeyText.Hash(key);

            hash.Should().Be(ApiKeySecrets.Hash(key)).And.MatchRegex("^[0-9a-f]{64}$");
            hash.Should().NotContain(key["bellhop_".Length..]);
        }
    }

    public static TheoryData<string> NotKeys()
    {
        var digits = new string('a', 64);
        return
        [
            "",
            "bellhop_",
            "bellhop_" + digits[..63],
            "bellhop_" + digits + "a",
            "Bellhop_" + digits,
            "bellhop-" + digits,
            "bellhop_" + digits.ToUpperInvariant(),
            "bellhop_" + digits[..63] + "A",
            "bellhop_" + digits[..63] + "g",
            " bellhop_" + digits[..63],
            "bellhop_" + digits[..63] + " ",
            "bellhop_" + digits[..63] + "\0",
            "bellhop_" + digits[..63] + (char)0x0660,
            "bellhop_" + digits[..63] + (char)0xFF41,
            new string('a', 72),
        ];
    }

    [Theory]
    [MemberData(nameof(NotKeys))]
    [Trait("Req", "INV-308")]
    public void IsKeyForm_TakesOnlyThePrefixAnd64LowercaseHexDigits(string text)
    {
        ApiKeyText.IsKeyForm(text).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(NotKeys))]
    [Trait("Req", "NFR-41")]
    public void Hash_OfATextNotInKeyForm_Throws_WithoutQuotingIt(string text)
    {
        var hash = () => ApiKeyText.Hash(text);

        var thrown = hash.Should().Throw<ArgumentException>().Which;
        if (text.Trim().Length > 0)
        {
            thrown.Message.Should().NotContain(text.Trim());
        }
    }

    [Fact]
    [Trait("Req", "INV-308")]
    public void IsKeyForm_TakesEveryGeneratedKey_AndTheEdgesOfTheHexDigits()
    {
        Enumerable.Range(0, 100).Select(_ => ApiKeyText.Generate()).Should().OnlyContain(k => ApiKeyText.IsKeyForm(k));
        ApiKeyText.IsKeyForm("bellhop_" + new string('0', 64)).Should().BeTrue();
        ApiKeyText.IsKeyForm("bellhop_" + new string('9', 32) + new string('f', 32)).Should().BeTrue();
    }

    public static TheoryData<string, string> Mismatches()
    {
        var hash = ApiKeySecrets.Hash("bellhop_" + new string('0', 64));
        var oneDigit = hash[..^1] + (hash[^1] == '0' ? '1' : '0');
        return new()
        {
            { "one digit differs", oneDigit },
            { "another key's hash", ApiKeySecrets.Hash("bellhop_" + new string('f', 64)) },
            { "too short", hash[..^2] },
            { "too long", hash + "00" },
            { "odd length", hash[..^1] },
            { "not hexadecimal", hash[..^1] + "g" },
            { "empty", "" },
        };
    }

    [Theory]
    [MemberData(nameof(Mismatches))]
    [Trait("Req", "INV-308")]
    public void HashesMatch_IsFalse_UnlessBothAreTheSameWellFormedHash(string what, string other)
    {
        var hash = ApiKeySecrets.Hash("bellhop_" + new string('0', 64));

        ApiKeyText.HashesMatch(hash, hash).Should().BeTrue();
        ApiKeyText.HashesMatch(other, hash).Should().BeFalse("the stored hash is {0}", what);
        ApiKeyText.HashesMatch(hash, other).Should().BeFalse("the computed hash is {0}", what);
    }

    [GeneratedRegex("^bellhop_[0-9a-f]{64}$")]
    private static partial Regex KeyForm();
}
