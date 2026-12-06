using System.Net;
using Bellhop.Dashboard.Security;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The lockout over HTTP with the defaults, 5 failures within 15 minutes, on a fake clock: per user name across
/// addresses, per client address across users, each refusing even the right password until the window has passed; and
/// never touching a request that presents an API key.
/// </summary>
public sealed class DashboardBasicAuthLockoutTests
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(15);

    private static readonly string[] _addresses = ["192.0.2.1", "192.0.2.2", "192.0.2.3", "192.0.2.4", "192.0.2.5"];

    [Fact]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-335")]
    public async Task AUserWhoFailsFiveTimesFromOneAddress_IsRefusedTheRightPassword_FromThatAndEveryOtherAddress()
    {
        await using var app = await BasicAuthApp.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await app.FailAsync(BasicAuthUser.Alice.Name, BasicAuthApp.Office);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, "192.0.2.99")).Status.Should().Be(HttpStatusCode.OK, "four failures do not lock");
        await app.FailAsync(BasicAuthUser.Alice.Name, BasicAuthApp.Office);

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.Unauthorized, "the user is locked out from every address");
        (await app.OperateAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Bob, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK, "other users are not");
        (await app.App.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task AUserWhoFailsOnceFromEachOfFiveAddresses_IsLockedOut_ThoughNoAddressIs()
    {
        await using var app = await BasicAuthApp.StartAsync();
        foreach (var address in _addresses)
        {
            await app.FailAsync(BasicAuthUser.Alice.Name, address);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var address in _addresses)
        {
            (await app.SignInAsync(BasicAuthUser.Bob, address)).Status.Should().Be(HttpStatusCode.OK, "{0} failed only once", address);
        }

        app.App.Logged("DashboardBasicAuthLockedOut").Should().ContainSingle().Which.Value("Subject").Should().Be("the user \"alice\"");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task AnAddressThatFailsOnceForEachOfFiveUsers_IsRefusedForEveryUser_WhoStillSignInFromAnotherAddress()
    {
        await using var app = await BasicAuthApp.StartAsync(BasicAuthUser.Five);
        foreach (var user in BasicAuthUser.Five)
        {
            await app.FailAsync(user.Name, BasicAuthApp.Office);
        }

        foreach (var user in BasicAuthUser.Five)
        {
            (await app.SignInAsync(user, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized, "the address is locked out for {0} too", user);
            (await app.SignInAsync(user, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK, "{0} failed only once", user);
        }

        var locked = app.App.Logged("DashboardBasicAuthLockedOut").Should().ContainSingle().Subject;
        (locked.Level, locked.Value("Subject"), locked.Value("Failures"), locked.Value("Window"))
            .Should().Be((LogLevel.Warning, (object?)$"the client address {BasicAuthApp.Office}", (object?)5, (object?)_window));
    }

    [Theory]
    [InlineData("user")]
    [InlineData("address")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-336")]
    public async Task ALockout_RefusesTheRightPassword_UntilMoreThanTheWindowHasPassedSinceTheFifthFailure(string kind)
    {
        await using var app = await BasicAuthApp.StartAsync(BasicAuthUser.Five);
        await FailFiveTimesAsync(app, kind);
        var fifth = app.Clock.GetUtcNow();
        var (user, address) = Victim(kind);

        app.Clock.Advance(_window - TimeSpan.FromSeconds(1));
        (await app.SignInAsync(user, address)).Status.Should().Be(HttpStatusCode.Unauthorized, "less than the window has passed");

        app.Clock.SetUtcNow(fifth + _window + TimeSpan.FromSeconds(1));
        (await app.SignInAsync(user, address)).Status.Should().Be(HttpStatusCode.OK, "the refused attempt did not extend the lockout");
        var locked = app.App.Logged("DashboardBasicAuthLockedOut").Should().ContainSingle().Subject;
        locked.Value("LockedUntil").Should().Be(fifth + _window);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("address")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-336")]
    public async Task FourFailures_ThenMoreThanTheWindow_ThenOneMore_TheRightPasswordIsAccepted(string kind)
    {
        await using var app = await BasicAuthApp.StartAsync(BasicAuthUser.Five);
        await FailAsync(app, kind, 4);

        app.Clock.Advance(_window + TimeSpan.FromSeconds(1));
        await FailAsync(app, kind, 1);

        var (user, address) = Victim(kind);
        (await app.SignInAsync(user, address)).Status.Should().Be(HttpStatusCode.OK);
        app.App.Logged("DashboardBasicAuthLockedOut").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task ASuccessfulSignIn_DoesNotClearEarlierFailures()
    {
        await using var app = await BasicAuthApp.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await app.FailAsync(BasicAuthUser.Alice.Name, _addresses[i]);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK);
        await app.FailAsync(BasicAuthUser.Alice.Name, _addresses[4]);

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.Unauthorized, "the verified password is not let past the lockout");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task IPv6Addresses_AreCountedByTheirSlash64_AndIPv4MappedOnesAsIPv4()
    {
        await using var app = await BasicAuthApp.StartAsync();
        foreach (var address in new[] { "2001:db8:7:8::1", "2001:db8:7:8::2", "2001:db8:7:8:ffff:ffff:ffff:fff0", "2001:db8:7:8:a:b:c:d", "2001:db8:7:8::3" })
        {
            await app.FailAsync("nobody", address);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, "2001:db8:7:8::99")).Status.Should().Be(HttpStatusCode.Unauthorized, "the whole /64 is locked out");
        (await app.SignInAsync(BasicAuthUser.Alice, "2001:db8:7:9::1")).Status.Should().Be(HttpStatusCode.OK, "the next /64 is not");

        for (var i = 0; i < 5; i++)
        {
            await app.FailAsync("nobody-else", i % 2 == 0 ? "::ffff:198.51.100.77" : "198.51.100.77");
        }

        (await app.SignInAsync(BasicAuthUser.Bob, "198.51.100.77")).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Bob, "::ffff:198.51.100.77")).Status.Should().Be(HttpStatusCode.Unauthorized);
        app.App.Logged("DashboardBasicAuthLockedOut").Select(e => e.Value("Subject")).Should().Contain(
            ["the client addresses 2001:db8:7:8::/64", "the client address 198.51.100.77"]);
    }

    [Fact]
    [Trait("Req", "SCN-310")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    public async Task Scn310_ALockedOutOfficeAddress_StillAuthenticatesTheCiScriptsOperateKey()
    {
        await using var app = await BasicAuthApp.StartAsync(BasicAuthUser.Five, apiKeys: true);
        var k1 = await app.Keys.SeedKeyAsync("k1", Bellhop.Storage.ApiKeyScope.Operate, app.Clock.GetUtcNow().AddDays(30));
        foreach (var user in BasicAuthUser.Five)
        {
            await app.FailAsync(user.Name, BasicAuthApp.Office);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized, "REQ-304 rejects the right password from the office");

        var (status, body, _) = await app.SendAsync(HttpMethod.Get, "/api/access", null, BasicAuthApp.Office, headers: ("Bellhop-Api-Key", k1));
        status.Should().Be(HttpStatusCode.OK, body);
        body.Should().Be("{\"principal\":\"apikey:k1\",\"authenticated\":true,\"permission\":\"operate\",\"readOnly\":false,\"apiKeys\":true,\"byApiKey\":true}");
        (await app.SendAsync(HttpMethod.Post, Probes.OperateRoute, null, BasicAuthApp.Office, headers: ("Bellhop-Api-Key", k1))).Status
            .Should().Be(HttpStatusCode.NoContent);
        (await app.App.WrittenAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "INV-308")]
    public async Task ARequestWithAKeyAndBasicCredentials_IsJudgedByTheKeyAlone_AndCountsNoFailure()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 1, apiKeys: true);
        var key = await app.Keys.SeedKeyAsync("reports", Bellhop.Storage.ApiKeyScope.View);
        var wrong = BasicAuthApp.Basic(BasicAuthUser.Alice.Name, BasicAuthUser.WrongPassword);

        var (status, body, _) = await app.SendAsync(HttpMethod.Get, "/api/access", wrong, BasicAuthApp.Office, headers: ("Bellhop-Api-Key", key));
        var (unknown, _, _) = await app.SendAsync(HttpMethod.Get, "/api/access", wrong, BasicAuthApp.Office, headers: ("Bellhop-Api-Key", ApiKeyText.Generate()));

        status.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("\"principal\":\"apikey:reports\"");
        unknown.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.OK, "the Basic credentials beside a key were never checked");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task EachNode_CountsFailuresOnItsOwn()
    {
        await using var first = await BasicAuthApp.StartAsync();
        await using var second = await BasicAuthApp.StartAsync(shared: first);
        for (var i = 0; i < 5; i++)
        {
            await first.FailAsync(BasicAuthUser.Alice.Name, BasicAuthApp.Office);
        }

        (await first.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await second.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(
            HttpStatusCode.OK, "the failures are counted in memory, by the node that saw them");
    }

    private static (BasicAuthUser User, string Address) Victim(string kind) =>
        kind == "user" ? (BasicAuthUser.Alice, BasicAuthApp.Home) : (BasicAuthUser.Bob, BasicAuthApp.Office);

    // Five failures within a minute: of alice from five addresses, or from the office address for five users.
    private static Task FailFiveTimesAsync(BasicAuthApp app, string kind) => FailAsync(app, kind, 5);

    private static async Task FailAsync(BasicAuthApp app, string kind, int times)
    {
        for (var i = 0; i < times; i++)
        {
            if (i > 0)
            {
                app.Clock.Advance(TimeSpan.FromSeconds(10));
            }

            if (kind == "user")
            {
                await app.FailAsync(BasicAuthUser.Alice.Name, _addresses[i]);
            }
            else
            {
                await app.FailAsync(BasicAuthUser.Five[i].Name, BasicAuthApp.Office);
            }
        }
    }
}
