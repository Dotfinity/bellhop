using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// A job that could only fail when sent is refused when it is created, quoting no value: a header value with a character
/// other than visible ASCII, space and tab, which the HttpClient refuses on every attempt, and a ContentType that names a
/// charset other than utf-8, which would misdescribe a body always sent as UTF-8.
/// </summary>
public sealed class HeaderValueAndCharsetTests
{
    private const string Secret = "sekret-v4lu";

    private static readonly Uri Url = new("https://api.example.com/orders");

    private static HttpRequestJob WithValue(string value) => new() { Url = Url, Headers = new Dictionary<string, string> { ["X-Note"] = value } };

    private static HttpRequestJob WithContentType(string contentType) => new() { Url = Url, Body = """{"a": 1}""", ContentType = contentType };

    public static TheoryData<string, string> RefusedValues => new()
    {
        { "a letter outside ASCII", $"{Secret}-naïve" },
        { "a Latin-1 letter", $"café-{Secret}" },
        { "a line separator", $"{Secret}\u2028X-Injected: 1" },
        { "a paragraph separator", $"{Secret}\u2029" },
        { "a next line", $"{Secret}\u0085" },
        { "a no-break space", $"{Secret}\u00A0" },
        { "DEL", $"{Secret}\u007F" },
        { "another control character", $"{Secret}\u001B[0m" },
        { "a character outside the basic plane", $"{Secret}\U0001F600" },
    };

    [Theory]
    [Trait("Req", "INV-408")]
    [MemberData(nameof(RefusedValues))]
    public void AHeaderValueWithACharacterOtherThanVisibleAsciiSpaceAndTab_IsAProblem_ThatQuotesNoValue(string what, string value)
    {
        var problem = HttpRequestJobRules.Find(WithValue(value));

        problem.Should().NotBeNull(what);
        problem!.Text.Should().Contain("X-Note").And.Contain("visible ASCII").And.NotContain(Secret, what);
        problem.IsCredential.Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [InlineData("plain")]
    [InlineData("a value with spaces\tand a tab")]
    [InlineData("!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~")]
    [InlineData("")]
    public void AHeaderValueOfVisibleAsciiSpacesAndTabs_IsAccepted(string value) =>
        HttpRequestJobRules.Find(WithValue(value)).Should().BeNull();

    [Theory]
    [Trait("Req", "INV-408")]
    [InlineData("é")]
    [InlineData("\u2028")]
    public async Task AJobWithSuchAValue_IsRefusedWhenItIsEnqueued_AndNothingIsStored(string character)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);

        var failure = await FluentActions.Awaiting(() => node.EnqueueAsync(WithValue(Secret + character))).Should().ThrowAsync<ArgumentException>();

        failure.Which.Message.Should().StartWith("The HTTP job is not valid, so nothing was stored.").And.NotContain(Secret);
        (await KeyHolders.AllJobsAsync(node.Store)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [InlineData("text/plain; charset=iso-8859-1")]
    [InlineData("application/json; charset=\"latin1\"")]
    [InlineData("application/json; charset=utf-16")]
    [InlineData("text/plain; charset=\"utf-8 \"")]
    public void AContentTypeNamingACharsetOtherThanUtf8_IsAProblem(string contentType)
    {
        var problem = HttpRequestJobRules.Find(WithContentType(contentType));

        problem.Should().NotBeNull(contentType);
        problem!.Text.Should().Contain("charset other than utf-8");
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [InlineData("text/plain; charset=UTF-8")]
    [InlineData("application/json; charset=\"utf-8\"")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/json")]
    public void AContentTypeWithAUtf8CharsetOrNone_IsAccepted(string contentType) =>
        HttpRequestJobRules.Find(WithContentType(contentType)).Should().BeNull();

    [Fact]
    [Trait("Req", "INV-408")]
    public async Task AJobWhoseContentTypeNamesAnotherCharset_IsRefusedWhenItIsEnqueued_AndNothingIsStored()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);

        var failure = await FluentActions.Awaiting(() => node.EnqueueAsync(WithContentType("text/plain; charset=iso-8859-1"))).Should().ThrowAsync<ArgumentException>();

        failure.Which.Message.Should().Contain("charset other than utf-8");
        (await KeyHolders.AllJobsAsync(node.Store)).Should().BeEmpty();
    }
}
