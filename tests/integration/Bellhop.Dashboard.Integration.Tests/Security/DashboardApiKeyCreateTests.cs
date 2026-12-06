using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Creating a dashboard API key over the JSON API: the key is shown once and only its hash is stored with the name,
/// scope, creator and expiry, 90 days by default or never; the request needs operate permission on a dashboard that
/// accepts keys, and every refusal stores nothing and shows no key.
/// </summary>
public sealed class DashboardApiKeyCreateTests
{
    private const string _create = "/api/keys/create";

    /// <summary>Recognisable in a value a request sends, so a test can show no answer quotes it.</summary>
    private const string _sent = "qx7";

    private static readonly DateTimeOffset _start = OverviewApp.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("view", ApiKeyScope.View)]
    [InlineData("operate", ApiKeyScope.Operate)]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "NFR-62")]
    public async Task Create_WithEachScope_ShowsTheKey_AndStoresOnlyItsHash_WithNameScopeCreatorAndExpiry(string scope, ApiKeyScope stored)
    {
        await using var app = await ApiKeyApp.StartAsync();
        var name = $"reports-{scope}";

        var created = await app.CreateAsync(name, scope);

        var key = created.GetProperty("key").GetString()!;
        key.Should().MatchRegex("^bellhop_[0-9a-f]{64}$");
        created.EnumerateObject().Select(p => p.Name).Should().Equal("key", "name", "scope", "state", "createdBy", "createdAt", "expiresAt");
        (created.GetProperty("name").GetString(), created.GetProperty("scope").GetString(), created.GetProperty("state").GetString(), created.GetProperty("createdBy").GetString())
            .Should().Be((name, scope, "active", "olga"));
        created.GetProperty("createdAt").GetDateTimeOffset().Should().Be(_start);
        var expiresAt = created.GetProperty("expiresAt").GetDateTimeOffset();
        (expiresAt, expiresAt.Offset).Should().Be((_start.AddDays(90), TimeSpan.Zero));

        var record = (await app.StoredAsync()).Should().ContainSingle().Subject;
        (record.Name, record.Scope, record.State, record.CreatedBy, record.CreatedAt, record.ExpiresAt)
            .Should().Be((name, stored, ApiKeyState.Active, "olga", _start, (DateTimeOffset?)_start.AddDays(90)));
        record.KeyHash.Should().Be(ApiKeySecrets.Hash(key), "the store keeps the SHA-256 of the key's text");
        JsonSerializer.Serialize(record).Should().NotContain(key).And.NotContain(key["bellhop_".Length..], "no field of the record holds the key");

        var access = await app.AccessAsync(key);
        (access.GetProperty("principal").GetString(), access.GetProperty("permission").GetString(), access.GetProperty("authenticated").GetBoolean())
            .Should().Be(($"apikey:{name}", scope, true), "the key authenticates at once with its scope");

        var performed = app.App.Logged("DashboardActionPerformed").Should().ContainSingle().Subject;
        (performed.EventId.Id, performed.Level, performed.Value("Principal"), performed.Value("Action"), performed.Value("Target"), performed.Value("Result"))
            .Should().Be((3012, LogLevel.Information, (object?)"\"olga\"", (object?)"create API key", (object?)$"API key \"{name}\"",
                (object?)$"created with {scope} scope, expiring 2027-02-08T09:00:00.0000000Z"));
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "NFR-41")]
    public async Task OnceCreated_TheKeyAppearsInNoLaterResponse_NorInAnyLogLine()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app.App);
        await DashboardAccessTests.StoreSampleRecurringJobAsync(app.App.App.Services.GetRequiredService<IJobStore>());
        var key = await app.CreateKeyAsync("reports", "view");
        var hash = ApiKeySecrets.Hash(key);
        ApiKeySecrets.Find(key).Should().NotBeEmpty("the client's scan learned the key from the create answer, so it scans every later answer for it");
        var reads =DashboardAccessTests.Classify(app.App.DashboardEndpoints(), routeValues)
            .Where(e => e.Method == HttpMethod.Get)
            .Select(e => e.Path)
            .ToList();
        reads.Should().Contain([ApiKeyApp.Path + "/api/keys", ApiKeyApp.Path + "/api/access"], "the key list and the access are read")
            .And.Contain(p => p.TrimEnd('/') == ApiKeyApp.Path, "and the page");

        // Each read as the operator, then as the key itself, and the page reloaded.
        foreach (var path in reads.Concat(reads))
        {
            var shown = ResponseTexts.Of(await app.App.ShownAsync(path, ApiKeyApp.Operator));
            shown.Should().NotContain(key, "GET {0} never shows the key", path).And.NotContain(hash, "nor its hash");
        }

        foreach (var path in reads.Where(p => !p.EndsWith("/events", StringComparison.Ordinal)))
        {
            var (status, body) = await app.SendAsync(HttpMethod.Get, path[ApiKeyApp.Path.Length..], key: key);
            status.Should().Be(HttpStatusCode.OK, path);
            ResponseTexts.Of(body).Should().NotContain(key, "GET {0} with the key never shows it", path).And.NotContain(hash);
        }

        app.App.Logs.Entries.Should().Contain(e => e.EventId.Id == 3012, "the creation's audit entry is among the lines scanned");
        app.App.Logs.Entries.Should().AllSatisfy(e =>
            ApiKeySecrets.Text(e).Should().NotContain(key, "no log entry holds the key ({0})", e.EventId.Name).And.NotContain(hash, "nor its hash"));
    }

    [Fact]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    public async Task AKeyCreatedWithoutAnExpiry_Authenticates1SecondBefore90Days_AndIs401From90Days()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("default-expiry", "operate");
        var expiry = _start.AddDays(90);

        app.Clock.Advance(expiry - TimeSpan.FromSeconds(1) - app.Clock.GetUtcNow());
        (await app.PostAsync(Probes.OperateRoute, "{}", key: key)).Status.Should().Be(HttpStatusCode.NoContent, "one second before its expiry");

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "at its expiry");

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var (status, body) = await app.PostAsync(Probes.OperateRoute, "{}", key: key);
        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Unauthorized, MappedDashboard.ApiKeyNotValid), "one second after it");
        (await app.App.WrittenAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-305")]
    public async Task AKeyThatNeverExpires_HasNoExpiry_AuthenticatesFarPast90Days_AndIsNeverMarkedExpired()
    {
        await using var app = await ApiKeyApp.StartAsync();

        var created = await app.CreateAsync("forever", "view", DashboardApiKeys.NeverExpires);

        created.GetProperty("expiresAt").ValueKind.Should().Be(JsonValueKind.Null);
        (await app.StoredAsync()).Single().ExpiresAt.Should().BeNull();
        app.App.Logged("DashboardActionPerformed").Single().Value("Result").Should().Be("created with view scope, never expiring");
        var key = created.GetProperty("key").GetString()!;
        foreach (var days in new[] { 91, 365, 3650 })
        {
            app.Clock.Advance(_start.AddDays(days) - app.Clock.GetUtcNow());
            (await app.AccessAsync(key)).GetProperty("principal").GetString().Should().Be("apikey:forever", "{0} days on", days);
            (await app.ListedStateAsync("forever")).Should().Be("active", "reading the list marks expired keys, never this one");
            (await app.Memory.ExpireApiKeysAsync(app.Clock.GetUtcNow(), Ct)).Should().Be(0);
        }

        (await app.StoredAsync()).Single().State.Should().Be(ApiKeyState.Active);
    }

    public static TheoryData<string, DateTimeOffset> GivenExpiries => new()
    {
        { "2026-11-11T08:30:00Z", new(2026, 11, 11, 8, 30, 0, TimeSpan.Zero) },
        { "2026-11-11T10:30:00+02:00", new(2026, 11, 11, 8, 30, 0, TimeSpan.Zero) },
        { "2026-11-11T08:30:00.25Z", new DateTimeOffset(2026, 11, 11, 8, 30, 0, TimeSpan.Zero).AddMilliseconds(250) },
        { "2027-11-10T09:00:00Z", new(2027, 11, 10, 9, 0, 0, TimeSpan.Zero) },
    };

    [Theory]
    [MemberData(nameof(GivenExpiries))]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-308")]
    public async Task AKeyCreatedWithAnExpiry_ExpiresThen_NotAfter90Days(string given, DateTimeOffset expiry)
    {
        await using var app = await ApiKeyApp.StartAsync();

        var created = await app.CreateAsync("given-expiry", "view", given);

        created.GetProperty("expiresAt").GetDateTimeOffset().Should().Be(expiry);
        var stored = (await app.StoredAsync()).Single().ExpiresAt!.Value;
        (stored, stored.Offset).Should().Be((expiry, TimeSpan.Zero), "kept in UTC");
        var key = created.GetProperty("key").GetString()!;
        app.Clock.Advance(expiry - TimeSpan.FromTicks(1) - app.Clock.GetUtcNow());
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.OK, "just before its expiry");
        app.Clock.Advance(TimeSpan.FromTicks(1));
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized, "at its expiry");
    }

    public static TheoryData<string, string, string> RefusedBodies => new()
    {
        { "no name", OperateApiChecks.Body(("scope", "view")), "no name" },
        { "a null name", OperateApiChecks.Body(("name", null), ("scope", "view")), "no name" },
        { "an empty name", OperateApiChecks.Body(("name", ""), ("scope", "view")), "1 to 64 characters" },
        { "an uppercase name", OperateApiChecks.Body(("name", $"Reports-{_sent}"), ("scope", "view")), "lowercase" },
        { "a name starting with a dash", OperateApiChecks.Body(("name", $"-{_sent}"), ("scope", "view")), "starts with" },
        { "a name too long", OperateApiChecks.Body(("name", string.Concat(Enumerable.Repeat(_sent, 22))), ("scope", "view")), "1 to 64 characters" },
        { "a name with a space", OperateApiChecks.Body(("name", $"{_sent} key"), ("scope", "view")), "only lowercase" },
        { "a name with a colon", OperateApiChecks.Body(("name", $"apikey:{_sent}"), ("scope", "view")), "only lowercase" },
        { "no scope", OperateApiChecks.Body(("name", _sent)), "no scope" },
        { "a scope in another case", OperateApiChecks.Body(("name", _sent), ("scope", "View")), "neither view nor operate" },
        { "another scope", OperateApiChecks.Body(("name", _sent), ("scope", $"admin{_sent}")), "neither view nor operate" },
        { "a scope that is a number", $"{{\"name\":\"{_sent}\",\"scope\":1}}", "scope is not a string" },
        { "an expiry in the past", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "2026-11-10T08:59:59Z")), "not later than now" },
        { "an expiry of now", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "2026-11-10T10:00:00+01:00")), "not later than now" },
        { "never in another case", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "Never")), "neither never nor" },
        { "an expiry without its offset", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "2027-01-01T00:00:00")), "neither never nor" },
        { "a date only", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "2027-01-01")), "neither never nor" },
        { "a duration", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "P1D")), "neither never nor" },
        { "an empty expiry", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("expiresAt", "")), "neither never nor" },
        { "an unknown property", OperateApiChecks.Body(("name", _sent), ("scope", "view"), ("keyHash", new string('a', 64))), "takes only" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "INV-301")]
    public async Task ABodyTheCreateCannotUse_Is400NamingWhatIsWrong_WithoutQuotingIt_AndStoresNothing(string refused, string body, string names)
    {
        await using var app = await ApiKeyApp.StartAsync();
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (status, text) = await app.PostAsync(_create, body, ApiKeyApp.Operator);

        status.Should().Be(HttpStatusCode.BadRequest, "{0}: {1}", refused, text);
        var detail = ApiKeyApp.Detail(text);
        detail.Should().Contain(names, refused).And.NotContain(_sent, "the answer never quotes what was sent ({0})", refused);
        detail.Should().NotContain("2026-11-10").And.NotContain("2027-01-01");
        text.Should().NotContain("bellhop_", "no key is shown ({0})", refused);
        await snapshot.ShouldBeUnchangedAsync(app.Memory, $"{refused} stores nothing");
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-308")]
    public async Task AReusedName_Is409_WhetherItsKeyIsActiveRevokedOrExpired_AndStoresNothing()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("active", "operate");
        await app.CreateKeyAsync("revoked", "view");
        (await app.RevokeAsync("revoked")).Should().BeTrue();
        await app.CreateKeyAsync("expired", "view", ApiKeyApp.Text(_start.AddHours(1)));
        app.Clock.Advance(TimeSpan.FromHours(2));
        (await app.ListedStateAsync("expired")).Should().Be("expired");
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var name in new[] { "active", "revoked", "expired" })
        {
            var (status, body) = await app.PostAsync(_create, ApiKeyApp.CreateBody(name, "operate", DashboardApiKeys.NeverExpires), ApiKeyApp.Operator);

            (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Conflict, DashboardApiKeys.NameTaken), name);
            body.Should().NotContain("bellhop_", "no key is shown for a name that is taken");
        }

        await snapshot.ShouldBeUnchangedAsync(app.Memory, "a taken name stores nothing, and the holder keeps its state");
        app.App.Logged("DashboardActionRejected").Select(e => (e.Value("Target"), e.Value("Rejection"))).Should().Equal(
            ((object?)"API key \"active\"", (object?)"NameTaken"), ("API key \"revoked\"", "NameTaken"), ("API key \"expired\"", "NameTaken"));
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-305")]
    public async Task WhereRequireApiKeyIsOff_Create_Is409_AndStoresNothing_ThoughTheListAnswers()
    {
        await using var app = await ApiKeyApp.StartAsync(d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));

        var (status, body) = await app.PostAsync(_create, ApiKeyApp.CreateBody("script", "view"), ApiKeyApp.Operator);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Conflict, DashboardApiKeys.NotAccepted));
        (await app.StoredAsync()).Should().BeEmpty();
        var (listed, list) = await app.GetAsync("/api/keys", ApiKeyApp.Viewer);
        listed.Should().Be(HttpStatusCode.OK);
        list.Should().Be("{\"apiKeys\":false,\"keys\":[],\"next\":null}");
        var (_, access) = await app.GetAsync("/api/access", ApiKeyApp.Operator);
        JsonDocument.Parse(access).RootElement.GetProperty("apiKeys").GetBoolean().Should().BeFalse();
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("NotEnabled");
    }

    public static TheoryData<string> Refusals => ["a viewer", "an anonymous request", "a read-only dashboard", "another site", "a body that is not JSON", "a body too large"];

    [Theory]
    [MemberData(nameof(Refusals))]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task Create_IsRefused_ForAViewerAnAnonymousRequestAReadOnlyDashboardAnotherSiteOrABadBody_AndStoresNothing(string refusal)
    {
        await using var app = await ApiKeyApp.StartAsync(refusal == "a read-only dashboard" ? d => ApiKeyApp.Protected(d).ReadOnly() : null);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiKeyApp.Path + _create);
        var body = ApiKeyApp.CreateBody("refused", "operate");
        request.Content = refusal switch
        {
            "a body that is not JSON" => new StringContent(body, Encoding.UTF8, "text/plain"),
            "a body too large" => new StringContent(body + new string(' ', 16 * 1024), Encoding.UTF8, "application/json"),
            _ => new StringContent(body, Encoding.UTF8, "application/json"),
        };
        (refusal switch
        {
            "a viewer" => ApiKeyApp.Viewer,
            "an anonymous request" => Principal.Anonymous,
            _ => ApiKeyApp.Operator,
        }).Apply(request);
        if (refusal == "another site")
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        }

        using var response = await app.App.Client.SendAsync(request, Ct);

        var expected = refusal switch
        {
            "an anonymous request" => (HttpStatusCode.Unauthorized, (string?)null),
            "a viewer" => (HttpStatusCode.Forbidden, "This request has view permission; this needs operate."),
            "a read-only dashboard" => (HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal),
            "another site" => (HttpStatusCode.Forbidden, "The dashboard refuses operate actions sent from another site."),
            "a body that is not JSON" => (HttpStatusCode.UnsupportedMediaType, (string?)null),
            _ => (HttpStatusCode.RequestEntityTooLarge, "The body is larger than 16 KiB, the most an action takes."),
        };
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(expected.Item1, text);
        if (expected.Item2 is { } detail)
        {
            ApiKeyApp.Detail(text).Should().Be(detail);
        }

        text.Should().NotContain("bellhop_");
        await snapshot.ShouldBeUnchangedAsync(app.Memory, $"a create refused for {refusal} stores nothing");
        (await app.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "INV-307")]
    public async Task OnAnOpenDevelopmentDashboard_AnAnonymousRequestCreatesAKey_AsTheCreatorAnonymous()
    {
        await using var app = await ApiKeyApp.StartAsync(d => d.RequireApiKey(), "Development");

        var created = await app.CreateAsync("dev-script", "operate", by: Principal.Anonymous);

        created.GetProperty("createdBy").GetString().Should().Be("anonymous");
        (await app.StoredAsync()).Single().CreatedBy.Should().Be("anonymous");
        (await app.AccessAsync(created.GetProperty("key").GetString()!)).GetProperty("principal").GetString().Should().Be("apikey:dev-script");
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    public async Task APrincipalNameTooLongToKeepAsTheCreator_Is400_AndStoresNothing()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var longName = new Principal(new string('o', NewApiKey.MaxCreatedByLength + 1), "operate");

        var (status, body) = await app.PostAsync(_create, ApiKeyApp.CreateBody("long-creator", "view"), longName);

        (status, ApiKeyApp.Detail(body)).Should().Match<(HttpStatusCode, string)>(r =>
            r.Item1 == HttpStatusCode.BadRequest && r.Item2.StartsWith("This request's principal name cannot be kept as the key's creator.", StringComparison.Ordinal));
        (await app.StoredAsync()).Should().BeEmpty();
        (await app.CreateAsync("long-enough", "view", by: new Principal(new string('o', NewApiKey.MaxCreatedByLength), "operate")))
            .GetProperty("createdBy").GetString().Should().HaveLength(NewApiKey.MaxCreatedByLength);
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "NFR-41")]
    public async Task AStoreThatFailsTheCreate_Is503_AndTheKeyGeneratedIsNeverShownOrLogged()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        app.Store.ApiKeyFailure = failure;

        var (status, body) = await app.PostAsync(_create, ApiKeyApp.CreateBody("unlucky", "operate"), ApiKeyApp.Operator);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.ServiceUnavailable, "The action failed; it may or may not have been made. See the server's log."));
        body.Should().NotContain("bellhop_").And.NotContain("db-host-7");
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Exception, failed.Value("Target")).Should().Be((3014, (Exception?)failure, (object?)"API key \"unlucky\""));
        app.App.Logs.Entries.Should().NotContain(e => ApiKeySecrets.Text(e).Contains("bellhop_", StringComparison.Ordinal), "no log entry holds a key");
        app.Store.ApiKeyFailure = null;
        (await app.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    public async Task EachCreate_ShowsANewKey_AndTwoKeysNeverShareAHash()
    {
        await using var app = await ApiKeyApp.StartAsync();

        var keys = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            keys.Add(await app.CreateKeyAsync(string.Create(CultureInfo.InvariantCulture, $"key-{i:D2}"), i % 2 == 0 ? "view" : "operate"));
        }

        keys.Should().OnlyHaveUniqueItems();
        (await app.StoredAsync()).Select(k => k.KeyHash).Should().Equal(keys.Select(ApiKeySecrets.Hash), "listed by name, each with its own key's hash");
    }
}
