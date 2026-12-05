using System.Net;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;

namespace Bellhop.Tests.Http;

/// <summary>
/// A URL's user information is masked wherever an HTTP job is shown: in its payload on the dashboard, which a payload
/// written straight into the store could carry, and in a Location or Content-Location header of its stored response. The
/// rest of the URL shows as written; a URL whose user information cannot be told apart is masked whole, and a payload
/// without a url string that reads as an absolute URL is not shown.
/// </summary>
public sealed class UrlUserInfoMaskingTests
{
    private const string _secret = "sekret-u53r";

    private static readonly EnqueueOptions _twoAttempts = new() { MaxAttempts = 2, RetryDelays = [TimeSpan.FromHours(1)] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Payload(string url) => JsonSerializer.Serialize(new { url = url.Replace("SECRET", _secret, StringComparison.Ordinal) });

    private static string ShownUrl(string masked)
    {
        using var document = JsonDocument.Parse(masked);
        return document.RootElement.GetProperty("url").GetString()!;
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("https://user:SECRET@host.example/a?b#c", "https://***@host.example/a?b#c")]
    [InlineData("https://SECRET@host.example:8443/x", "https://***@host.example:8443/x")]
    [InlineData("https://:SECRET@host.example/", "https://***@host.example/")]
    [InlineData("https://us%40er:p%3ASECRET@host.example/", "https://***@host.example/")]
    [InlineData("https://us%3Aer:SECRET%40x@host.example/", "https://***@host.example/")]
    [InlineData("http://user:SECRET@[::1]:8080/", "http://***@[::1]:8080/")]
    [InlineData("http://user:SECRET@10.0.0.5/x", "http://***@10.0.0.5/x")]
    public void AUrlsUserInformation_IsReplacedByTheMask_AndTheRestShowsAsWritten(string url, string shown)
    {
        var masked = HttpJobMasking.MaskPayload(Payload(url));

        masked.Should().NotContain(_secret);
        ShownUrl(masked).Should().Be(shown);
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("https://host.example/a@b?c=d@e#f@g")]
    [InlineData("https://host.example/orders?page=2")]
    [InlineData("http://127.0.0.1:8080/")]
    public void AUrlWithoutUserInformation_ShowsAsWritten_AnAtSignInItsPathOrQueryIncluded(string url) =>
        ShownUrl(HttpJobMasking.MaskPayload(Payload(url))).Should().Be(url);

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("https://a@SECRET@host.example/")]
    [InlineData("https://SECRET@a@host.example/")]
    [InlineData("http:/user:SECRET@host.example/")]
    [InlineData(@"https:\\user:SECRET@host.example\x")]
    [InlineData(@"https://user:SECRET@host.example\x")]
    [InlineData("HTTPS://USER:SECRET@HOST.EXAMPLE/")]
    [InlineData("https://user:SECRET@host.example")]
    [InlineData("https://user:SECRET@@host.example/")]
    [InlineData("user:SECRET@host.example")]
    [InlineData("/relative/user:SECRET@host.example")]
    public void AUrlWrittenOddly_NeverShowsItsUserInformation(string url)
    {
        var masked = HttpJobMasking.MaskPayload(Payload(url));

        masked.Should().NotContain(_secret);
        if (masked != HttpJobMasking.UnreadablePayload)
        {
            ShownUrl(masked).Should().Match(shown => shown == HttpJobMasking.Mask || shown.Contains("***@", StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public void EveryUrlProperty_InAnyLetterCase_IsMasked()
    {
        var payload = $$"""{"url": "https://alice:{{_secret}}@a.example/", "URL": "https://bob:{{_secret}}@b.example/", "Url": "https://c.example/"}""";

        var masked = HttpJobMasking.MaskPayload(payload);

        masked.Should().NotContain(_secret).And.Contain("https://***@a.example/").And.Contain("https://***@b.example/").And.Contain("https://c.example/");
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("""{"url": 42, "headers": {"X-Trace": "SECRET"}}""")]
    [InlineData("""{"url": null, "note": "SECRET"}""")]
    [InlineData("""{"url": ["https://u:SECRET@a.example/"]}""")]
    [InlineData("""{"url": "relative/u:SECRET@a.example"}""")]
    [InlineData("""{"url": "https://a.example/", "URL": 7, "note": "SECRET"}""")]
    [InlineData("""{"headers": {"X-Trace": "SECRET"}}""")]
    [InlineData("""{"target_url": "https://u:SECRET@a.example/", "sensitive_headers": ["X-Api-Key"], "headers": {"X-Api-Key": "SECRET"}}""")]
    public void APayloadWithoutAUrlThatReadsAsAnAbsoluteUrl_IsNotShown(string payload) =>
        HttpJobMasking.MaskPayload(payload.Replace("SECRET", _secret, StringComparison.Ordinal)).Should().Be(HttpJobMasking.UnreadablePayload);

    [Fact]
    [Trait("Req", "INV-405")]
    public void OverRandomUserInformation_TheSecretIsNeverShown_AndTheHostAlwaysIs() =>
        RandomCases.ForAll(500, random =>
        {
            const string characters = "abc:@%40%3A!$&'()*+,;=-._~";
            var user = string.Concat(Enumerable.Range(0, random.Next(0, 6)).Select(_ => characters[random.Next(characters.Length)]));
            var url = $"https://{user}{_secret}@host.example/p@th?q=@#f";

            var masked = HttpJobMasking.MaskPayload(Payload(url));

            masked.Should().NotContain(_secret, url);
            if (masked != HttpJobMasking.UnreadablePayload && ShownUrl(masked) != HttpJobMasking.Mask)
            {
                ShownUrl(masked).Should().Be("https://***@host.example/p@th?q=@#f", url);
            }
        });

    [Theory]
    [Trait("Req", "INV-405")]
    [Trait("Req", "REQ-422")]
    [InlineData("Location")]
    [InlineData("Content-Location")]
    public async Task AFailedResponsesLocation_IsKeptWithItsUserInformationMasked(string header)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.Found, "", (header, $"https://u:{_secret}@other.example/next?x=1"));

        var id = await node.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/") }, JobState.Failed, _twoAttempts);

        node.FailedResponse(id)!.Headers[header].Should().Be("https://***@other.example/next?x=1");
        node.Job(id).Parameters.Values.Should().NotContain(v => v.Contains(_secret, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "INV-405")]
    [Trait("Req", "REQ-421")]
    public async Task AnAcceptedRedirectsLocation_IsStoredInTheResultWithItsUserInformationMasked()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.Respond = (_, _) => RecordingHttpHandler.Redirect(HttpStatusCode.Found, $"https://u:{_secret}@other.example/");

        var id = await node.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/"), AcceptedStatusCodes = [302] }, JobState.Succeeded);

        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.Headers["Location"].Should().Be("https://***@other.example/");
        (await node.Store.GetJobResultAsync(id, Ct))!.Json.Should().NotContain(_secret);
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("/next@home", "/next@home")]
    [InlineData("https://other.example/a@b", "https://other.example/a@b")]
    [InlineData("//u:SECRET@other.example/", "***")]
    public async Task ALocationWithoutAbsoluteUserInformation_IsKeptAsSent_AndAProtocolRelativeOneIsMaskedWhole(string location, string kept)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Redirect(HttpStatusCode.Found, location.Replace("SECRET", _secret, StringComparison.Ordinal));

        var response = await harness.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/"), AcceptedStatusCodes = [302] });

        response.Headers["Location"].Should().Be(kept);
    }
}
