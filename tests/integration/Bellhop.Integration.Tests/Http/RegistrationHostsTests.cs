using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// A registration opted in with hosts sends a job only to a host one of them covers, so its credentials cannot be sent to
/// another host the allowlist permits, such as an attacker's subdomain under a wildcard entry: that job is refused by the
/// allowlist rule, naming the registration, before its host is resolved or anything is sent to it. The allowlist must
/// permit the host too; a registration opted in without hosts sends anywhere the allowlist permits.
/// </summary>
public sealed class RegistrationHostsTests
{
    private const string _public = "93.184.216.34";

    private static HttpRequestJob To(string url, string clientName = "partner") => new() { Url = new Uri(url), ClientName = clientName };

    private static HttpJobHarness Partner(RecordingHttpHandler partner, string[] hosts, IReadOnlyList<string>? allowlist = null)
    {
        var harness = HttpJobHarness.Create(
            allowlist ?? ["api.partner.example", "*.hooks.example.com"],
            configure: s => s.AddHttpClient("partner").ConfigurePrimaryHttpMessageHandler(() => partner).UseForBellhopHttpJobs(hosts));
        harness.Resolver.Answer("attacker.hooks.example.com", _public);
        return harness;
    }

    [Fact]
    [Trait("Req", "INV-404")]
    [Trait("Req", "REQ-434")]
    public async Task AJobForAHostTheRegistrationDoesNotList_IsRefusedNamingTheRegistration_BeforeItsHostIsResolvedOrAnythingSent()
    {
        var partner = new RecordingHttpHandler();
        await using var harness = Partner(partner, ["api.partner.example"]);

        var refused = (await FluentActions.Awaiting(() => harness.RunAsync(To("https://attacker.hooks.example.com/x")))
            .Should().ThrowAsync<OutboundRequestRefusedException>()).Which;

        (refused.Rule, refused.Host).Should().Be((OutboundRule.DestinationAllowlist, "attacker.hooks.example.com"));
        refused.Message.Should().Contain("\"partner\"").And.Contain("UseForBellhopHttpJobs(hosts)").And.NotContain("/x");
        harness.Resolver.Asked.Should().BeEmpty("the registration's own hosts are checked first, without resolving");
        partner.Count.Should().Be(0);
        harness.Logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2240).Which.Value("Rule").Should().Be(OutboundRule.DestinationAllowlist);
    }

    [Fact]
    [Trait("Req", "INV-404")]
    public async Task AJobForAHostTheRegistrationLists_IsSentThroughIt()
    {
        var partner = new RecordingHttpHandler();
        await using var harness = Partner(partner, ["API.Partner.Example"]);

        await harness.RunAsync(To("https://api.partner.example/orders"));

        partner.Requests.Should().ContainSingle().Which.Url.Should().Be(new Uri("https://api.partner.example/orders"));
    }

    [Fact]
    [Trait("Req", "INV-404")]
    [Trait("Req", "INV-401")]
    public async Task AHostTheRegistrationListsButTheAllowlistDoesNot_IsStillRefused_ByTheAllowlist()
    {
        var partner = new RecordingHttpHandler();
        await using var harness = Partner(partner, ["api.partner.example", "eu.partner.example"], ["api.partner.example"]);

        var refused = (await FluentActions.Awaiting(() => harness.RunAsync(To("https://eu.partner.example/")))
            .Should().ThrowAsync<OutboundRequestRefusedException>()).Which;

        refused.Rule.Should().Be(OutboundRule.DestinationAllowlist);
        refused.Message.Should().Contain("not on the destination allowlist");
        partner.Count.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [InlineData("https://eu.partner.example/", true)]
    [InlineData("https://a.b.partner.example/", true)]
    [InlineData("https://partner.example/", false)]
    [InlineData("https://partner.example.evil.example/", false)]
    public async Task AWildcardHostOfTheRegistration_CoversEverySubdomain_ButNotTheNameItself(string url, bool sent)
    {
        var partner = new RecordingHttpHandler();
        await using var harness = Partner(partner, ["*.partner.example"], ["partner.example", "*.partner.example", "*.evil.example"]);
        harness.Resolver.Answer("eu.partner.example", _public).Answer("a.b.partner.example", _public).Answer("partner.example.evil.example", _public);

        var run = FluentActions.Awaiting(() => harness.RunAsync(To(url)));

        if (sent)
        {
            await run.Should().NotThrowAsync();
        }
        else
        {
            (await run.Should().ThrowAsync<OutboundRequestRefusedException>()).Which.Message.Should().Contain("\"partner\"");
        }

        partner.Count.Should().Be(sent ? 1 : 0);
    }

    [Fact]
    [Trait("Req", "INV-404")]
    public async Task HostsGivenInSeveralCalls_AreAllTheRegistrations()
    {
        var partner = new RecordingHttpHandler();
        await using var harness = HttpJobHarness.Create(["a.example", "b.example", "c.example"], configure: s => s
            .AddHttpClient("partner")
            .ConfigurePrimaryHttpMessageHandler(() => partner)
            .UseForBellhopHttpJobs("a.example")
            .UseForBellhopHttpJobs("b.example"));

        await harness.RunAsync(To("https://a.example/"));
        await harness.RunAsync(To("https://b.example/"));
        await FluentActions.Awaiting(() => harness.RunAsync(To("https://c.example/"))).Should().ThrowAsync<OutboundRequestRefusedException>();

        partner.Requests.Select(r => r.Url.Host).Should().Equal("a.example", "b.example");
    }

    [Fact]
    [Trait("Req", "INV-404")]
    public async Task ARegistrationOptedInWithoutHosts_SendsToAnyHostTheAllowlistPermits()
    {
        var partner = new RecordingHttpHandler();
        await using var harness = Partner(partner, []);

        await harness.RunAsync(To("https://attacker.hooks.example.com/x"));

        partner.Count.Should().Be(1, "as documented: such a registration should not carry credentials");
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [InlineData("https://api.partner.example/")]
    [InlineData("api.partner.example:443")]
    [InlineData("api.partner.example/path")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("*.")]
    [InlineData(null)]
    public void AHostEntryThatIsNotValid_IsRejectedWhenTheRegistrationIsOptedIn(string? entry)
    {
        var services = new ServiceCollection();

        var failure = FluentActions.Invoking(() => services.AddHttpClient("partner").UseForBellhopHttpJobs("api.partner.example", entry!))
            .Should().Throw<ArgumentException>().Which;

        failure.ParamName.Should().Be("hosts");
        failure.Message.Should().Contain("\"partner\"");
    }

    [Fact]
    [Trait("Req", "INV-404")]
    [Trait("Req", "REQ-434")]
    public async Task OnAWorker_AJobForAHostTheRegistrationDoesNotList_IsDeadLetteredOnItsFirstAttempt()
    {
        var partner = new RecordingHttpHandler();
        await using var node = await HttpJobNode.StartAsync(
            ["api.partner.example", "*.hooks.example.com"],
            configure: b => b.Services.AddHttpClient("partner").ConfigurePrimaryHttpMessageHandler(() => partner).UseForBellhopHttpJobs("api.partner.example"));
        node.Resolver.Answer("attacker.hooks.example.com", _public);

        var id = await node.RunAsync(To("https://attacker.hooks.example.com/x"), JobState.DeadLettered, new EnqueueOptions { MaxAttempts = 5 });

        var last = node.LastTransition(id);
        (node.Job(id).Attempt, last.Reason, last.Failure!.ExceptionType)
            .Should().Be((1, JobTransitionReason.PermanentFailure, typeof(OutboundRequestRefusedException).FullName!));
        last.Failure.Message.Should().Contain("\"partner\"");
        var warning = node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Subject;
        (warning.Level, warning.Value("Rule"), warning.Value("Host"))
            .Should().Be((LogLevel.Warning, (object?)OutboundRule.DestinationAllowlist, (object?)"attacker.hooks.example.com"));
        (partner.Count, node.Transport.Count).Should().Be((0, 0));
    }
}
