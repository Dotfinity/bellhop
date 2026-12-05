using System.Text;
using Bellhop.Dashboard.Security;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Reading a request's Authorization header as RFC 7617 Basic credentials: no header or another scheme sends none;
/// Basic credentials that cannot be read are malformed, which the sign-in counts against the address; readable ones give
/// the name as text and the password as UTF-8 bytes, which disposing zeroes.
/// </summary>
public sealed class BasicAuthCredentialsTests
{
    public static TheoryData<string, string, string> Readable => new()
    {
        { "Basic " + Encode("alice:secret"), "alice", "secret" },
        { "basic " + Encode("alice:secret"), "alice", "secret" },
        { "BASIC " + Encode("alice:secret"), "alice", "secret" },
        { "  Basic   " + Encode("alice:secret") + "  ", "alice", "secret" },
        { "Basic " + Encode("alice:"), "alice", "" },
        { "Basic " + Encode("alice:pass:with:colons"), "alice", "pass:with:colons" },
        { "Basic " + Encode("alice: spaced "), "alice", " spaced " },
        { "Basic " + Encode("ålice:pässwört"), "ålice", "pässwört" },
        { "Basic " + Encode("apikey:k1:x"), "apikey", "k1:x" },
        { "Basic " + Encode(new string('n', 256) + ":p"), new string('n', 256), "p" },
        { "Basic " + Encode("a:" + new string('p', 1022)), "a", new string('p', 1022) },
    };

    public static TheoryData<string> Malformed => new()
    {
        "Basic",
        "Basic ",
        "Basic    ",
        "Basic " + Encode("alice"),
        "Basic " + Encode(":secret"),
        "Basic " + Encode(":"),
        "Basic " + Encode("alice:secre").TrimEnd('='),
        "Basic " + Encode("alice:secret") + "=",
        "Basic " + Encode("alice:secret").Replace('Y', '-'),
        "Basic YWxp Y2U6c2VjcmV0",
        "Basic YWxpY2U6c2VjcmV0\t",
        "Basic ====",
        "Basic YQ==YQ==",
        "Basic " + Convert.ToBase64String([0x61, 0x3A, 0xFF, 0xFE]),
        "Basic " + Convert.ToBase64String([0xC3, 0x3A, 0x70]),
        "Basic " + Encode(new string('n', 257) + ":p"),
        "Basic " + Encode("a:" + new string('p', 1023)),
        "Basic " + Encode("a:" + new string('p', 4000)),
    };

    public static TheoryData<string> OtherSchemes => new()
    {
        "Bearer eyJhbGciOiJIUzI1NiJ9.e30.x",
        "Digest username=\"alice\"",
        "Basicx " + Encode("alice:secret"),
        "Negotiate",
        "",
        "   ",
    };

    [Theory]
    [MemberData(nameof(Readable))]
    [Trait("Req", "REQ-303")]
    public void Read_BasicCredentials_GivesTheNameAndThePasswordsUtf8(string header, string name, string password)
    {
        using var credentials = BasicAuthCredentials.Read(new StringValues(header), out var malformed);

        malformed.Should().BeFalse();
        credentials.Should().NotBeNull();
        credentials!.Name.Should().Be(name);
        credentials.Password.ToArray().Should().Equal(Encoding.UTF8.GetBytes(password));
    }

    [Theory]
    [MemberData(nameof(Malformed))]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    public void Read_BasicCredentialsThatCannotBeRead_AreMalformed(string header)
    {
        var credentials = BasicAuthCredentials.Read(new StringValues(header), out var malformed);

        credentials.Should().BeNull();
        malformed.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(OtherSchemes))]
    [Trait("Req", "REQ-303")]
    public void Read_AnotherSchemeOrAnEmptyHeader_SendsNoBasicCredentials(string header)
    {
        var credentials = BasicAuthCredentials.Read(new StringValues(header), out var malformed);

        credentials.Should().BeNull();
        malformed.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public void Read_NoHeader_SendsNoBasicCredentials()
    {
        var credentials = BasicAuthCredentials.Read(StringValues.Empty, out var malformed);

        credentials.Should().BeNull();
        malformed.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    public void Read_TwoAuthorizationHeaders_AreMalformed_EvenIfOneIsAnotherScheme()
    {
        var credentials = BasicAuthCredentials.Read(new StringValues(["Bearer x", "Basic " + Encode("alice:secret")]), out var malformed);

        credentials.Should().BeNull();
        malformed.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void Dispose_ForgetsThePassword()
    {
        var credentials = BasicAuthCredentials.Read(new StringValues("Basic " + Encode("alice:secret")), out _)!;

        credentials.Dispose();
        credentials.Dispose();

        var read = () => credentials.Password.Length;
        read.Should().Throw<ObjectDisposedException>();
    }

    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}
