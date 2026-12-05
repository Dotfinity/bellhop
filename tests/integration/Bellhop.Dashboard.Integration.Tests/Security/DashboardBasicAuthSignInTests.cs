using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Signing in to a dashboard behind RequireBasicAuth() over HTTP: a configured user with the right password is
/// authenticated with its configured permission, as the principal of its name; every refused sign-in gets the same 401
/// and challenge, whatever the cause; a wrong password counts against the user and the address, a name that is no
/// user's or credentials that cannot be read against the address alone, and nothing else is counted.
/// </summary>
public sealed class DashboardBasicAuthSignInTests
{
    public static TheoryData<string> Users => ["alice", "bob"];

    [Theory]
    [MemberData(nameof(Users))]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "TECH-94")]
    public async Task TheRightPassword_IsAuthenticated_WithTheConfiguredPermission_AsTheUsersName(string name)
    {
        var user = name == "alice" ? BasicAuthUser.Alice : BasicAuthUser.Bob;
        await using var app = await BasicAuthApp.StartAsync();

        var access = await app.AccessAsync(user);

        access.ToString().Should().Be(
            $"{{\"principal\":\"{name}\",\"authenticated\":true,\"permission\":\"{(name == "alice" ? "operate" : "view")}\",\"readOnly\":false,\"apiKeys\":false,\"byApiKey\":false}}");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "INV-301")]
    public async Task AnOperateUser_Operates_AndTheAuditLogNamesTheUser()
    {
        await using var app = await BasicAuthApp.StartAsync();

        (await app.OperateAsync(BasicAuthUser.Alice)).Status.Should().Be(HttpStatusCode.NoContent);
        var (status, body, _) = await app.SendAsync(
            HttpMethod.Post, "/api/queues/pause", BasicAuthApp.Basic(BasicAuthUser.Alice.Name, BasicAuthUser.Alice.Password), body: OperateApiChecks.Body(("queue", "reports")));

        status.Should().Be(HttpStatusCode.OK, body);
        (await app.App.WrittenAsync()).Should().Be(1);
        (await app.Keys.Memory.GetProcessingControlsAsync(TestContext.Current.CancellationToken)).Queues.Should().ContainSingle(q => q.Name == "reports" && q.IsPaused);
        var performed = app.App.Logged("DashboardActionPerformed")[^1];
        performed.Value("Principal").Should().Be("\"alice\"");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "INV-301")]
    public async Task AViewUser_IsRefusedEveryOperateAction_With403()
    {
        await using var app = await BasicAuthApp.StartAsync();

        var (status, body, challenge) = await app.OperateAsync(BasicAuthUser.Bob);

        (status, ApiKeyApp.Detail(body), challenge).Should().Be((HttpStatusCode.Forbidden, "This user has view permission; this needs operate.", (string?)null));
        (await app.App.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "INV-301")]
    public async Task AReadOnlyDashboard_RefusesAnOperateUsersAction_With403_AndStillServesItsReads()
    {
        await using var app = await BasicAuthApp.StartAsync(also: d => d.ReadOnly());

        var (status, body, _) = await app.OperateAsync(BasicAuthUser.Alice);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal));
        (await app.App.WrittenAsync()).Should().Be(0);
        var access = await app.AccessAsync(BasicAuthUser.Alice);
        (access.GetProperty("permission").GetString(), access.GetProperty("readOnly").GetBoolean()).Should().Be(("operate", true));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "INV-302")]
    public async Task AnOperateUsersActionSentFromAnotherSite_IsRefused(string site)
    {
        await using var app = await BasicAuthApp.StartAsync();

        var (status, body, _) = await app.OperateAsync(BasicAuthUser.Alice, headers: ("Sec-Fetch-Site", site));

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Forbidden, "The dashboard refuses operate actions sent from another site."));
        (await app.App.WrittenAsync()).Should().Be(0);
        (await app.OperateAsync(BasicAuthUser.Alice, headers: ("Sec-Fetch-Site", "same-origin"))).Status.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "NFR-41")]
    public async Task EveryRefusedSignIn_GetsTheSame401_BodyAndChallenge_WhateverTheCause()
    {
        // One failure locks, so a locked-out user costs a single wrong password from another address.
        await using var app = await BasicAuthApp.StartAsync([BasicAuthUser.Alice, BasicAuthUser.Bob], o => o.MaxFailedLogins = 1);
        await app.FailAsync(BasicAuthUser.Bob.Name, "192.0.2.1");

        var answers = new Dictionary<string, (HttpStatusCode Status, string Body, string? Challenge)>
        {
            ["no credentials"] = await app.SendAsync(HttpMethod.Get, "/api/access", null, "192.0.2.2"),
            ["another scheme"] = await app.SendAsync(HttpMethod.Get, "/api/access", "Bearer abc.def.ghi", "192.0.2.3"),
            ["unreadable credentials"] = await app.SendAsync(HttpMethod.Get, "/api/access", "Basic !!!!", "192.0.2.4"),
            ["a name that is no user's"] = await app.SignInAsync("mallory", BasicAuthUser.WrongPassword, "192.0.2.5"),
            ["a locked-out address"] = await app.SignInAsync(BasicAuthUser.Alice, "192.0.2.5"),
            ["a wrong password"] = await app.SignInAsync(BasicAuthUser.Alice.Name, BasicAuthUser.WrongPassword, "192.0.2.6"),
            ["a locked-out user's right password"] = await app.SignInAsync(BasicAuthUser.Bob, "192.0.2.7"),
            ["a name differing only in case"] = await app.SignInAsync("Alice", BasicAuthUser.Alice.Password, "192.0.2.8"),
        };

        var first = answers["no credentials"];
        (first.Status, ApiKeyApp.Detail(first.Body), first.Challenge).Should().Be(
            (HttpStatusCode.Unauthorized, DashboardBasicAuth.SignInRefused, "Basic realm=\"Bellhop dashboard\", charset=\"UTF-8\""));
        answers.Should().AllSatisfy(a => a.Value.Should().Be(first, "the answer to {0} must not tell it from the others", a.Key));
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    public async Task AWrongPassword_CountsForTheUserAndTheAddress()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 1);

        await app.FailAsync(BasicAuthUser.Alice.Name, BasicAuthApp.Office);

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.Unauthorized, "the user is locked out");
        (await app.SignInAsync(BasicAuthUser.Bob, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized, "the address is locked out");
        (await app.SignInAsync(BasicAuthUser.Bob, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK);
        LockedOut(app).Should().BeEquivalentTo(["the user \"alice\"", $"the client address {BasicAuthApp.Office}"]);
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "NFR-41")]
    public async Task ANameThatIsNoUsers_IsRefused_AndCountsForTheAddress_WithoutLoggingTheName()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 1);

        var (status, _, _) = await app.SignInAsync("pw-typed-as-name-41c9", BasicAuthUser.Alice.Password, BasicAuthApp.Office);

        status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized, "the address is locked out");
        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK, "only the name and the address were counted");
        LockedOut(app).Should().BeEquivalentTo(["a user name that is not configured", $"the client address {BasicAuthApp.Office}"]);
        app.App.Logs.Entries.Select(ApiKeySecrets.Text).Should().NotContain(
            t => t.Contains("pw-typed-as-name-41c9", StringComparison.Ordinal), "a name that is no user's may be a mistyped password");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    public async Task UnreadableCredentials_CountForTheAddressAlone()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 1);

        var unreadable = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice"));
        (await app.SendAsync(HttpMethod.Get, "/api/access", unreadable, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized);

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Office)).Status.Should().Be(HttpStatusCode.Unauthorized, "the address is locked out");
        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK);
        LockedOut(app).Should().Equal($"the client address {BasicAuthApp.Office}");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "INV-308")]
    public async Task RequestsWithoutBasicCredentials_AndFailedApiKeys_AreNeverCounted()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 1, apiKeys: true);

        for (var i = 0; i < 3; i++)
        {
            (await app.SendAsync(HttpMethod.Get, "/api/access", null)).Status.Should().Be(HttpStatusCode.Unauthorized);
            (await app.SendAsync(HttpMethod.Get, "/api/access", "Bearer abc")).Status.Should().Be(HttpStatusCode.Unauthorized);
            (await app.SendAsync(HttpMethod.Get, "/api/access", null, headers: ("Bellhop-Api-Key", ApiKeyText.Generate()))).Status
                .Should().Be(HttpStatusCode.Unauthorized);
            (await app.SendAsync(HttpMethod.Get, "/api/access", null, headers: ("Bellhop-Api-Key", "not a key"))).Status
                .Should().Be(HttpStatusCode.Unauthorized);
        }

        (await app.SignInAsync(BasicAuthUser.Alice)).Status.Should().Be(HttpStatusCode.OK, "none of those counted for the address");
        LockedOut(app).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task AUsersNameIsMatchedExactly()
    {
        await using var app = await BasicAuthApp.StartAsync();

        foreach (var name in new[] { "Alice", "ALICE", " alice", "alice " })
        {
            (await app.SignInAsync(name, BasicAuthUser.Alice.Password, $"192.0.2.{name.Length + 10}")).Status
                .Should().Be(HttpStatusCode.Unauthorized, "\"{0}\" is not the user alice", name);
        }

        (await app.SignInAsync(BasicAuthUser.Alice, BasicAuthApp.Home)).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task AnotherUsersPassword_IsAWrongPassword()
    {
        await using var app = await BasicAuthApp.StartAsync();

        (await app.SignInAsync(BasicAuthUser.Alice.Name, BasicAuthUser.Bob.Password)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SignInAsync(BasicAuthUser.Bob.Name, BasicAuthUser.Alice.Password)).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task AnEndpointsPage_IsServedOnlyToASignedInUser()
    {
        await using var app = await BasicAuthApp.StartAsync();

        (await app.SendAsync(HttpMethod.Get, "/", null)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SendAsync(HttpMethod.Get, "/", BasicAuthApp.Basic(BasicAuthUser.Bob.Name, BasicAuthUser.Bob.Password))).Status.Should().Be(HttpStatusCode.OK);
        (await app.SendAsync(HttpMethod.Get, "/api/overview", BasicAuthApp.Basic(BasicAuthUser.Bob.Name, BasicAuthUser.Bob.Password))).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-303")]
    public async Task NoAnswerAndNoLogLine_HoldsAPasswordOrAnyPartOfItsHash()
    {
        await using var app = await BasicAuthApp.StartAsync(options: o => o.MaxFailedLogins = 2);
        var answers = new List<string>
        {
            (await app.SignInAsync(BasicAuthUser.Alice)).Body,
            (await app.OperateAsync(BasicAuthUser.Bob)).Body,
            (await app.SignInAsync(BasicAuthUser.Alice.Name, BasicAuthUser.Bob.Password)).Body,
            (await app.SignInAsync(BasicAuthUser.Alice.Name, BasicAuthUser.WrongPassword)).Body,
            (await app.SignInAsync(BasicAuthUser.Alice)).Body,
            (await app.SignInAsync(BasicAuthUser.Bob.Password, BasicAuthUser.Bob.Password, BasicAuthApp.Home)).Body,
        };

        ApiKeySecrets.Find($"x{BasicAuthUser.Alice.Password}x{BasicAuthUser.Bob.Hash.Split('$')[^1]}").Should().HaveCount(2, "the scan knows the passwords and hashes");
        answers.SelectMany(a => ApiKeySecrets.Find(a)).Should().BeEmpty();
        app.App.Logs.Entries.SelectMany(e => ApiKeySecrets.Find(ApiKeySecrets.Text(e))).Should().BeEmpty();
        app.App.Logged("DashboardRequestRefused").Should().NotBeEmpty("each refusal is logged at Debug, without the password");
    }

    // The subjects of the lockouts logged, as event 3023 names them.
    private static List<string> LockedOut(BasicAuthApp app) =>
        app.App.Logged("DashboardBasicAuthLockedOut").Select(e =>
        {
            (e.EventId.Id, e.Level).Should().Be((3023, LogLevel.Warning));
            return (string)e.Value("Subject")!;
        }).ToList();
}
