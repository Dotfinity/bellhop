using System.Net;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Revoking a dashboard API key over the JSON API: the key is marked revoked and refused from then on, the other keys
/// keep working, only an operator on a dashboard that is not read-only may revoke, and a revoked or expired key stays so.
/// </summary>
public sealed class DashboardApiKeyRevokeTests
{
    private const string _revoke = "/api/keys/revoke";

    [Fact]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "INV-308")]
    public async Task Revoke_MarksTheKeyRevoked_AndEveryLaterRequestWithIt_Is401_ForAPageAReadAndAnAction()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("ci", "operate");
        (await app.AccessAsync(key)).GetProperty("permission").GetString().Should().Be("operate");

        (await app.RevokeAsync("ci")).Should().BeTrue();

        (await app.ListedStateAsync("ci")).Should().Be("revoked");
        (await app.StoredAsync()).Single().State.Should().Be(ApiKeyState.Revoked);
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/"), (HttpMethod.Get, "/api/overview"), (HttpMethod.Post, Probes.OperateRoute) })
        {
            var (status, body) = await app.SendAsync(method, path, key: key);
            (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Unauthorized, MappedDashboard.ApiKeyNotValid), "{0} {1}", method, path);
        }

        (await app.App.WrittenAsync()).Should().Be(0);
        var performed = app.App.Logged("DashboardActionPerformed").Should().HaveCount(2).And.Subject.Last();
        (performed.Value("Principal"), performed.Value("Action"), performed.Value("Target"), performed.Value("Result"))
            .Should().Be(((object?)"\"olga\"", (object?)"revoke API key", (object?)"API key \"ci\"", (object?)"revoked"));
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-305")]
    public async Task RevokingOneKey_LeavesTheOthersAuthenticatingWithTheirOwnScopes()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var reports = await app.CreateKeyAsync("reports", "view");
        var oldCi = await app.CreateKeyAsync("ci-2026", "operate");
        var newCi = await app.CreateKeyAsync("ci-2027", "operate");

        (await app.RevokeAsync("ci-2026")).Should().BeTrue();

        (await app.PostAsync(Probes.OperateRoute, "{}", key: oldCi)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.AccessAsync(reports)).GetProperty("permission").GetString().Should().Be("view");
        (await app.PostAsync(Probes.OperateRoute, "{}", key: reports)).Status.Should().Be(HttpStatusCode.Forbidden);
        (await app.AccessAsync(newCi)).GetProperty("principal").GetString().Should().Be("apikey:ci-2027");
        (await app.PostAsync(Probes.OperateRoute, "{}", key: newCi)).Status.Should().Be(HttpStatusCode.NoContent);
        (await app.App.WrittenAsync()).Should().Be(1);
        (await app.StoredAsync()).Select(k => (k.Name, k.State)).Should().Equal(
            ("ci-2026", ApiKeyState.Revoked), ("ci-2027", ApiKeyState.Active), ("reports", ApiKeyState.Active));
    }

    public static TheoryData<string> Refusers => ["a viewer", "an anonymous request", "a read-only dashboard", "a view key", "an operate key", "the key itself"];

    [Theory]
    [MemberData(nameof(Refusers))]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "INV-307")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-302")]
    public async Task Revoke_ByAViewerOnAReadOnlyDashboardOrWithAKey_IsRefused_AndTheKeyStaysActive(string refuser)
    {
        await using var app = await ApiKeyApp.StartAsync(refuser == "a read-only dashboard" ? d => ApiKeyApp.Protected(d).ReadOnly() : null);
        var target = await app.SeedKeyAsync("target", ApiKeyScope.Operate);
        var viewKey = await app.SeedKeyAsync("other-view", ApiKeyScope.View);
        var operateKey = await app.SeedKeyAsync("other-operate", ApiKeyScope.Operate);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);
        var (principal, key) = refuser switch
        {
            "a viewer" => (ApiKeyApp.Viewer, (string?)null),
            "an anonymous request" => (Principal.Anonymous, null),
            "a read-only dashboard" => (ApiKeyApp.Operator, null),
            "a view key" => (null, viewKey),
            "an operate key" => (null, operateKey),
            _ => ((Principal?)null, target),
        };

        var (status, body) = await app.PostAsync(_revoke, OperateApiChecks.Body(("name", "target")), principal, key);

        var expected = refuser switch
        {
            "an anonymous request" => HttpStatusCode.Unauthorized,
            _ => HttpStatusCode.Forbidden,
        };
        status.Should().Be(expected, body);
        if (key is not null && refuser != "a view key")
        {
            ApiKeyApp.Detail(body).Should().Be(DashboardApiKeys.ByApiKey);
        }

        await snapshot.ShouldBeUnchangedAsync(app.Memory, $"a revoke by {refuser} changes nothing");
        (await app.AccessAsync(target)).GetProperty("principal").GetString().Should().Be("apikey:target", "the key still authenticates");
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    public async Task RevokingARevokedOrExpiredKey_ChangesNothing_AndSaysSo()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("revoked", "view");
        (await app.RevokeAsync("revoked")).Should().BeTrue();
        await app.CreateKeyAsync("expired-marked", "view", ApiKeyApp.Text(OverviewApp.Start.AddHours(1)));
        await app.CreateKeyAsync("expired-unmarked", "view", ApiKeyApp.Text(OverviewApp.Start.AddHours(3)));
        app.Clock.Advance(TimeSpan.FromHours(1));
        (await app.ListedStateAsync("expired-marked")).Should().Be("expired");
        app.Clock.Advance(TimeSpan.FromHours(2));
        (await app.StoredAsync()).Single(k => k.Name == "expired-unmarked").State.Should().Be(ApiKeyState.Active, "past its expiry, not marked yet");

        foreach (var name in new[] { "revoked", "expired-marked", "expired-unmarked", "revoked" })
        {
            (await app.RevokeAsync(name)).Should().BeFalse(name);
        }

        (await app.StoredAsync()).Select(k => (k.Name, k.State)).Should().Equal(
            ("expired-marked", ApiKeyState.Expired),
            ("expired-unmarked", ApiKeyState.Expired),
            ("revoked", ApiKeyState.Revoked));
        app.App.Logged("DashboardActionPerformed").Where(e => Equals(e.Value("Action"), "revoke API key")).Skip(1)
            .Should().HaveCount(4).And.OnlyContain(e => Equals(e.Value("Result"), "already revoked or expired"));
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    public async Task RevokingAnUnknownName_Is404_AndAnInvalidName_Is400_ChangingNothing()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("known", "view");
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (unknown, unknownBody) = await app.PostAsync(_revoke, OperateApiChecks.Body(("name", "unknown")), ApiKeyApp.Operator);
        var (invalid, invalidBody) = await app.PostAsync(_revoke, OperateApiChecks.Body(("name", "Known")), ApiKeyApp.Operator);
        var (none, noneBody) = await app.PostAsync(_revoke, "{}", ApiKeyApp.Operator);

        (unknown, ApiKeyApp.Detail(unknownBody)).Should().Be((HttpStatusCode.NotFound, DashboardApiKeys.UnknownKey));
        invalid.Should().Be(HttpStatusCode.BadRequest);
        ApiKeyApp.Detail(invalidBody).Should().Contain("lowercase").And.NotContain("Known");
        (none, ApiKeyApp.Detail(noneBody)).Should().Be((HttpStatusCode.BadRequest, "The body has no name; give the key's name."));
        await snapshot.ShouldBeUnchangedAsync(app.Memory, "nothing was revoked");
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("NotFound");
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-305")]
    public async Task WhereRequireApiKeyIsOff_AnOldKeyCanStillBeListedAndRevoked()
    {
        await using var app = await ApiKeyApp.StartAsync(d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));
        await app.SeedKeyAsync("left-over", ApiKeyScope.Operate);

        (await app.ListedStateAsync("left-over")).Should().Be("active");
        (await app.RevokeAsync("left-over")).Should().BeTrue();

        (await app.ListedStateAsync("left-over")).Should().Be("revoked");
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    public async Task AStoreThatFailsTheRevoke_Is503_AndTheFailureIsLogged()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("ci", "operate");
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        app.Store.ApiKeyFailure = failure;

        var (status, body) = await app.PostAsync(_revoke, OperateApiChecks.Body(("name", "ci")), ApiKeyApp.Operator);

        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        body.Should().NotContain("db-host-7");
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Level, failed.Exception).Should().Be((3014, LogLevel.Warning, (Exception?)failure));
    }

    [Fact]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "TECH-92")]
    public async Task AStoreThatDoesNotSupportTheRevoke_Is503_AsTheDocumentSays_NotTheSingleWrite409()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("ci", "operate");
        app.Store.ApiKeyFailure = new NotSupportedException("This store has no API keys.");

        var (status, body) = await app.PostAsync(_revoke, OperateApiChecks.Body(("name", "ci")), ApiKeyApp.Operator);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.ServiceUnavailable, DashboardActions.Failed),
            "a revoke is two writes, so a store that refuses one may have made the other");
    }
}
