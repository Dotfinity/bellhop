using System.Security.Cryptography;
using System.Text;
using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The password-hash helper and the strict reading of a configured hash: the helper writes salted PBKDF2-HMAC-SHA256 at
/// 600,000 iterations with a new 16-byte salt each time, and the reader takes that form only, refusing every other kind
/// of hash, a plain-text password and fewer or far more iterations, without quoting what it read.
/// </summary>
public sealed class DashboardPasswordHashTests
{
    private const string _password = "pw-helper-1f6b3c2d";

    // Each costs 600,000 iterations, so they are made once for the class.
    private static readonly Lazy<string> _first = new(() => DashboardPasswordHash.Create(_password));
    private static readonly Lazy<string> _second = new(() => DashboardPasswordHash.Create(_password));

    private static readonly string _salt16 = Base64(new byte[16]);
    private static readonly string _hash32 = Base64(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    public static TheoryData<string, string> Unsupported => new()
    {
        { _password, "it may be the password itself, in plain text" },
        { "hunter2", "it may be the password itself, in plain text" },
        { " $pbkdf2-sha256$i=600000$" + _salt16 + "$" + _hash32, "it may be the password itself, in plain text" },
        { "$argon2id$v=19$m=65536,t=3,p=4$c29tZXNhbHRzb21lc2FsdA$RdescudvJCsgt3ub+b+dWRWJTmaaJObGRdescudvJCs", "Argon2" },
        { "$argon2i$v=19$m=4096,t=3,p=1$c29tZXNhbHQ$iWh06vD8Fy27wf9npn6FXWiCX4K6pW6Ue1Bnzz07Z8A", "Argon2" },
        { "$pbkdf2-sha1$i=600000$" + _salt16 + "$" + Base64(new byte[20]), "PBKDF2-HMAC-SHA1" },
        { "$pbkdf2$600000$" + _salt16 + "$" + Base64(new byte[20]), "PBKDF2-HMAC-SHA1" },
        { "$2b$12$R9h/cIPz0gi.URNNX3kh2OPST9/PgBkqquzi.Ss7KIUgO2t0jWMUW", "it is not in the form" },
        { "$pbkdf2-sha512$i=600000$" + _salt16 + "$" + _hash32, "it is not in the form" },
        { "$PBKDF2-SHA256$i=600000$" + _salt16 + "$" + _hash32, "it is not in the form" },
        { "$pbkdf2-sha256$i=599999$" + _salt16 + "$" + _hash32, "fewer than 600,000 iterations" },
        { "$pbkdf2-sha256$i=1$" + _salt16 + "$" + _hash32, "fewer than 600,000 iterations" },
        { "$pbkdf2-sha256$i=10000001$" + _salt16 + "$" + _hash32, "more than 10,000,000 iterations" },
        { "$pbkdf2-sha256$i=999999999999$" + _salt16 + "$" + _hash32, "more than 10,000,000 iterations" },
        { "$pbkdf2-sha256$i=0600000$" + _salt16 + "$" + _hash32, "not a decimal number" },
        { "$pbkdf2-sha256$i=+600000$" + _salt16 + "$" + _hash32, "not a decimal number" },
        { "$pbkdf2-sha256$i=$" + _salt16 + "$" + _hash32, "not a decimal number" },
        { "$pbkdf2-sha256$i=6e5$" + _salt16 + "$" + _hash32, "not a decimal number" },
        { "$pbkdf2-sha256$i=600000$" + _salt16, "it is not in the form" },
        { "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + _hash32 + "$", "it is not in the form" },
        { "$pbkdf2-sha256$i=600000$" + Base64(new byte[15]) + "$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$" + Base64(new byte[65]) + "$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$" + Convert.ToBase64String(new byte[16]) + "$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16.Replace('A', '-') + "$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16[..10] + " " + _salt16[11..] + "$" + _hash32, "its salt is not 16 to 64 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + Base64(new byte[31]), "its hash is not 32 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + Base64(new byte[33]), "its hash is not 32 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + Convert.ToBase64String(new byte[32]), "its hash is not 32 bytes" },
        { "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + _hash32 + "\n", "its hash is not 32 bytes" },
    };

    public static TheoryData<string> Supported => new()
    {
        "$pbkdf2-sha256$i=600000$" + _salt16 + "$" + _hash32,
        "$pbkdf2-sha256$i=10000000$" + _salt16 + "$" + _hash32,
        "$pbkdf2-sha256$i=600000$" + Base64(new byte[64]) + "$" + _hash32,
        "$pbkdf2-sha256$i=600000$" + Base64(new byte[17]) + "$" + _hash32,
    };

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_WritesPbkdf2Sha256_At600000Iterations_WithA16ByteSaltAndA32ByteHash_WithoutPadding()
    {
        var parts = _first.Value.Split('$');

        parts.Should().HaveCount(5);
        (parts[0], parts[1], parts[2]).Should().Be((string.Empty, "pbkdf2-sha256", "i=600000"));
        parts[3].Should().HaveLength(22).And.NotContain("=");
        parts[4].Should().HaveLength(43).And.NotContain("=");
        Convert.FromBase64String(parts[3] + "==").Should().HaveCount(16);
        Convert.FromBase64String(parts[4] + "=").Should().HaveCount(32);
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_ComputesRfc2898Pbkdf2WithSha256_OverThePasswordsUtf8()
    {
        DashboardPasswordHash.TryParse(_first.Value, out var stored, out _).Should().BeTrue();

        var expected = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(_password), stored!.Salt, 600_000, HashAlgorithmName.SHA256, 32);

        stored.Hash.Should().Equal(expected, "the derived part is PBKDF2-HMAC-SHA256 of the password, computed apart from the helper");
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void TryParse_ReadsTheHelpersOutputBack_With600000Iterations()
    {
        DashboardPasswordHash.TryParse(_first.Value, out var stored, out var problem).Should().BeTrue(problem);

        stored!.Iterations.Should().Be(DashboardPasswordHash.Iterations).And.Be(600_000);
        stored.Salt.Should().HaveCount(16);
        stored.Hash.Should().HaveCount(32);
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_TwiceForOnePassword_GivesTwoHashesWithDifferentSalts_AndBothVerify()
    {
        DashboardPasswordHash.TryParse(_first.Value, out var first, out _).Should().BeTrue();
        DashboardPasswordHash.TryParse(_second.Value, out var second, out _).Should().BeTrue();

        _first.Value.Should().NotBe(_second.Value);
        first!.Salt.Should().NotEqual(second!.Salt);
        DashboardPasswordHash.Verify(Encoding.UTF8.GetBytes(_password), first).Should().BeTrue();
        DashboardPasswordHash.Verify(Encoding.UTF8.GetBytes(_password), second).Should().BeTrue();
    }

    [Theory]
    [InlineData("pw-helper-1f6b3c2e")]
    [InlineData("PW-HELPER-1F6B3C2D")]
    [InlineData("pw-helper-1f6b3c2d ")]
    [InlineData("pw-helper-1f6b3c2")]
    [InlineData("")]
    [Trait("Req", "TECH-94")]
    public void Verify_AnyOtherPassword_Fails(string other)
    {
        DashboardPasswordHash.TryParse(_first.Value, out var stored, out _).Should().BeTrue();

        DashboardPasswordHash.Verify(Encoding.UTF8.GetBytes(other), stored!).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_APasswordOfNonAsciiCharacters_VerifiesAsItsUtf8()
    {
        const string password = "pässwört-日本-🔑";

        var hash = DashboardPasswordHash.Create(password);

        DashboardPasswordHash.TryParse(hash, out var stored, out _).Should().BeTrue();
        DashboardPasswordHash.Verify(Encoding.UTF8.GetBytes(password), stored!).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, typeof(ArgumentNullException))]
    [InlineData("", typeof(ArgumentException))]
    [Trait("Req", "TECH-94")]
    public void Create_NoPassword_Throws(string? password, Type expected)
    {
        var create = () => DashboardPasswordHash.Create(password!);

        create.Should().Throw<ArgumentException>().Which.Should().BeOfType(expected);
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_APasswordWithAnUnpairedSurrogate_WhichNoSignInCanSend_Throws()
    {
        // Built here: theory data passes through UTF-8, which replaces a lone surrogate.
        foreach (var password in new[] { "pw" + '\ud800' + "-unpaired", "pw-" + '\udc00', "\ud83d" })
        {
            var create = () => DashboardPasswordHash.Create(password);

            create.Should().Throw<ArgumentException>().WithMessage("*unpaired surrogate*");
        }
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void Create_APasswordOfMoreThan512BytesOfUtf8_Throws_AndOf512_Hashes()
    {
        var tooLong = () => DashboardPasswordHash.Create(new string('é', 257));

        tooLong.Should().Throw<ArgumentException>().WithMessage("*514 bytes*at most 512*");
        DashboardPasswordHash.Create(new string('é', 256)).Should().StartWith("$pbkdf2-sha256$i=600000$");
    }

    [Theory]
    [MemberData(nameof(Unsupported))]
    [Trait("Req", "REQ-334")]
    [Trait("Req", "TECH-94")]
    [Trait("Req", "NFR-41")]
    public void TryParse_AnythingButTheHelpersForm_IsRefused_WithAProblemThatQuotesNoneOfIt(string text, string problemSays)
    {
        DashboardPasswordHash.TryParse(text, out var stored, out var problem).Should().BeFalse();

        stored.Should().BeNull();
        problem.Should().Contain(problemSays);
        foreach (var part in text.Split('$').Where(p => p.Length >= 4 && !p.StartsWith("i=", StringComparison.Ordinal) && !p.StartsWith("pbkdf2", StringComparison.Ordinal)))
        {
            problem.Should().NotContain(part, "the problem never quotes the configured text, which may be a password");
        }
    }

    [Theory]
    [MemberData(nameof(Supported))]
    [Trait("Req", "TECH-94")]
    public void TryParse_TheHelpersForm_From600000To10000000Iterations_AndA16To64ByteSalt_IsRead(string text)
    {
        DashboardPasswordHash.TryParse(text, out var stored, out var problem).Should().BeTrue(problem);

        stored!.Hash.Should().Equal(Enumerable.Range(1, 32).Select(i => (byte)i));
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void TheDashboardsAssembly_ReferencesNoCryptographyBeyondTheBcl()
    {
        var references = typeof(DashboardPasswordHash).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.Should().OnlyContain(
            n => n == "netstandard" || n == "Bellhop" || n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal),
            "the dashboard hashes with the BCL's Rfc2898DeriveBytes.Pbkdf2 and takes no third-party dependency");
        references.Should().Contain(n => n.StartsWith("System.Security.Cryptography", StringComparison.Ordinal));
    }

    private static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');
}
