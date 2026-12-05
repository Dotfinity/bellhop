using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A request authenticated by an API key never creates or revokes a key, whatever its scope and whatever it sends, so a
/// leaked key cannot mint more; on an open Development dashboard a keyless request still can.
/// </summary>
public sealed class DashboardApiKeyMintingTests
{
    [Fact]
    [Trait("Req", "SCN-306")]
    [Trait("Req", "INV-307")]
    public async Task Scn306_ACiScriptsOperateKey_CallingTheCreateKeyEndpoint_Is403_AndCreatesNothing()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var ci = await app.CreateKeyAsync("ci", "operate");
        (await app.PostAsync(Probes.OperateRoute, "{}", key: ci)).Status.Should().Be(HttpStatusCode.NoContent, "the key has operate scope");
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (status, body) = await app.PostAsync("/api/keys/create", ApiKeyApp.CreateBody("minted", "operate", DashboardApiKeys.NeverExpires), key: ci);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Forbidden, DashboardApiKeys.ByApiKey));
        body.Should().NotContain("bellhop_");
        await snapshot.ShouldBeUnchangedAsync(app.Memory, "no key is created");
        var rejected = app.App.Logged("DashboardActionRejected").Should().ContainSingle().Subject;
        (rejected.EventId.Id, rejected.Value("Principal"), rejected.Value("Action"), rejected.Value("Target"), rejected.Value("Rejection"))
            .Should().Be((3013, (object?)"\"apikey:ci\"", (object?)"create API key", (object?)"API keys", (object?)"ApiKey"));
    }

    public static TheoryData<string, string> KeyedManagement => new()
    {
        { "operate", "create" },
        { "operate", "revoke its own key" },
        { "operate", "revoke another key" },
        { "operate", "revoke an unknown key" },
        { "operate", "send a body the action cannot use" },
        { "view", "create" },
        { "view", "revoke its own key" },
        { "view", "revoke another key" },
    };

    [Theory]
    [MemberData(nameof(KeyedManagement))]
    [Trait("Req", "INV-307")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "REQ-338")]
    public async Task AKeyOfEitherScope_CannotCreateOrRevokeAnyKey_ItsOwnIncluded(string scope, string attempt)
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("script", scope);
        var other = await app.CreateKeyAsync("other", "operate");
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);
        var (path, body) = attempt switch
        {
            "create" => ("/api/keys/create", ApiKeyApp.CreateBody("minted", "operate")),
            "revoke its own key" => ("/api/keys/revoke", OperateApiChecks.Body(("name", "script"))),
            "revoke another key" => ("/api/keys/revoke", OperateApiChecks.Body(("name", "other"))),
            "revoke an unknown key" => ("/api/keys/revoke", OperateApiChecks.Body(("name", "unknown"))),
            _ => ("/api/keys/create", "[\"not an object\"]"),
        };

        var (status, text) = await app.PostAsync(path, body, key: key);

        status.Should().Be(HttpStatusCode.Forbidden, text);
        ApiKeyApp.Detail(text).Should().Be(scope == "operate" ? DashboardApiKeys.ByApiKey : "This API key has view scope; this needs operate.");
        await snapshot.ShouldBeUnchangedAsync(app.Memory, $"a {scope} key trying to {attempt} changes nothing");
        (await app.AccessAsync(key)).GetProperty("principal").GetString().Should().Be("apikey:script");
        (await app.AccessAsync(other)).GetProperty("principal").GetString().Should().Be("apikey:other");
    }

    [Fact]
    [Trait("Req", "INV-307")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-305")]
    public async Task OnAnOpenDevelopmentDashboard_AValidKeyStillCannotCreateOrRevoke_WhileAKeylessRequestCan()
    {
        await using var app = await ApiKeyApp.StartAsync(d => d.RequireApiKey(), "Development");
        var key = await app.CreateKeyAsync("dev-ci", "operate", by: Principal.Anonymous);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (created, createdBody) = await app.PostAsync("/api/keys/create", ApiKeyApp.CreateBody("minted", "view"), key: key);
        var (revoked, revokedBody) = await app.PostAsync("/api/keys/revoke", OperateApiChecks.Body(("name", "dev-ci")), key: key);

        (created, ApiKeyApp.Detail(createdBody)).Should().Be((HttpStatusCode.Forbidden, DashboardApiKeys.ByApiKey));
        (revoked, ApiKeyApp.Detail(revokedBody)).Should().Be((HttpStatusCode.Forbidden, DashboardApiKeys.ByApiKey));
        await snapshot.ShouldBeUnchangedAsync(app.Memory, "a key creates and revokes nothing, even where anonymous requests operate");

        var (_, anonymousAccess) = await app.GetAsync("/api/access");
        using (var access = JsonDocument.Parse(anonymousAccess))
        {
            (access.RootElement.GetProperty("principal").GetString(), access.RootElement.GetProperty("permission").GetString())
                .Should().Be(("anonymous", "operate"));
        }

        await app.CreateKeyAsync("minted", "view", by: Principal.Anonymous);
        (await app.RevokeAsync("dev-ci", Principal.Anonymous)).Should().BeTrue();
        (await app.StoredAsync()).Select(k => (k.Name, k.State, k.CreatedBy)).Should().Equal(
            ("dev-ci", ApiKeyState.Revoked, "anonymous"), ("minted", ApiKeyState.Active, "anonymous"));
    }
}
