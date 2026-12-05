using System.Net;
using System.Net.Sockets;
using Bellhop.Http;
using Bellhop.Jobs;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// The destination rules as the HTTP job handler applies them before every request: nothing reaches the transport for a
/// host off the allowlist (empty by default), nor for a host only a wildcard covers whose resolution holds any
/// private-network or loopback address; a host that is itself an entry is sent to whatever it resolves to; an IP address
/// in any URL form is never covered by a wildcard; and a name that does not resolve is an ordinary failure.
/// </summary>
public sealed class DestinationGuardTests
{
    private static readonly string[] _public = ["93.184.216.34", "2606:2800:220:1:248:1893:25c8:1946", "8.8.8.8"];

    public static TheoryData<string> PrivateResolutions => new(
        "10.0.0.5", "127.0.0.1", "169.254.169.254", "100.64.0.1", "172.16.0.1", "192.168.1.1", "0.0.0.0",
        "::1", "fe80::1", "fc00::1", "::ffff:127.0.0.1", "64:ff9b::a00:5", "2002:7f00:1::");

    public static TheoryData<string> AddressUrls => new(
        "http://2130706433/", "http://0177.0.0.1/", "http://0x7f.1/", "http://127.1/", "http://127.0.0.1/",
        "http://[::1]/", "http://[::ffff:127.0.0.1]/", "http://169.254.169.254/latest", "http://10.0.0.5/", "http://[fe80::1]/");

    private static HttpRequestJob To(string url) => new() { Url = new Uri(url), ClientName = HttpJobNode.Recorded };

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-434")]
    [InlineData("https://api.example.com/")]
    [InlineData("http://localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://[::1]/")]
    public async Task NoAllowlistConfigured_NoRequestIsSent_AndTheRefusalNamesTheAllowlistRule(string url)
    {
        await using var harness = HttpJobHarness.Create([]);

        var refused = await RefusedAsync(harness, To(url));

        refused.Rule.Should().Be(OutboundRule.DestinationAllowlist);
        refused.Message.Should().Contain("not on the destination allowlist (Bellhop:DestinationAllowlist)").And.Contain(refused.Host!);
        harness.Transport.Count.Should().Be(0);
        harness.Resolver.Asked.Should().BeEmpty("a host off the list is refused without resolving it");
    }

    [Fact]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-434")]
    public async Task AHostOffTheAllowlist_IsRefused_AndOnlyItsHostIsNamed()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);

        var refused = await RefusedAsync(harness, To("https://Other.Example.com/secret/path?token=t0k3n"));

        (refused.Rule, refused.Host).Should().Be((OutboundRule.DestinationAllowlist, "other.example.com"));
        refused.Message.Should().NotContain("secret").And.NotContain("t0k3n");
        harness.Transport.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "SCN-401")]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-420")]
    public async Task Scn401_AJobForTheMetadataAddress_WithOnlyApiExampleComAllowed_IsRefusedBeforeAnythingIsSent()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);

        var refused = await RefusedAsync(harness, To("http://169.254.169.254/latest"));

        (refused.Rule, refused.Host).Should().Be((OutboundRule.DestinationAllowlist, "169.254.169.254"));
        harness.Transport.Count.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-434")]
    [MemberData(nameof(PrivateResolutions))]
    public async Task AWildcardCoveredName_ResolvingToAPrivateOrLoopbackAddress_IsRefusedByThePrivateAddressRule(string address)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.Answer("api.example.com", address);

        var refused = await RefusedAsync(harness, To("https://api.example.com/"));

        (refused.Rule, refused.Host).Should().Be((OutboundRule.PrivateAddress, "api.example.com"));
        refused.Message.Should().Contain("private-network or loopback address").And.Contain("Add the host itself");
        harness.Transport.Count.Should().Be(0, $"api.example.com resolves to {address}");
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [InlineData("93.184.216.34", "10.0.0.5")]
    [InlineData("10.0.0.5", "93.184.216.34")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", "::1")]
    [InlineData("8.8.8.8", "1.1.1.1", "169.254.169.254")]
    public async Task ANameWithSeveralAddresses_IsRefused_WhenAnyOneIsPrivate(params string[] addresses)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.Answer("api.example.com", addresses);

        (await RefusedAsync(harness, To("https://api.example.com/"))).Rule.Should().Be(OutboundRule.PrivateAddress);
        harness.Transport.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-420")]
    public async Task AWildcardCoveredName_ResolvingOnlyToPublicAddresses_IsSent()
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.Answer("api.example.com", _public);

        var response = await harness.RunAsync(To("https://api.example.com/ping"));

        response.StatusCode.Should().Be(200);
        harness.Transport.Requests.Single().Url.Should().Be(new Uri("https://api.example.com/ping"));
        harness.Resolver.Asked.Should().Equal("api.example.com");
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-420")]
    [MemberData(nameof(PrivateResolutions))]
    public async Task ANameThatIsItselfAnEntry_IsSent_WhateverItResolvesTo_WithoutResolvingIt(string address)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com", "internal.example.com"]);
        harness.Resolver.Answer("internal.example.com", address);

        await harness.RunAsync(To("https://internal.example.com/"));

        harness.Transport.Count.Should().Be(1);
        harness.Resolver.Asked.Should().BeEmpty("the exact entry is the explicit permission");
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-401")]
    [Trait("Req", "SCN-401")]
    [MemberData(nameof(AddressUrls))]
    public async Task AnIPAddress_InAnyFormAUrlWritesIt_IsNeverCoveredByAWildcard(string url)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com", "*.com", "api.example.com"]);

        var refused = await RefusedAsync(harness, To(url));

        refused.Rule.Should().Be(OutboundRule.DestinationAllowlist, url);
        harness.Transport.Count.Should().Be(0, url);
        harness.Resolver.Asked.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-401")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://127.1/")]
    [InlineData("http://127.0.0.1/")]
    public async Task ALoopbackAddress_InAnyForm_IsSent_WhenTheAddressIsItselfAnEntry(string url)
    {
        await using var harness = HttpJobHarness.Create(["127.0.0.1"]);

        await harness.RunAsync(To(url));

        harness.Transport.Requests.Single().Url.Host.Should().Be("127.0.0.1", "Uri reads every form as the one address");
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [InlineData("http://[::1]/", "::1")]
    [InlineData("http://[::ffff:127.0.0.1]/", "::ffff:127.0.0.1")]
    [InlineData("http://169.254.169.254/latest", "169.254.169.254")]
    public async Task AnIPv6OrMetadataAddress_IsSent_OnlyWhenItIsItselfAnEntry(string url, string entry)
    {
        await using (var without = HttpJobHarness.Create(["*.example.com"]))
        {
            (await RefusedAsync(without, To(url))).Rule.Should().Be(OutboundRule.DestinationAllowlist);
        }

        await using var with = HttpJobHarness.Create([entry]);
        await with.RunAsync(To(url));
        with.Transport.Count.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task ANameThatSpellsALoopbackAddress_UnderAWildcard_IsJudgedByWhatItResolvesTo()
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.Answer("127.0.0.1.example.com", "127.0.0.1");

        var refused = await RefusedAsync(harness, To("http://127.0.0.1.example.com/"));

        (refused.Rule, refused.Host).Should().Be((OutboundRule.PrivateAddress, "127.0.0.1.example.com"));
        harness.Transport.Count.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "INV-402")]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.TryAgain)]
    [InlineData(null)]
    public async Task AWildcardCoveredNameThatDoesNotResolve_IsAnOrdinaryFailure_AndNothingIsSent(SocketError? error)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        if (error is { } socketError)
        {
            harness.Resolver.Fail("api.example.com", socketError);
        }
        else
        {
            harness.Resolver.Answer("api.example.com");
        }

        var failure = await FluentActions.Awaiting(() => harness.RunAsync(To("https://api.example.com/"))).Should().ThrowAsync<HttpRequestException>();

        failure.Which.HttpRequestError.Should().Be(HttpRequestError.NameResolutionError);
        failure.Which.Should().NotBeAssignableTo<PermanentJobFailureException>();
        harness.Transport.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-434")]
    public async Task TheCheck_IsMadeAtEveryAttempt_SoANameThatResolvedPublicAndNowResolvesPrivate_IsRefused()
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.AnswerInTurn("api.example.com", ["93.184.216.34"], ["10.0.0.5"]);
        var job = To("https://api.example.com/");

        await harness.RunAsync(job);
        var refused = await RefusedAsync(harness, job);

        refused.Rule.Should().Be(OutboundRule.PrivateAddress);
        harness.Transport.Count.Should().Be(1, "only the first attempt was sent");
    }

    [Fact]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-403")]
    public async Task ASameHostRedirect_IsCheckedAgain_SoAReResolutionThatTurnedPrivate_IsRefused()
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"], maxRedirects: 2);
        harness.Resolver.AnswerInTurn("api.example.com", ["93.184.216.34"], ["127.0.0.1"]);
        harness.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(HttpStatusCode.Found, "/next") : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        var refused = await RefusedAsync(harness, To("https://api.example.com/start"));

        refused.Rule.Should().Be(OutboundRule.PrivateAddress);
        harness.Transport.Requests.Select(r => r.Url.AbsolutePath).Should().Equal("/start");
        harness.Resolver.CallsFor("api.example.com").Should().Be(2, "the redirect hop resolved the name again");
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-401")]
    public async Task ARefusal_IsLoggedAsAWarning_WithTheJobTheRuleAndTheHost()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var context = JobContext.CreateForTest(jobId: new JobId("job-7"), jobName: HttpRequestJob.JobName);

        await RefusedAsync(harness, To("https://other.example.com/x"), context);

        var entry = harness.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "OutboundRequestRefused").Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2240, LogLevel.Warning));
        (entry.Value("JobId"), entry.Value("JobName"), entry.Value("Rule"), entry.Value("Host"))
            .Should().Be(((object?)new JobId("job-7"), (object?)HttpRequestJob.JobName, (object?)OutboundRule.DestinationAllowlist, (object?)"other.example.com"));
    }

    [Fact]
    [Trait("Req", "INV-401")]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-434")]
    public async Task OverRandomHostsAllowlistsResolutionsAndSameHostRedirectChains_EveryRequestSent_GoesToAnAllowedHost()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        void Saw(string outcome) => seen[outcome] = seen.GetValueOrDefault(outcome) + 1;
        await RandomCases.ForAllAsync(250, async random =>
        {
            // Each host by its canonical form; entries as an operator writes them, with the hosts they cover exactly.
            (string Url, string Host, bool IsAddress)[] destinations =
            [
                ("https://api.example.com", "api.example.com", false),
                ("https://API.Example.com", "api.example.com", false),
                ("https://a.hooks.example.com", "a.hooks.example.com", false),
                ("http://b.c.hooks.example.com:8080", "b.c.hooks.example.com", false),
                ("https://hooks.example.com", "hooks.example.com", false),
                ("https://x.example.com", "x.example.com", false),
                ("https://example.com", "example.com", false),
                ("https://other.example.net", "other.example.net", false),
                ("http://localhost:5000", "localhost", false),
                ("http://127.0.0.1", "127.0.0.1", true),
                ("http://2130706433", "127.0.0.1", true),
                ("http://10.0.0.5", "10.0.0.5", true),
                ("http://[::1]", "::1", true),
                ("http://169.254.169.254", "169.254.169.254", true),
            ];
            string[] exactEntries = ["api.example.com", "hooks.example.com", "localhost", "127.0.0.1", "10.0.0.5", "::1", "other.example.net"];
            string[] wildcards = ["*.hooks.example.com", "*.example.com", "*.example.net"];
            string[] privates = ["10.0.0.5", "127.0.0.1", "169.254.169.254", "::1", "fc00::1", "::ffff:10.1.1.1", "192.168.0.1"];

            var configured = random.Next(5) == 0 ? new List<string>() : exactEntries.Concat(wildcards).Where(_ => random.Chance()).ToList();
            var exact = configured.Where(e => !e.StartsWith('*')).ToHashSet(StringComparer.Ordinal);
            var suffixes = configured.Where(e => e.StartsWith('*')).Select(e => e[1..]).ToList();
            var maxRedirects = random.Next(4);
            await using var harness = HttpJobHarness.Create(configured, maxRedirects);

            var resolutions = new Dictionary<string, string[]?>(StringComparer.Ordinal);
            foreach (var host in destinations.Where(d => !d.IsAddress).Select(d => d.Host).Distinct())
            {
                string[]? answer = random.Next(6) switch
                {
                    0 => null,
                    1 or 2 => [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => random.Pick(privates)), random.Pick(_public)],
                    _ => [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Pick(_public))],
                };
                resolutions[host] = answer;
                if (answer is null)
                {
                    harness.Resolver.Fail(host);
                }
                else
                {
                    harness.Resolver.Answer(host, [.. answer.OrderBy(_ => random.Next())]);
                }
            }

            var (url, canonical, isAddress) = random.Pick(destinations);
            var hops = random.Next(5);
            harness.Transport.Respond = (request, n) => n < hops
                ? RecordingHttpHandler.Redirect(
                    random.Pick([HttpStatusCode.MovedPermanently, HttpStatusCode.Found, HttpStatusCode.SeeOther, HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect]),
                    random.Chance() ? $"/hop{n + 1}" : new Uri(request.Url, $"/hop{n + 1}").AbsoluteUri.Replace(request.Url.Host, request.Url.Host.ToUpperInvariant(), StringComparison.Ordinal))
                : RecordingHttpHandler.Answer(HttpStatusCode.OK, "done");

            var isEntry = exact.Contains(canonical);
            var isCovered = !isAddress && suffixes.Exists(s => canonical.EndsWith(s, StringComparison.Ordinal));
            Exception? failure = null;
            try
            {
                await harness.RunAsync(To(url + "/start"));
            }
            catch (Exception exception) when (exception is OutboundRequestRefusedException or HttpRequestException or HttpRequestJobException)
            {
                failure = exception;
            }

            var what = $"{url} with [{string.Join(", ", configured)}], resolving to [{string.Join(", ", resolutions.GetValueOrDefault(canonical) ?? [])}], {hops} hops, MaxRedirects {maxRedirects}";
            var sent = harness.Transport.Requests.ToList();
            sent.Select(r => OutboundAllowlist.Canonical(r.Url, out var _)).Should().OnlyContain(h => h == canonical, what);
            if (isEntry)
            {
                harness.Resolver.CallsFor(canonical).Should().Be(0, what);
                Saw(configured.Count == 0 ? "impossible" : "an entry");
            }
            else if (!isCovered)
            {
                failure.Should().BeOfType<OutboundRequestRefusedException>(what).Which.Rule.Should().Be(OutboundRule.DestinationAllowlist, what);
                sent.Should().BeEmpty(what);
                Saw(configured.Count == 0 ? "no allowlist" : "off the allowlist");
                return;
            }
            else if (resolutions[canonical] is not { } addresses)
            {
                failure.Should().BeOfType<HttpRequestException>(what);
                sent.Should().BeEmpty(what);
                Saw("unresolved");
                return;
            }
            else if (addresses.Any(a => PrivateAddresses.IsPrivate(IPAddress.Parse(a))))
            {
                failure.Should().BeOfType<OutboundRequestRefusedException>(what).Which.Rule.Should().Be(OutboundRule.PrivateAddress, what);
                sent.Should().BeEmpty(what);
                Saw("private under a wildcard");
                return;
            }
            else
            {
                Saw("public under a wildcard");
            }

            sent.Should().HaveCount(Math.Min(hops, maxRedirects) + 1, what);
            if (hops > maxRedirects)
            {
                failure.Should().BeOfType<HttpRequestJobException>(what).Which.StatusCode.Should().BeInRange(301, 308, what);
                Saw("a redirect as the response");
            }
            else
            {
                failure.Should().BeNull(what);
                Saw(hops > 0 ? "redirects followed" : "no redirect");
            }
        });

        var counts = string.Join(", ", seen.Select(s => $"{s.Key} {s.Value}"));
        seen.Should().NotContainKey("impossible");
        foreach (var outcome in new[] { "an entry", "no allowlist", "off the allowlist", "unresolved", "private under a wildcard", "public under a wildcard", "a redirect as the response", "redirects followed" })
        {
            seen.GetValueOrDefault(outcome).Should().BeGreaterThanOrEqualTo(8, $"each outcome is tried often enough ({counts})");
        }
    }

    private static async Task<OutboundRequestRefusedException> RefusedAsync(HttpJobHarness harness, HttpRequestJob job, JobContext? context = null) =>
        (await FluentActions.Awaiting(() => harness.RunAsync(job, context)).Should().ThrowAsync<OutboundRequestRefusedException>()).Which;
}
