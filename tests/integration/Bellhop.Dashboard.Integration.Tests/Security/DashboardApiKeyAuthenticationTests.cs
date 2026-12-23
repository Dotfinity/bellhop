using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A request presenting an API key: an active key before its expiry authenticates it with the key's scope as
/// "apikey:" and its name, on any endpoint, past the host's authorization middleware; every other key is refused with
/// 401, never counted or locked out; and requests without a key are judged exactly as without RequireApiKey().
/// </summary>
public sealed class DashboardApiKeyAuthenticationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-300")]
    public async Task AViewKeyNamedReports_ReadsAsApikeyReportsWithView_AndAnOperateActionIs403()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var reports = await app.CreateKeyAsync("reports", "view");

        var access = await app.AccessAsync(reports);

        access.ToString().Should().Be(
            "{\"principal\":\"apikey:reports\",\"authenticated\":true,\"permission\":\"view\",\"readOnly\":false,\"apiKeys\":true,\"byApiKey\":true}");
        foreach (var read in new[] { "/api/overview", "/api/jobs", "/api/queues", "/api/keys", "/" })
        {
            (await app.GetAsync(read, key: reports)).Status.Should().Be(HttpStatusCode.OK, read);
        }

        var (status, body) = await app.PostAsync("/api/queues/pause", OperateApiChecks.Body(("queue", "reports")), key: reports);
        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Forbidden, "This API key has view scope; this needs operate."));
        (await app.PostAsync(Probes.OperateRoute, "{}", key: reports)).Status.Should().Be(HttpStatusCode.Forbidden);
        (await app.App.WrittenAsync()).Should().Be(0);
        (await app.Memory.GetProcessingControlsAsync(Ct)).Queues.Should().BeNullOrEmpty("nothing was paused");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-310")]
    public async Task AnOperateKey_PausesAQueue_AndTheAuditLogNamesTheKey()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var ci = await app.CreateKeyAsync("ci", "operate");

        var (status, body) = await app.PostAsync("/api/queues/pause", OperateApiChecks.Body(("queue", "reports")), key: ci);

        status.Should().Be(HttpStatusCode.OK, body);
        (await app.Memory.GetProcessingControlsAsync(Ct)).Queues.Should().ContainSingle(q => q.Name == "reports" && q.IsPaused);
        var performed = app.App.Logged("DashboardActionPerformed")[^1];
        (performed.EventId.Id, performed.Value("Principal"), performed.Value("Action"), performed.Value("Target"))
            .Should().Be((3012, (object?)"\"apikey:ci\"", (object?)"pause queue", (object?)"queue \"reports\""));
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-307")]
    public async Task TheAccessSaysWhetherAKeyAuthenticatedTheRequest_NotTheNameOfASignedInUser()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var ci = await app.CreateKeyAsync("ci", "operate");
        var lookalike = new Principal("apikey:ci", "operate");

        (await app.AccessAsync(ci)).GetProperty("byApiKey").GetBoolean().Should().BeTrue();
        foreach (var user in new[] { ApiKeyApp.Operator, ApiKeyApp.Viewer, lookalike })
        {
            var (status, body) = await app.GetAsync("/api/access", user);
            status.Should().Be(HttpStatusCode.OK, body);
            using var access = JsonDocument.Parse(body);
            access.RootElement.GetProperty("byApiKey").GetBoolean().Should().BeFalse("{0} is signed in, whatever its name", user);
        }

        (await app.CreateAsync("by-lookalike", by: lookalike)).GetProperty("createdBy").GetString()
            .Should().Be("apikey:ci", "a signed-in user may manage keys, whatever its name");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    public async Task TwoKeys_EachAuthenticateWithTheirOwnScopeAndName()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var old = await app.CreateKeyAsync("deploy-2026", "view");
        var next = await app.CreateKeyAsync("deploy-2027", "operate");

        (await app.AccessAsync(old)).GetProperty("principal").GetString().Should().Be("apikey:deploy-2026");
        (await app.AccessAsync(old)).GetProperty("permission").GetString().Should().Be("view");
        (await app.AccessAsync(next)).GetProperty("principal").GetString().Should().Be("apikey:deploy-2027");
        (await app.AccessAsync(next)).GetProperty("permission").GetString().Should().Be("operate");
        (await app.PostAsync(Probes.OperateRoute, "{}", key: old)).Status.Should().Be(HttpStatusCode.Forbidden);
        (await app.PostAsync(Probes.OperateRoute, "{}", key: next)).Status.Should().Be(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("view")]
    [InlineData("operate")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-307")]
    public async Task OnEveryEndpoint_AKeyIsServedExactlyAsItsScopeAllows_AndNeverRevokesAKey(string scope)
    {
        await using var app = TestApp.Create(
            "Production", a => ApiKeyApp.Protected(a.MapBellhopDashboard(TestApp.Path)).WithOperateProbe(), DashboardAccessTests.SampleRegistrations, recordingStore: false);
        await app.StartAsync();
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app);
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app);
        var key = JsonDocument.Parse(await (await app.SendAsync(HttpMethod.Post, TestApp.Path + "/api/keys/create", ApiKeyApp.Operator,
            body: ApiKeyApp.CreateBody("script", scope))).Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("key").GetString()!;
        var endpoints = DashboardAccessTests.Classify(app.DashboardEndpoints(), routeValues, bodies);
        var level = scope == "operate" ? DashboardPermission.Operate : DashboardPermission.View;

        foreach (var endpoint in endpoints)
        {
            var before = await StoreSnapshot.TakeAsync(store);
            using var request = new HttpRequestMessage(endpoint.Method, endpoint.Path);
            if (endpoint.Method != HttpMethod.Get)
            {
                request.Content = new StringContent(endpoint.Body ?? "{}", Encoding.UTF8, "application/json");
            }

            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
            using var response = await app.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
            var because = $"a {scope} key -> {endpoint.Method} {endpoint.Path}";

            var revokes = endpoint.Path.EndsWith(DashboardAccessTests.KeyRevoke, StringComparison.Ordinal);
            var expected = level < endpoint.Needs || revokes ? HttpStatusCode.Forbidden : (HttpStatusCode)endpoint.Success;
            response.StatusCode.Should().Be(expected, because);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                await before.ShouldBeUnchangedAsync(store, $"{because}: refused, so nothing changes");
            }
        }

        (await store.AllApiKeysAsync(Ct)).Should().OnlyContain(k => k.State == ApiKeyState.Active, "no key revoked a key");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-88")]
    public async Task BehindTheHostsAuthorizationMiddleware_AKeyedScriptWithNoCookieIsServed_AndRequestsWithoutAKeyAreJudgedExactlyAsBefore()
    {
        await using var without = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy).WithOperateProbe(), recordingStore: false);
        await using var with = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy).RequireApiKey().WithOperateProbe(), recordingStore: false);
        await without.StartAsync();
        await with.StartAsync();
        var staff = new Principal("olga", TestAuth.Staff);
        var principals = new[]
        {
            Principal.Anonymous,
            new Principal("vic"),
            staff,
            Principal.Anonymous with { UnauthenticatedRoles = ["Admins"] },
        };
        var requests = new[] { (HttpMethod.Get, "/jobs/api/access"), (HttpMethod.Get, "/jobs/"), (HttpMethod.Get, "/jobs/api/overview"), (HttpMethod.Post, "/jobs" + Probes.OperateRoute) };

        foreach (var principal in principals)
        {
            foreach (var (method, path) in requests)
            {
                using var before = await without.SendAsync(method, path, principal);
                using var after = await with.SendAsync(method, path, principal);
                var because = $"{principal} -> {method} {path}";
                after.StatusCode.Should().Be(before.StatusCode, because);
                // The access says whether keys are accepted; nothing else differs.
                (await after.Content.ReadAsStringAsync(Ct)).Replace("\"apiKeys\":true", "\"apiKeys\":false", StringComparison.Ordinal)
                    .Should().Be(await before.Content.ReadAsStringAsync(Ct), because);
                after.Headers.WwwAuthenticate.ToString().Should().Be(before.Headers.WwwAuthenticate.ToString(), because);
            }
        }

        (await without.SendAsync(HttpMethod.Get, "/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an anonymous request is challenged");
        (await with.WrittenAsync()).Should().Be(await without.WrittenAsync(), "only the staff's probe was performed on each");
        with.DashboardEndpoints().Should().OnlyContain(e => e.Metadata.GetMetadata<IAllowAnonymous>() is OwnCheckAllowAnonymous, "keys reach the dashboard's own check");
        without.DashboardEndpoints().Should().OnlyContain(e => e.Metadata.GetMetadata<IAllowAnonymous>() == null);

        // A script with only its key: no cookie, no sign-in, past the host's middleware to the dashboard's check.
        var key = JsonDocument.Parse(await (await with.SendAsync(HttpMethod.Post, "/jobs/api/keys/create", staff, body: ApiKeyApp.CreateBody("script", "operate")))
            .Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("key").GetString()!;
        using var keyed = new HttpRequestMessage(HttpMethod.Post, "/jobs" + Probes.OperateRoute) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        keyed.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
        (await with.Client.SendAsync(keyed, Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await with.WrittenAsync()).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_AnAnonymousActionWithoutAKey_IsStillChallenged_AsWithoutApiKeys()
    {
        await using var without = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.StaffPolicy).ReadOnly().WithOperateProbe(), recordingStore: false);
        await using var with = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.StaffPolicy).RequireApiKey().ReadOnly().WithOperateProbe(), recordingStore: false);
        await without.StartAsync();
        await with.StartAsync();

        using var before = await without.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        using var after = await with.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);

        before.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the host's middleware challenges an anonymous request first");
        after.StatusCode.Should().Be(
            before.StatusCode,
            "RequireApiKey() closes nothing and opens nothing: a request without a key is challenged as before, not told the dashboard is read-only");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_AnAnonymousActionWithoutAKey_ThatTheRequirementPasses_IsRefusedAsReadOnly_AsWithoutApiKeys()
    {
        await using var without = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.AnyonePolicy).ReadOnly().WithOperateProbe(), recordingStore: false);
        await using var with = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.AnyonePolicy).RequireApiKey().ReadOnly().WithOperateProbe(), recordingStore: false);
        await without.StartAsync();
        await with.StartAsync();

        using var before = await without.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        using var after = await with.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);

        before.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the host's middleware passes the request, and the dashboard is read-only");
        ApiKeyApp.Detail(await before.Content.ReadAsStringAsync(Ct)).Should().Be(MappedDashboard.ReadOnlyRefusal);
        after.StatusCode.Should().Be(before.StatusCode, "a request without a key is judged as without RequireApiKey(), not challenged");
        (await after.Content.ReadAsStringAsync(Ct)).Should().Be(await before.Content.ReadAsStringAsync(Ct));
        after.Headers.WwwAuthenticate.Should().BeEmpty();
        (await with.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "INV-301")]
    public async Task WithOnlyTheHostsFallbackPolicy_RequestsWithoutAKeyAreStillJudgedByIt_WithApiKeysOn()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey().WithOperateProbe(),
            services: (s, _) => s.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireClaim(TestAuth.ClaimType, TestAuth.Staff).Build()),
            recordingStore: false);
        await app.StartAsync();
        var staff = new Principal("olga", TestAuth.Staff);

        (await app.GetAsync("/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.GetAsync("/jobs/api/access", new Principal("vic"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", staff))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, staff)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
        app.Logged("DashboardProtectedOnlyByFallbackPolicy").Should().ContainSingle();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-342")]
    public async Task RequestsWithoutAKey_KeepWhatTheDashboardGrantsAnonymousRequests_WithApiKeysOn(string environment)
    {
        var development = environment == "Development";
        await using var app = await ApiKeyApp.StartAsync(d => development ? d.RequireApiKey() : d.AllowAnonymous().RequireApiKey(), environment);

        var access = await Json.ReadAsync((await app.App.GetAsync(TestApp.Path + "/api/access")));
        var probe = (await app.PostAsync(Probes.OperateRoute, "{}")).Status;

        (access.GetProperty("permission").GetString(), access.GetProperty("authenticated").GetBoolean(), access.GetProperty("apiKeys").GetBoolean())
            .Should().Be(((string?)(development ? "operate" : "view"), false, true));
        access.GetProperty("principal").ToString().Should().Be(development ? "anonymous" : "");
        probe.Should().Be(development ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden);
    }

    public static TheoryData<string> RefusedKeys =>
    [
        "revoked", "marked expired", "past its expiry, not marked", "never stored", "random, of the key's form",
        "a stored key in capitals", "a stored key with a digit more", "a stored key in two header values", "a stored key and another in one value",
        "a bearer token", "not ASCII",
    ];

    [Theory]
    [MemberData(nameof(RefusedKeys))]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-305")]
    public async Task AKeyThatIsNotActiveAndUnexpired_Is401_ForAPageAJsonReadAndAnOperateAction(string refused)
    {
        await using var app = await ApiKeyApp.StartAsync();
        var revoked = await app.CreateKeyAsync("revoked", "operate");
        (await app.RevokeAsync("revoked")).Should().BeTrue();
        var marked = await app.CreateKeyAsync("marked", "operate", ApiKeyApp.Text(OverviewApp.Start.AddMinutes(1)));
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        (await app.ListedStateAsync("marked")).Should().Be("expired");
        var past = await app.CreateKeyAsync("past", "operate", ApiKeyApp.Text(app.Clock.GetUtcNow().AddMinutes(1)));
        var valid = await app.CreateKeyAsync("valid", "operate", DashboardApiKeys.NeverExpires);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var randomBytes = new byte[32];
        new Random(refused.Length).NextBytes(randomBytes);
        string[] values = refused switch
        {
            "revoked" => [revoked],
            "marked expired" => [marked],
            "past its expiry, not marked" => [past],
            "never stored" => [ApiKeyText.Generate()],
            "random, of the key's form" => ["bellhop_" + Convert.ToHexStringLower(randomBytes)],
            "a stored key in capitals" => [valid.ToUpperInvariant()],
            "a stored key with a digit more" => [valid + "0"],
            "a stored key in two header values" => [valid, valid],
            "a stored key and another in one value" => [$"{valid}, {revoked}"],
            "a bearer token" => ["Bearer " + valid],
            _ => [valid[..^1] + (char)0x00E9],
        };
        var checksStore = refused is "revoked" or "marked expired" or "past its expiry, not marked" or "never stored" or "random, of the key's form";
        var lookups = app.Store.ApiKeyLookups;
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/"), (HttpMethod.Get, "/api/overview"), (HttpMethod.Post, Probes.OperateRoute) })
        {
            using var request = new HttpRequestMessage(method, ApiKeyApp.Path + path);
            if (method == HttpMethod.Post)
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            foreach (var value in values)
            {
                request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, value);
            }

            // Signed in as the operator too: the key alone decides, so a valid sign-in never rescues a refused key.
            ApiKeyApp.Operator.Apply(request);
            using var response = await app.App.Client.SendAsync(request, Ct);

            var body = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} {1} with a key {2}", method, path, refused);
            ApiKeyApp.Detail(body).Should().Be(checksStore ? MappedDashboard.ApiKeyNotValid : MappedDashboard.ApiKeyNotInForm);
        }

        (await app.App.WrittenAsync()).Should().Be(0);
        app.Store.ApiKeyLookups.Should().Be(checksStore ? lookups + 3 : lookups, "a value not of the key's form never reaches the store");
        await snapshot.ShouldBeUnchangedAsync(app.Memory, "a refused key changes nothing");
        (await app.AccessAsync(valid)).GetProperty("principal").GetString().Should().Be("apikey:valid", "the valid key alone still authenticates");
    }

    [Fact]
    [Trait("Req", "INV-308")]
    [Trait("Req", "NFR-41")]
    public async Task EveryRefusedKey_GetsTheSameAnswer_AndOnlyTheDebugLogSaysWhy_NamingAKeyByItsNameAlone()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var revoked = await app.CreateKeyAsync("revoked", "view");
        await app.RevokeAsync("revoked");
        var expired = await app.CreateKeyAsync("expired", "view", ApiKeyApp.Text(OverviewApp.Start.AddMinutes(1)));
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var past = await app.CreateKeyAsync("past", "view", ApiKeyApp.Text(app.Clock.GetUtcNow().AddMinutes(1)));
        await app.ListAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var unknown = ApiKeyText.Generate();

        var answers = new List<string>();
        foreach (var key in new[] { revoked, expired, past, unknown })
        {
            var (status, body) = await app.GetAsync("/api/access", key: key);
            status.Should().Be(HttpStatusCode.Unauthorized);
            answers.Add(body);
        }

        answers.Distinct().Should().ContainSingle("an answer never tells which keys exist");
        var refusals = app.App.Logged("DashboardRequestRefused");
        refusals.Select(e => (e.Level, e.Value("StatusCode"), e.Value("Reason"))).Should().Equal(
            (LogLevel.Debug, (object?)401, (object?)"the API key \"revoked\" is revoked"),
            (LogLevel.Debug, 401, "the API key \"expired\" is expired"),
            (LogLevel.Debug, 401, "the API key \"past\" is past its expiry"),
            (LogLevel.Debug, 401, "the API key is unknown"));
        foreach (var key in new[] { revoked, expired, past, unknown })
        {
            app.App.Logs.Entries.Should().NotContain(e => ApiKeySecrets.Text(e).Contains(key, StringComparison.Ordinal))
                .And.NotContain(e => ApiKeySecrets.Text(e).Contains(ApiKeySecrets.Hash(key), StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Req", "INV-308")]
    public async Task ManyRefusedKeysFromOneClient_ThenAValidKey_IsAuthenticated_NothingIsLockedOut()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var valid = await app.CreateKeyAsync("ci", "operate");

        for (var i = 0; i < 200; i++)
        {
            (await app.GetAsync("/api/access", key: ApiKeyText.Generate())).Status.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await app.PostAsync(Probes.OperateRoute, "{}", key: valid)).Status.Should().Be(HttpStatusCode.NoContent, "refused keys are not counted");
        (await app.AccessAsync(valid)).GetProperty("principal").GetString().Should().Be("apikey:ci");
        (await Json.ReadAsync((await app.App.GetAsync(TestApp.Path + "/api/access", ApiKeyApp.Operator)))).GetProperty("permission").GetString()
            .Should().Be("operate", "nor do they lock out the client's signed-in requests");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-305")]
    public async Task WhereRequireApiKeyIsOff_APresentedKeyIs401_EvenAValidOne_WhileRequestsWithoutAKeyAreServed(string environment)
    {
        await using var app = await ApiKeyApp.StartAsync(
            environment == "Development" ? d => d : d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy), environment);
        var key = await app.SeedKeyAsync("left-over", ApiKeyScope.Operate);
        var lookups = app.Store.ApiKeyLookups;

        var (status, body) = await app.GetAsync("/api/access", ApiKeyApp.Operator, key);
        var (probe, _) = await app.PostAsync(Probes.OperateRoute, "{}", key: key);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Unauthorized, MappedDashboard.ApiKeysNotAccepted));
        probe.Should().Be(HttpStatusCode.Unauthorized, "a script that means to use a key never runs as anonymous instead");
        app.Store.ApiKeyLookups.Should().Be(lookups);
        (await app.App.WrittenAsync()).Should().Be(0);
        (await app.GetAsync("/api/access", ApiKeyApp.Operator)).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    [Trait("Req", "INV-308")]
    public async Task AStoreThatMatchesLoosely_OrAnswersAScopeThisDashboardDoesNotKnow_LetsNoKeyIn()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("ci", "operate");
        var other = ApiKeySecrets.Hash(ApiKeyText.Generate());

        app.Store.ChangeApiKey = r => new ApiKeyInfo
        {
            Name = r.Name, Scope = r.Scope, KeyHash = other, CreatedBy = r.CreatedBy, Dashboard = r.Dashboard, CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, State = r.State,
        };
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "the record's hash is another key's");

        app.Store.ChangeApiKey = r => new ApiKeyInfo
        {
            Name = r.Name, Scope = (ApiKeyScope)7, KeyHash = r.KeyHash, CreatedBy = r.CreatedBy, Dashboard = r.Dashboard, CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, State = r.State,
        };
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "a scope from a newer version grants nothing");

        app.Store.ChangeApiKey = r => new ApiKeyInfo
        {
            Name = r.Name, Scope = r.Scope, KeyHash = r.KeyHash, CreatedBy = r.CreatedBy, Dashboard = r.Dashboard, CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, State = (ApiKeyState)9,
        };
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "a state from a newer version is not active");

        app.App.Logged("DashboardRequestRefused").Select(e => e.Value("Reason")).Should().Equal(
            "the store returned the API key \"ci\", whose hash is not the presented key's",
            "the API key \"ci\" has a scope this dashboard does not know",
            "the API key \"ci\" is expired");
        app.Store.ChangeApiKey = null;
        (await app.AccessAsync(key)).GetProperty("permission").GetString().Should().Be("operate");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    public async Task WhenTheStoreCannotBeRead_AKeyedRequestIs503_NeverServed_AndTheReadFailureIsLogged()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("ci", "operate");
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        app.Store.ApiKeyFailure = failure;

        var (status, body) = await app.PostAsync(Probes.OperateRoute, "{}", key: key);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.ServiceUnavailable, "The store could not be read."));
        (await app.App.WrittenAsync()).Should().Be(0);
        var logged = app.App.Logged("DashboardJobsReadFailed").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Exception).Should().Be((3008, (Exception?)failure));

        app.Store.ApiKeyFailure = null;
        (await app.PostAsync(Probes.OperateRoute, "{}", key: key)).Status.Should().Be(HttpStatusCode.NoContent);
        app.App.Logged("DashboardJobsReadRecovered").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    public async Task WhileTheNodeIsNotRunning_AKeyedRequestIs503_WithoutReadingTheStore()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("ci", "operate");
        var lookups = app.Store.ApiKeyLookups;
        app.App.App.Services.GetRequiredService<NodeStore>().StartFailed();

        var (status, body) = await app.GetAsync("/api/access", key: key);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.ServiceUnavailable, DashboardStoreReads.NotRunning));
        app.Store.ApiKeyLookups.Should().Be(lookups);
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task AnOperateKey_IsStillRefusedAnActionFromAnotherSite_OrOnAReadOnlyDashboard_ButReads()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await using var readOnly = await ApiKeyApp.StartAsync(d => ApiKeyApp.Protected(d).ReadOnly(), shared: app);
        var key = await app.CreateKeyAsync("ci", "operate");

        var (crossSite, crossSiteBody) = await app.SendAsync(HttpMethod.Post, Probes.OperateRoute, key: key, headers: ("Sec-Fetch-Site", "cross-site"));
        var (read, _) = await app.SendAsync(HttpMethod.Get, "/api/overview", key: key, headers: ("Sec-Fetch-Site", "cross-site"));
        var (refused, refusedBody) = await readOnly.PostAsync(Probes.OperateRoute, "{}", key: key);
        var access = await readOnly.AccessAsync(key);

        (crossSite, ApiKeyApp.Detail(crossSiteBody)).Should().Be((HttpStatusCode.Forbidden, "The dashboard refuses operate actions sent from another site."));
        read.Should().Be(HttpStatusCode.OK);
        (refused, ApiKeyApp.Detail(refusedBody)).Should().Be((HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal));
        (access.GetProperty("permission").GetString(), access.GetProperty("readOnly").GetBoolean()).Should().Be(("operate", true));
        (await app.App.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-338")]
    public async Task EveryKeyedRequest_ReadsTheStore_SoNothingIsCached()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("ci", "operate");
        var lookups = app.Store.ApiKeyLookups;

        for (var i = 0; i < 5; i++)
        {
            (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.OK);
        }

        app.Store.ApiKeyLookups.Should().Be(lookups + 5);
        (await app.Memory.RevokeApiKeyAsync("ci", Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked);
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "a revoke made past the dashboard holds at once");
    }
}
