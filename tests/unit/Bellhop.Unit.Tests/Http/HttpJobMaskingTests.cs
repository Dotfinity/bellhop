using System.Text.Json;
using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// The dashboard's view of an HTTP job's stored payload: read at JSON level, the values of the headers it names as
/// sensitive and of the credential headers are masked whatever the letter case of the names, however often a property
/// is repeated and however its name is escaped; a payload that cannot be read that way is not shown at all.
/// </summary>
public sealed class HttpJobMaskingTests
{
    private const string _secret = "sekret-1b6f";

    private static string Serialized(HttpRequestJob job) => JsonSerializer.Serialize(job);

    [Fact]
    [Trait("Req", "INV-405")]
    public void ASerializedJob_HasItsSensitiveHeadersMasked_AndItsOtherHeadersAndPropertiesShown()
    {
        var job = new HttpRequestJob
        {
            Url = new Uri("https://api.example.com/orders?page=2"),
            Headers = new Dictionary<string, string> { ["X-Api-Key"] = _secret, ["X-Trace"] = "visible-trace" },
            SensitiveHeaders = ["x-api-key"],
            Body = "the body",
        };

        var masked = HttpJobMasking.MaskPayload(Serialized(job));

        masked.Should().NotContain(_secret);
        using var document = JsonDocument.Parse(masked);
        var headers = document.RootElement.GetProperty("headers");
        (headers.GetProperty("X-Api-Key").GetString(), headers.GetProperty("X-Trace").GetString()).Should().Be(("***", "visible-trace"));
        document.RootElement.GetProperty("url").GetString().Should().Be("https://api.example.com/orders?page=2");
        document.RootElement.GetProperty("body").GetString().Should().Be("the body");
        document.RootElement.GetProperty("sensitiveHeaders").EnumerateArray().Select(e => e.GetString()).Should().Equal("x-api-key");
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("Authorization")]
    [InlineData("proxy-authorization")]
    [InlineData("COOKIE")]
    [InlineData("Set-Cookie")]
    public void ACredentialHeader_StoredPastTheCreationCheck_IsMaskedThoughNotNamedSensitive(string header)
    {
        var payload = $$$"""{"url": "https://api.example.com/", "headers": {"{{{header}}}": "{{{_secret}}}", "X-Other": "shown"}}""";

        var masked = HttpJobMasking.MaskPayload(payload);

        masked.Should().NotContain(_secret).And.Contain("shown");
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("""{"url": "https://a.example/", "Headers": {"X-Api-Key": "SECRET"}, "SensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "HEADERS": {"x-api-key": "SECRET"}, "sensitiveheaders": ["X-API-KEY"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": ["x-api-key"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": "public"}, "headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": "SECRET"}, "headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": "SECRET", "x-api-key": "SECRET"}, "sensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "sensitiveHeaders": ["X-Other"], "headers": {"X-Api-Key": "SECRET"}, "SensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": {"nested": "SECRET"}}, "sensitiveHeaders": ["X-Api-Key"]}""")]
    [InlineData("""{"url": "https://a.example/", "headers": {"X-Api-Key": 12345}, "sensitiveHeaders": ["X-Api-Key"]}""")]
    public void TheNames_AreMatchedInAnyCase_RepeatedOrEscaped_SoNoReadingOfThePayloadFindsTheValue(string payload)
    {
        var masked = HttpJobMasking.MaskPayload(payload.Replace("SECRET", _secret, StringComparison.Ordinal));

        masked.Should().NotBe(HttpJobMasking.UnreadablePayload).And.NotContain(_secret).And.NotContain("12345");
        masked.Should().Contain("***");
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("not json SECRET")]
    [InlineData("""["SECRET"]""")]
    [InlineData("\"SECRET\"")]
    [InlineData("42")]
    [InlineData("""{"headers": ["X-Api-Key", "SECRET"]}""")]
    [InlineData("""{"headers": "X-Api-Key: SECRET"}""")]
    [InlineData("""{"headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": "X-Api-Key"}""")]
    [InlineData("""{"headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": ["X-Api-Key", 7]}""")]
    [InlineData("""{"headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": [null]}""")]
    [InlineData("""{"headers": {"X-Api-Key": "SECRET"}, "sensitiveHeaders": ["X-Api-Key"]""")]
    [InlineData("""{"headers": {"X-Api-Key": "SECRET"}} {"more": 1}""")]
    public void APayloadThatCannotBeReadToMaskIt_IsReplacedByThePlaceholder(string payload) =>
        HttpJobMasking.MaskPayload(payload.Replace("SECRET", _secret, StringComparison.Ordinal)).Should().Be(HttpJobMasking.UnreadablePayload);

    [Fact]
    [Trait("Req", "INV-405")]
    public void NullHeadersOrSensitiveHeaders_AreShownAsTheyAre()
    {
        HttpJobMasking.MaskPayload("""{"url": "https://a.example/", "headers": null, "sensitiveHeaders": null}""")
            .Should().Be("""{"url":"https://a.example/","headers":null,"sensitiveHeaders":null}""");
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public void OverRandomPayloads_NoSensitiveOrCredentialValue_IsEverShown_AndEveryOtherValueIs() =>
        RandomCases.ForAll(300, random =>
        {
            string[] names = ["X-Api-Key", "X-Token", "X-Trace", "Accept", "Authorization", "Cookie", "Proxy-Authorization", "X-Signature"];
            var sensitive = names.Where(_ => random.Next(3) == 0).ToList();
            var headers = new List<(string Name, string Value, bool Hidden)>();
            foreach (var name in names.Where(_ => random.Chance()))
            {
                var hidden = sensitive.Contains(name) || name is "Authorization" or "Cookie" or "Proxy-Authorization";
                headers.Add((Recase(random, name), hidden ? $"{_secret}-{headers.Count}" : $"shown-{headers.Count}", hidden));
            }

            var headersJson = string.Join(", ", headers.Select(h => $"\"{h.Name}\": \"{h.Value}\""));
            var sensitiveJson = string.Join(", ", sensitive.Select(n => $"\"{Recase(random, n)}\""));
            var payload = random.Next(4) switch
            {
                0 => $$$"""{"url": "https://a.example/", "{{{Recase(random, "sensitiveHeaders")}}}": [{{{sensitiveJson}}}], "{{{Recase(random, "headers")}}}": {{{{headersJson}}}}}""",
                1 => $$$"""{"url": "https://a.example/", "{{{Recase(random, "headers")}}}": {{{{headersJson}}}}, "{{{Recase(random, "sensitiveHeaders")}}}": [{{{sensitiveJson}}}]}""",
                2 => $$$"""{"url": "https://a.example/", "headers": {}, "{{{Recase(random, "headers")}}}": {{{{headersJson}}}}, "sensitiveHeaders": [{{{sensitiveJson}}}]}""",
                _ => $$$"""{"url": "https://a.example/", "headers": {{{{headersJson}}}}, "sensitiveHeaders": [], "SensitiveHeaders": [{{{sensitiveJson}}}]}""",
            };

            var masked = HttpJobMasking.MaskPayload(payload);

            masked.Should().NotContain(_secret, payload);
            foreach (var header in headers.Where(h => !h.Hidden))
            {
                masked.Should().Contain(header.Value, payload);
            }
        });

    private static string Recase(Random random, string name) =>
        string.Concat(name.Select(c => random.Chance() ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));
}
