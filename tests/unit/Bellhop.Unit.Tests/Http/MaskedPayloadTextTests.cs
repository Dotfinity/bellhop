using System.Text.Json;
using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// The masked payload the dashboard shows reads as written: a JSON body's quotes are escaped only as JSON requires, with a
/// backslash rather than a Unicode escape, and a character outside ASCII shows as itself, while the text stays JSON that
/// reads back to the same values.
/// </summary>
public sealed class MaskedPayloadTextTests
{
    private const string _body = """{"name": "Zoë", "note": "a<b & c>d", "quote": "it's"}""";

    private static string Masked() => HttpJobMasking.MaskPayload(JsonSerializer.Serialize(new HttpRequestJob
    {
        Url = new Uri("https://api.example.com/orders"),
        Headers = new Dictionary<string, string> { ["X-Api-Key"] = "sekret-t3xt", ["X-Trace"] = "visible" },
        SensitiveHeaders = ["X-Api-Key"],
        Body = _body,
        ContentType = "application/json",
    }));

    [Fact]
    [Trait("Req", "INV-405")]
    public void AJsonBody_ShowsItsQuotesAndItsNonAsciiLettersAsWritten()
    {
        var masked = Masked();

        masked.Should().Contain(@"\""name\"": \""Zoë\""").And.Contain("a<b & c>d").And.Contain("it's");
        masked.Should().NotContain(@"\u0022").And.NotContain(@"\u00EB").And.NotContain(@"\u003C").And.NotContain(@"\u0026").And.NotContain(@"\u0027");
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public void TheShownText_IsJsonThatReadsBackToTheSameValues_WithTheSensitiveValueMasked()
    {
        using var document = JsonDocument.Parse(Masked());

        document.RootElement.GetProperty("body").GetString().Should().Be(_body);
        document.RootElement.GetProperty("headers").GetProperty("X-Api-Key").GetString().Should().Be(HttpJobMasking.Mask);
        document.RootElement.GetProperty("headers").GetProperty("X-Trace").GetString().Should().Be("visible");
    }
}
