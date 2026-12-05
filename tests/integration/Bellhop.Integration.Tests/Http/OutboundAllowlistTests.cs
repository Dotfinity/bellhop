using Bellhop.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Http;

/// <summary>
/// The destination allowlist's entries: exact hosts and IP addresses, compared in any letter case, in punycode and
/// without a trailing dot, in whatever form a URL writes an address; wildcards that cover subdomains at any depth but
/// never the domain itself or an IP address; and the entries a start refuses.
/// </summary>
public sealed class OutboundAllowlistTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Coverage
    {
        None,
        Entry,
        Wildcard,
    }

    public static TheoryData<string, string, Coverage> Destinations => new()
    {
        { "api.example.com", "http://api.example.com/x", Coverage.Entry },
        { "api.example.com", "https://API.Example.COM:8443/x", Coverage.Entry },
        { "API.EXAMPLE.COM", "http://api.example.com/", Coverage.Entry },
        { "api.example.com.", "http://api.example.com/", Coverage.Entry },
        { "api.example.com", "http://api.example.com./", Coverage.Entry },
        { "api.example.com", "http://other.example.com/", Coverage.None },
        { "api.example.com", "http://example.com/", Coverage.None },
        { "api.example.com", "http://x.api.example.com/", Coverage.None },
        { "*.example.com", "http://a.example.com/", Coverage.Wildcard },
        { "*.example.com", "http://a.b.c.example.com/", Coverage.Wildcard },
        { "*.Example.Com", "http://A.EXAMPLE.com/", Coverage.Wildcard },
        { "*.example.com", "http://a.example.com./", Coverage.Wildcard },
        { "*.example.com", "http://example.com/", Coverage.None },
        { "*.example.com", "http://badexample.com/", Coverage.None },
        { "*.example.com", "http://example.com.evil.net/", Coverage.None },
        { "*.example.com", "http://a.example.com.evil.net/", Coverage.None },
        { "*.example.com", "http://127.0.0.1.example.com/", Coverage.Wildcard },
        { "bücher.example", "http://xn--bcher-kva.example/", Coverage.Entry },
        { "bücher.example", "http://BÜCHER.example/", Coverage.Entry },
        { "xn--bcher-kva.example", "http://bücher.example/", Coverage.Entry },
        { "*.bücher.example", "http://shop.xn--bcher-kva.example/", Coverage.Wildcard },
        { "10.0.0.5", "http://10.0.0.5/", Coverage.Entry },
        { "10.0.0.5", "http://0x0a.0.0.5/", Coverage.Entry },
        { "10.0.0.5", "http://167772165/", Coverage.Entry },
        { "127.0.0.1", "http://2130706433/", Coverage.Entry },
        { "127.0.0.1", "http://0177.0.0.1/", Coverage.Entry },
        { "127.0.0.1", "http://0x7f.1/", Coverage.Entry },
        { "127.0.0.1", "http://127.1/", Coverage.Entry },
        { "0177.0.0.1", "http://127.0.0.1/", Coverage.Entry },
        { "::1", "http://[::1]/", Coverage.Entry },
        { "[::1]", "http://[0:0:0:0:0:0:0:1]:8080/", Coverage.Entry },
        { "::ffff:127.0.0.1", "http://[::ffff:7f00:1]/", Coverage.Entry },
        { "::1", "http://127.0.0.1/", Coverage.None },
        { "127.0.0.1", "http://[::ffff:127.0.0.1]/", Coverage.None },
        { "169.254.169.254", "http://169.254.169.254/latest", Coverage.Entry },
        { "api.example.com", "http://169.254.169.254/latest", Coverage.None },

        // An IP address, in any form, is never covered by a wildcard.
        { "*.example.com", "http://127.0.0.1/", Coverage.None },
        { "*.example.com", "http://2130706433/", Coverage.None },
        { "*.example.com", "http://[::1]/", Coverage.None },
    };

    public static TheoryData<string?> RejectedEntries => new(
        null, "", " ", " api.example.com", "api.example.com ", "api .example.com", "api.exa\tmple.com", "api.example.com\n",
        "*", "*.", "*.*.example.com", "a.*.com", "*example.com", "example.*", "**.example.com",
        "*.10.0.0.1", "*.1", "*.0.0.1", "*.[::1]", "*.::1",
        "api.example.com:443", "1.2.3.4:80", "[::1]:80", "[::1", "::1]", "[[::1]]",
        "api.example.com/path", "http://api.example.com", "https://api.example.com/", "user@api.example.com", "user:pw@api.example.com",
        "api.example.com?x", "api.example.com#f", "a\\b.example.com", "exa_mple..com");

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "INV-402")]
    [MemberData(nameof(Destinations))]
    public void AnEntry_CoversTheDestinationsItNames_AndNoOthers(string entry, string url, Coverage expected)
    {
        OutboundAllowlist.FindProblem([entry]).Should().BeNull(entry);
        var allowlist = OutboundAllowlist.Read([entry]);
        var host = OutboundAllowlist.Canonical(new Uri(url), out var isAddress);

        var coverage = allowlist.IsEntry(host) ? Coverage.Entry
            : allowlist.IsCoveredByWildcard(host, isAddress) ? Coverage.Wildcard
            : Coverage.None;

        coverage.Should().Be(expected, $"{entry} against {url} (canonical host {host})");
    }

    [Fact]
    [Trait("Req", "INV-401")]
    public void NoEntries_CoverNothing()
    {
        var allowlist = OutboundAllowlist.Read([]);

        foreach (var url in new[] { "http://api.example.com/", "http://127.0.0.1/", "http://[::1]/", "http://localhost/" })
        {
            var host = OutboundAllowlist.Canonical(new Uri(url), out var isAddress);
            (allowlist.IsEntry(host) || allowlist.IsCoveredByWildcard(host, isAddress)).Should().BeFalse(url);
        }
    }

    [Theory]
    [Trait("Req", "INV-401")]
    [MemberData(nameof(RejectedEntries))]
    public void AnEntryThatIsNotAHostAnAddressOrALeadingWildcard_IsRefused_NamingItsIndex(string? entry)
    {
        var problem = OutboundAllowlist.FindProblem(["api.example.com", entry!]);

        problem.Should().NotBeNull($"\"{entry}\" is not a valid entry").And.StartWith("Entry 1 is not valid.");
        FluentActions.Invoking(() => OutboundAllowlist.Read(["api.example.com", entry!]))
            .Should().Throw<InvalidOperationException>().WithMessage("Bellhop:DestinationAllowlist:1 is not valid.*");
    }

    [Fact]
    [Trait("Req", "INV-401")]
    public void ANullList_IsRefused_AndAnEmptyOne_Accepted()
    {
        OutboundAllowlist.FindProblem(null).Should().Contain("null");
        OutboundAllowlist.FindProblem([]).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "INV-401")]
    [InlineData("*")]
    [InlineData("*.10.0.0.1")]
    [InlineData("a.*.com")]
    [InlineData("api.example.com:443")]
    [InlineData("api.example.com/path")]
    [InlineData("user@api.example.com")]
    [InlineData("https://api.example.com")]
    [InlineData(" api.example.com")]
    [InlineData("[::1]:80")]
    public async Task AnAllowlistWithAnEntryThatIsNotValid_FailsTheStart_NamingTheOption(string entry)
    {
        using var host = HostingTesting.Build(
            b => b.AddClient().AddHttpJobs(),
            new Dictionary<string, string?> { ["Bellhop:DestinationAllowlist:0"] = "api.example.com", ["Bellhop:DestinationAllowlist:1"] = entry });

        var failure = (await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>()).Which;

        failure.Message.Should().StartWith("Bellhop:DestinationAllowlist is not valid. Entry 1 is not valid.");
        host.Node().Store.Should().BeNull("the node did not start");
    }

    [Fact]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-416")]
    public void NothingConfigured_TheAllowlistIsEmpty_AndMaxRedirectsIsZero()
    {
        var options = new BellhopOptions();

        options.DestinationAllowlist.Should().BeEmpty();
        options.MaxRedirects.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-416")]
    public async Task TheAllowlistAndMaxRedirects_AreBoundFromConfiguration()
    {
        using var host = HostingTesting.Build(
            b => b.AddClient().AddHttpJobs(),
            new Dictionary<string, string?>
            {
                ["Bellhop:DestinationAllowlist:0"] = "api.example.com",
                ["Bellhop:DestinationAllowlist:1"] = "*.hooks.example.com",
                ["Bellhop:MaxRedirects"] = "3",
            });
        await host.StartAsync(Ct);

        var options = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

        options.DestinationAllowlist.Should().Equal("api.example.com", "*.hooks.example.com");
        options.MaxRedirects.Should().Be(3);
        await host.StopAsync(Ct);
    }

    [Theory]
    [Trait("Req", "REQ-416")]
    [Trait("Req", "INV-403")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(20, true)]
    [InlineData(21, false)]
    public async Task MaxRedirects_From0To20_IsValid_AndAnyOtherFailsTheStart(int value, bool valid)
    {
        using var host = HostingTesting.Build(b => b.AddClient().AddHttpJobs().Configure(o => o.MaxRedirects = value));

        if (valid)
        {
            await host.StartAsync(Ct);
            await host.StopAsync(Ct);
            return;
        }

        var failure = (await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>()).Which;
        failure.Message.Should().Contain("MaxRedirects").And.Contain(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
