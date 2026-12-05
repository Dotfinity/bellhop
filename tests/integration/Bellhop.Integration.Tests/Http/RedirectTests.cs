using System.Net;
using Bellhop.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// Redirects of HTTP jobs: none followed unless MaxRedirects is raised; then at most that many, each only to the same
/// scheme, host and port and without user information, every other redirect being the response; methods rewritten as
/// HttpClient rewrites them; and every hop passing the registration's handlers.
/// </summary>
public sealed class RedirectTests
{
    private static readonly string[] _allowed = ["api.example.com", "other.example.com"];

    public static TheoryData<HttpStatusCode> RedirectStatuses => new(
        HttpStatusCode.MovedPermanently, HttpStatusCode.Found, HttpStatusCode.SeeOther, HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect);

    private static HttpRequestJob Get(string url = "https://api.example.com/start", IReadOnlyList<int>? accepted = null) =>
        new() { Url = new Uri(url), ClientName = HttpJobNode.Recorded, AcceptedStatusCodes = accepted ?? [] };

    /// <summary>Answers the first <paramref name="hops"/> requests with redirects to /hop1, /hop2, ... and then 200.</summary>
    private static void Chain(HttpJobHarness harness, int hops, HttpStatusCode status = HttpStatusCode.Found) =>
        harness.Transport.Respond = (_, n) => n < hops
            ? RecordingHttpHandler.Redirect(status, $"/hop{n + 1}")
            : RecordingHttpHandler.Answer(HttpStatusCode.OK, "arrived");

    [Theory]
    [Trait("Req", "REQ-416")]
    [Trait("Req", "REQ-422")]
    [MemberData(nameof(RedirectStatuses))]
    public async Task NothingConfigured_ASameHostRedirect_IsNotFollowed_AndFailsTheAttemptAsTheResponse(HttpStatusCode status)
    {
        await using var harness = HttpJobHarness.Create(_allowed);
        Chain(harness, 1, status);

        var failure = await FluentActions.Awaiting(() => harness.RunAsync(Get())).Should().ThrowAsync<HttpRequestJobException>();

        failure.Which.StatusCode.Should().Be((int)status);
        harness.Transport.Requests.Select(r => r.Url.AbsolutePath).Should().Equal("/start");
    }

    [Theory]
    [Trait("Req", "REQ-416")]
    [Trait("Req", "REQ-421")]
    [MemberData(nameof(RedirectStatuses))]
    public async Task NothingConfigured_ASameHostRedirectTheJobAccepts_IsTheResponseThatSucceedsIt(HttpStatusCode status)
    {
        await using var harness = HttpJobHarness.Create(_allowed);
        Chain(harness, 1, status);

        var response = await harness.RunAsync(Get(accepted: [200, (int)status]));

        response.StatusCode.Should().Be((int)status);
        response.Headers["Location"].Should().Be("/hop1");
        harness.Transport.Count.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-416")]
    public async Task MaxRedirectsTwo_TwoSameHostRedirectsThen200_AreBothFollowed_AndThe200Decides()
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 2);
        Chain(harness, 2);

        var response = await harness.RunAsync(Get());

        (response.StatusCode, response.Body).Should().Be((200, "arrived"));
        harness.Transport.Requests.Select(r => r.Url.AbsoluteUri).Should().Equal(
            "https://api.example.com/start", "https://api.example.com/hop1", "https://api.example.com/hop2");
    }

    [Fact]
    [Trait("Req", "INV-403")]
    public async Task MaxRedirectsTwo_AChainOfThreeSameHostRedirects_FollowsTwo_AndTheThirdIsTheResponse()
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 2);
        Chain(harness, 3);

        var failure = await FluentActions.Awaiting(() => harness.RunAsync(Get())).Should().ThrowAsync<HttpRequestJobException>();

        failure.Which.StatusCode.Should().Be(302);
        harness.Transport.Requests.Select(r => r.Url.AbsolutePath).Should().Equal("/start", "/hop1", "/hop2");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [InlineData("https://other.example.com/next", "another host on the allowlist")]
    [InlineData("https://evil.example.net/next", "another host off the allowlist")]
    [InlineData("http://api.example.com/next", "another scheme")]
    [InlineData("https://api.example.com:8443/next", "another port")]
    [InlineData("https://user:pw@api.example.com/next", "user information")]
    [InlineData("https://api.example.com.evil.net/next", "a host that only starts like it")]
    [InlineData("//other.example.com/next", "a scheme-relative URL to another host")]
    public async Task MaxRedirectsThree_ARedirectAnywhereButTheSameSchemeHostAndPort_IsNotFollowed_AndIsTheResponse(string location, string what)
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 3);
        harness.Transport.Respond = (request, _) => request.Url.AbsolutePath == "/start"
            ? RecordingHttpHandler.Redirect(HttpStatusCode.Found, location)
            : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        var failure = await FluentActions.Awaiting(() => harness.RunAsync(Get())).Should().ThrowAsync<HttpRequestJobException>(what);
        var accepted = await harness.RunAsync(Get(accepted: [302]));

        failure.Which.StatusCode.Should().Be(302, what);
        accepted.StatusCode.Should().Be(302, what);
        harness.Transport.Requests.Should().HaveCount(2, $"one request per run, {what} being the response")
            .And.OnlyContain(r => r.Url == new Uri("https://api.example.com/start"));
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [InlineData("https://API.EXAMPLE.COM/next")]
    [InlineData("https://api.example.com:443/next")]
    [InlineData("https://api.example.com./next")]
    [InlineData("next")]
    [InlineData("/next?x=1#frag")]
    public async Task ARedirectToTheSameHost_WrittenAnotherWay_IsFollowed(string location)
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 1);
        harness.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(HttpStatusCode.Found, location) : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        (await harness.RunAsync(Get())).StatusCode.Should().Be(200);
        harness.Transport.Count.Should().Be(2, location);
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [InlineData(HttpStatusCode.MultipleChoices)]
    [InlineData(HttpStatusCode.NotModified)]
    [InlineData(HttpStatusCode.UseProxy)]
    public async Task AThreeHundredThatIsNotARedirect_IsNeverFollowed(HttpStatusCode status)
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 3);
        harness.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(status, "/next") : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        (await FluentActions.Awaiting(() => harness.RunAsync(Get())).Should().ThrowAsync<HttpRequestJobException>()).Which.StatusCode.Should().Be((int)status);
        harness.Transport.Count.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-403")]
    public async Task ARedirectWithoutALocation_IsTheResponse()
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 3);
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.Found);

        (await FluentActions.Awaiting(() => harness.RunAsync(Get())).Should().ThrowAsync<HttpRequestJobException>()).Which.StatusCode.Should().Be(302);
        harness.Transport.Count.Should().Be(1);
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-420")]
    [InlineData("POST", HttpStatusCode.MovedPermanently, "GET", false)]
    [InlineData("POST", HttpStatusCode.Found, "GET", false)]
    [InlineData("POST", HttpStatusCode.SeeOther, "GET", false)]
    [InlineData("POST", HttpStatusCode.TemporaryRedirect, "POST", true)]
    [InlineData("POST", HttpStatusCode.PermanentRedirect, "POST", true)]
    [InlineData("PUT", HttpStatusCode.Found, "PUT", true)]
    [InlineData("PUT", HttpStatusCode.SeeOther, "GET", false)]
    [InlineData("DELETE", HttpStatusCode.SeeOther, "GET", false)]
    [InlineData("HEAD", HttpStatusCode.SeeOther, "HEAD", false)]
    [InlineData("PATCH", HttpStatusCode.MovedPermanently, "PATCH", true)]
    public async Task AFollowedRedirect_RewritesTheMethodAndDropsTheBody_AsHttpClientWould(string method, HttpStatusCode status, string next, bool keepsBody)
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 1);
        harness.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(status, "/next") : RecordingHttpHandler.Answer(HttpStatusCode.OK);
        var hasBody = method != "HEAD";
        var job = new HttpRequestJob
        {
            Method = method,
            Url = new Uri("https://api.example.com/start"),
            ClientName = HttpJobNode.Recorded,
            Body = hasBody ? """{"order": 1}""" : null,
            ContentType = hasBody ? "application/json" : null,
            Headers = new Dictionary<string, string> { ["X-Request-Id"] = "r-1" },
        };

        await harness.RunAsync(job);

        var hop = harness.Transport.Requests.ElementAt(1);
        (hop.Method, hop.Url.AbsolutePath, hop.Header("X-Request-Id")).Should().Be((next, "/next", "r-1"), "payload headers go with every hop");
        if (keepsBody)
        {
            (hop.Body, hop.ContentType).Should().Be(("""{"order": 1}""", "application/json"));
        }
        else
        {
            (hop.Body, hop.ContentType).Should().Be((null, null));
        }
    }

    [Fact]
    [Trait("Req", "INV-403")]
    public async Task AHeaderThatDescribesTheBody_IsLeftOut_OnceARedirectDropsTheBody()
    {
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 1);
        harness.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(HttpStatusCode.SeeOther, "/next") : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        await harness.RunAsync(new HttpRequestJob
        {
            Method = "POST",
            Url = new Uri("https://api.example.com/start"),
            ClientName = HttpJobNode.Recorded,
            Body = "x",
            Headers = new Dictionary<string, string> { ["Content-Language"] = "en", ["X-Other"] = "1" },
        });

        var (first, hop) = (harness.Transport.Requests.ElementAt(0), harness.Transport.Requests.ElementAt(1));
        first.Header("Content-Language").Should().Be("en");
        (hop.Header("Content-Language"), hop.Header("X-Other")).Should().Be((null, "1"));
    }

    [Fact]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "INV-403")]
    public async Task AHandlerOfTheRegistration_SeesEveryHop()
    {
        var outer = new RecordingDelegatingHandler();
        await using var harness = HttpJobHarness.Create(_allowed, maxRedirects: 2, services => services.AddHttpClient(HttpJobNode.Recorded).AddHttpMessageHandler(() => outer));
        Chain(harness, 2);

        await harness.RunAsync(Get());

        outer.Requests.Select(r => r.Url.AbsolutePath).Should().Equal("/start", "/hop1", "/hop2");
        harness.Transport.Requests.Select(r => r.Url.AbsolutePath).Should().Equal(outer.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-416")]
    public Task OverRandomRedirectChainsHostsAndMaxRedirects_NoRequestFollowsMoreThanMaxRedirects_AndEveryFollowedOneGoesToTheJobsHost() =>
        RandomCases.ForAllAsync(200, async random =>
        {
            string[] elsewhere =
            [
                "https://other.example.com/x", "http://api.example.com/x", "https://api.example.com:444/x", "https://u:p@api.example.com/x",
                "https://evil.example.net/x", "//other.example.com/x",
            ];
            var maxRedirects = random.Next(5);
            var chain = Enumerable.Range(0, random.Next(7)).Select(_ => random.Next(4) == 0 ? random.Pick(elsewhere) : null).ToList();
            await using var harness = HttpJobHarness.Create(_allowed, maxRedirects);
            harness.Transport.Respond = (_, n) => n < chain.Count
                ? RecordingHttpHandler.Redirect(
                    random.Pick([HttpStatusCode.MovedPermanently, HttpStatusCode.Found, HttpStatusCode.SeeOther, HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect]),
                    chain[n] ?? $"/hop{n + 1}")
                : RecordingHttpHandler.Answer(HttpStatusCode.OK);

            int? final = null;
            try
            {
                final = (await harness.RunAsync(Get())).StatusCode;
            }
            catch (HttpRequestJobException exception)
            {
                final = exception.StatusCode;
            }

            // Followed: the leading same-host redirects, up to MaxRedirects.
            var sameHostPrefix = chain.TakeWhile(target => target is null).Count();
            var followed = Math.Min(sameHostPrefix, maxRedirects);
            var what = $"chain [{string.Join(", ", chain.Select(t => t ?? "same host"))}], MaxRedirects {maxRedirects}";
            harness.Transport.Count.Should().Be(followed + 1, what);
            harness.Transport.Requests.Should().OnlyContain(r => r.Url.Scheme == "https" && r.Url.Host == "api.example.com" && r.Url.Port == 443 && r.Url.UserInfo.Length == 0, what);
            if (followed == chain.Count)
            {
                final.Should().Be(200, what);
            }
            else
            {
                final.Should().BeInRange(301, 308, $"the redirect not followed is the response: {what}");
            }
        });
}
