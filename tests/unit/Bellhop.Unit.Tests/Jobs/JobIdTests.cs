using Bellhop.Jobs;

namespace Bellhop.Tests.Jobs;

/// <summary>Reading an id from outside, such as a request, without throwing: it takes exactly what the constructor takes.</summary>
public sealed class JobIdTests
{
    [Theory]
    [InlineData("j1")]
    [InlineData("-")]
    [InlineData("_")]
    [InlineData("0")]
    [InlineData("0000000000000000001")]
    [InlineData("send-email_v2")]
    [Trait("Req", "TECH-32")]
    public void TryCreate_TakesAValidId(string value)
    {
        JobId.TryCreate(value, out var id).Should().BeTrue();

        id.Should().Be(new JobId(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("J1")]
    [InlineData("j 1")]
    [InlineData("j/1")]
    [InlineData("j.1")]
    [InlineData("j%2F")]
    [InlineData("j\n")]
    [InlineData("j\0")]
    [InlineData("é")]
    [InlineData("j\U0001F600")]
    [InlineData("jK")]
    [InlineData("jı")]
    [InlineData("j٠")]
    [Trait("Req", "TECH-32")]
    public void TryCreate_RefusesAnInvalidId_WithoutThrowing(string value)
    {
        JobId.TryCreate(value, out var id).Should().BeFalse();

        id.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public void TryCreate_TakesTheLongestId_AndRefusesOneCharacterMore()
    {
        JobId.TryCreate(new string('x', JobId.MaxLength), out var longest).Should().BeTrue();
        JobId.TryCreate(new string('x', JobId.MaxLength + 1), out var tooLong).Should().BeFalse();

        longest!.Value.Should().HaveLength(JobId.MaxLength);
        tooLong.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public void TryCreate_TakesEveryAllowedCharacter_AndNoOtherOfTheBasicPlane()
    {
        const string allowed = "-0123456789_abcdefghijklmnopqrstuvwxyz";
        for (var c = '\0'; c < char.MaxValue; c++)
        {
            var valid = allowed.Contains(c, StringComparison.Ordinal);

            JobId.TryCreate($"j{c}", out var id).Should().Be(valid, "U+{0:X4} is {1}", (int)c, valid ? "allowed" : "not allowed");
            (id is not null).Should().Be(valid);
        }
    }
}
