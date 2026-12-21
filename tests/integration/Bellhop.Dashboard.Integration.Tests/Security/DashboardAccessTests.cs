using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The access rules over every endpoint the dashboard maps: generated principals against each way of protecting the
/// dashboard, with ReadOnly() on and off, observing the response and the store.
/// </summary>
public sealed class DashboardAccessTests
{
    private const int _principalsPerSetup = 40;
    private const string _support = "Support";
    private const string _admins = "Admins";

    private static readonly (string Index, string Value) _probeEntry = (Probes.Index, Probes.Value);

    /// <summary>Each setup with ReadOnly() off and on, and RequireApiKey() on for one of the two, so each setup runs with and without it.</summary>
    public static TheoryData<string, bool, bool> Setups()
    {
        var data = new TheoryData<string, bool, bool>();
        for (var i = 0; i < Setup.All.Length; i++)
        {
            data.Add(Setup.All[i].Name, false, i % 2 == 1);
            data.Add(Setup.All[i].Name, true, i % 2 == 0);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    [Trait("Req", "REQ-302")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-342")]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "NFR-41")]
    public async Task EveryEndpoint_ServesExactlyWhatThePermissionAllows(string setupName, bool readOnly, bool apiKeys)
    {
        var setup = Setup.All.Single(s => s.Name == setupName);
        await using var app = TestApp.Create(setup.Environment, a =>
        {
            var dashboard = setup.Map(a.MapBellhopDashboard(TestApp.Path)).WithOperateProbe();
            dashboard = apiKeys ? dashboard.RequireApiKey() : dashboard;
            return readOnly ? dashboard.ReadOnly() : dashboard;
        }, SampleRegistrations, recordingStore: false);
        await app.StartAsync();

        var routeValues = await SampleRouteValuesAsync(app);
        var bodies = await SampleBodiesAsync(app);

        // Creating a key, which Classify leaves out, with a new name each time; RequireApiKey() off, it is served with 409.
        var endpoints = Classify(app.DashboardEndpoints(), routeValues, bodies);
        endpoints.Add(new ClassifiedEndpoint(
            HttpMethod.Post, TestApp.Path + KeyCreate, DashboardPermission.Operate, "", apiKeys ? StatusCodes.Status200OK : StatusCodes.Status409Conflict));
        var created = 0;
        endpoints.Should().Contain(e => e.Needs == DashboardPermission.Operate).And.Contain(e => e.Needs == DashboardPermission.View);
        endpoints.Select(e => e.Path).Should().Contain(
            [TestApp.Path + "/api/jobs", $"{TestApp.Path}/api/jobs/{routeValues[DashboardJobs.IdParameter]}"],
            "the jobs list and a stored job's detail are in the run");
        endpoints.Select(e => e.Path).Should().Contain(bodies.Keys, "every action of the recurring, dead letters and queues pages is in the run");
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var snapshot = await StoreSnapshot.TakeAsync(store, _probeEntry);

        // Seeded, so a failure repeats.
        var random = new Random((Array.IndexOf(Setup.All, setup) * 2) + (readOnly ? 1 : 0));
        foreach (var principal in Principals(random).Take(_principalsPerSetup))
        {
            var level = setup.Level(principal);
            foreach (var endpoint in endpoints)
            {
                var body = endpoint.Path.EndsWith(KeyCreate, StringComparison.Ordinal)
                    ? OperateApiChecks.Body(("name", $"run-key-{++created}"), ("scope", created % 2 == 0 ? "view" : "operate"))
                    : endpoint.Body;

                // Disposed, so a stream the endpoint opened ends rather than staying open for the rest of the run.
                using var response = await app.SendAsync(endpoint.Method, endpoint.Path, principal, body: body);
                var after = await StoreSnapshot.TakeAsync(store, _probeEntry);
                var status = (int)response.StatusCode;
                var served = status is >= 200 and < 300 || status == endpoint.Success;
                var because = $"{setup.Name}{(readOnly ? " read-only" : "")}: {principal} -> {endpoint.Method} {endpoint.Path} answered {status}";
                var expected = setup.Expected(principal, endpoint.Needs, readOnly);

                status.Should().Be(expected == Setup.Served ? endpoint.Success : expected, because);

                // Served only with the permission it needs, and an operate action changes the store only then.
                if (served)
                {
                    ((int)level).Should().BeGreaterThanOrEqualTo((int)endpoint.Needs, because);
                }

                if (!served || endpoint.Needs == DashboardPermission.View)
                {
                    after.Lines.Should().Equal(snapshot.Lines, $"{because}: the store reads back as before");
                }
                else if (endpoint.Body is null)
                {
                    after.Lines.Should().NotEqual(snapshot.Lines, $"{because}: the probe writes an index entry");
                }

                snapshot = after;

                // An authenticated request without the permission is forbidden, never challenged.
                if (principal.IsAuthenticated && level < endpoint.Needs)
                {
                    response.StatusCode.Should().Be(HttpStatusCode.Forbidden, because);
                }

                // Read-only refuses every operate action, whoever asks.
                if (readOnly && endpoint.Needs == DashboardPermission.Operate)
                {
                    served.Should().BeFalse(because);
                }

                if (!readOnly && level >= endpoint.Needs)
                {
                    served.Should().BeTrue(because);
                }
            }

            if (level > DashboardPermission.None)
            {
                var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access", principal));
                access.GetProperty("permission").GetString().Should().Be(level.ToText());
                access.GetProperty("readOnly").GetBoolean().Should().Be(readOnly);
                access.GetProperty("apiKeys").GetBoolean().Should().Be(apiKeys);
                access.GetProperty("authenticated").GetBoolean().Should().Be(principal.IsAuthenticated);
                access.GetProperty("principal").GetString().Should().Be(principal.Name ?? (setup.OpenInDevelopment ? "anonymous" : null));
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-300")]
    public async Task AuthenticatedWithoutThePermission_Gets403_UnauthenticatedGetsTheChallenge()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).WithOperateProbe(), recordingStore: false);
        await app.StartAsync();

        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("vic", "view"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.GetAsync("/jobs/api/access", new Principal("nobody"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.GetAsync("/jobs/api/openapi.json", new Principal("nobody"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var challenged = await app.GetAsync("/jobs/api/access");
        challenged.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-300")]
    public async Task Refusal_IsAProblemThatSaysWhy()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).WithOperateProbe(), recordingStore: false);
        await app.StartAsync();

        var response = await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("vic", "view"));

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Be("{\"title\":\"Forbidden\",\"status\":403,\"detail\":\"This request has view permission; this needs operate.\"}");
        app.Logged("DashboardRequestRefused").Should().ContainSingle().Which.Message.Should().Contain("POST /jobs/api/probe with 403");
    }

    [Fact]
    [Trait("Req", "REQ-302")]
    public async Task SeparatePolicies_GrantEachLevelByItsOwnPolicy()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).WithOperateProbe(), recordingStore: false);
        await app.StartAsync();

        await Expect(new Principal("vic", "view"), read: HttpStatusCode.OK, operate: HttpStatusCode.Forbidden);
        await Expect(new Principal("olga", "operate"), read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        await Expect(new Principal("both", "view", "operate"), read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        await Expect(new Principal("nobody"), read: HttpStatusCode.Forbidden, operate: HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(2);

        async Task Expect(Principal principal, HttpStatusCode read, HttpStatusCode operate)
        {
            (await app.GetAsync("/jobs/api/access", principal)).StatusCode.Should().Be(read, principal.ToString());
            (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, principal)).StatusCode.Should().Be(operate, principal.ToString());
        }
    }

    [Fact]
    [Trait("Req", "REQ-302")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-88")]
    public async Task PermissionPolicies_AreJudgedByTheirOwnAuthenticationSchemes_AsOnAControlEndpoint()
    {
        const string strongView = "StrongView";
        const string strongOperate = "StrongOperate";
        await using var app = TestApp.Create(
            "Production",
            a =>
            {
                a.MapGet("/control/view", () => "ok").RequireAuthorization(strongView);
                a.MapPost("/control/operate", () => Results.NoContent()).RequireAuthorization(strongOperate);
                return a.MapBellhopDashboard(TestApp.Path).RequirePermissionPolicies(strongView, strongOperate).WithOperateProbe();
            },
            services: (s, _) =>
            {
                TestAuth.AddStrongScheme(s);
                s.AddAuthorizationBuilder()
                    .AddPolicy(strongView, p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, "view"))
                    .AddPolicy(strongOperate, p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, "operate"));
            },
            recordingStore: false);
        await app.StartAsync();

        // Signed in by the default scheme only, with claims the strong policies would accept from their own scheme.
        var weak = new Principal("mallory", "view", "operate");
        (await app.GetAsync("/control/view", weak)).IsSuccessStatusCode.Should().BeFalse();
        (await app.SendAsync(HttpMethod.Post, "/control/operate", weak)).IsSuccessStatusCode.Should().BeFalse();
        (await app.GetAsync("/jobs/api/access", weak)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, weak)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);

        // Signed in by both: the strong scheme's claims decide, not the default scheme's.
        var strongOperator = new Principal("olga").WithStrong("operate");
        (await app.SendAsync(HttpMethod.Post, "/control/operate", strongOperator)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", strongOperator))).GetProperty("permission").GetString().Should().Be("operate");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, strongOperator)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);

        var strongViewer = new Principal("vic").WithStrong("view");
        (await app.GetAsync("/control/view", strongViewer)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", strongViewer))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, strongViewer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(1);

        // The endpoint still sees the requirement's principal, not one a permission policy authenticated.
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", new Principal("olga").WithStrong("operate", name: "strong-olga"))))
            .GetProperty("principal").GetString().Should().Be("olga");
    }

    [Theory]
    [InlineData(System.Security.Claims.ClaimTypes.NameIdentifier, "u-42")]
    [InlineData("sub", "u-42")]
    [InlineData("", "unnamed")]
    [Trait("Req", "INV-301")]
    public async Task AnOperatorWithNoNameClaim_IsStillGivenAName(string claimType, string expected)
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(), recordingStore: false);
        await app.StartAsync();

        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access", new Principal("u-42") { NameClaimType = claimType }));

        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        access.GetProperty("principal").GetString().Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    public async Task InDevelopment_ASignedInUserWithNoName_IsNotCalledAnonymous()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();

        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access", new Principal("u-42") { NameClaimType = "" }));

        access.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        access.GetProperty("principal").GetString().Should().Be("unnamed");
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access"))).GetProperty("principal").GetString().Should().Be("anonymous");
    }

    public static TheoryData<string> LoopbackHosts => ["localhost", "localhost:5000", "app.localhost:5000", "127.0.0.1:5000", "127.1.2.3", "[::1]:5000"];

    [Theory]
    [MemberData(nameof(LoopbackHosts))]
    [Trait("Req", "INV-301")]
    public async Task InDevelopment_AnAnonymousRequestAtALoopbackName_HasOperate(string host)
    {
        await using var dev = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).WithOperateProbe(), recordingStore: false);
        await dev.StartAsync();

        (await dev.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, host: host)).IsSuccessStatusCode.Should().BeTrue();
        (await Json.ReadAsync(await dev.SendAsync(HttpMethod.Get, "/jobs/api/access", host: host))).GetProperty("permission").GetString().Should().Be("operate");
        (await dev.WrittenAsync()).Should().Be(1);
    }

    public static TheoryData<string> OtherHosts => ["evil.example", "evil.example:5000", "localhost.evil.example", "192.168.1.20:5000", "[2001:db8::1]"];

    [Theory]
    [MemberData(nameof(OtherHosts))]
    [Trait("Req", "INV-301")]
    public async Task InDevelopment_AnAnonymousRequestAtAnotherName_HasViewOnly_SoARebindingPageCannotOperate(string host)
    {
        await using var dev = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).WithOperateProbe(), recordingStore: false);
        await dev.StartAsync();

        // A page of a name rebound in DNS to this host is same-origin to the browser, so it passes the cross-site check.
        var request = new HttpRequestMessage(HttpMethod.Post, "/jobs" + Probes.OperateRoute)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        var refused = await dev.Client.SendAsync(request, TestContext.Current.CancellationToken);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            problem.RootElement.GetProperty("detail").GetString().Should().Be(MappedDashboard.AnonymousOperateAtLoopbackOnly);
        }

        (await dev.WrittenAsync()).Should().Be(0);
        var access = await Json.ReadAsync(await dev.SendAsync(HttpMethod.Get, "/jobs/api/access", host: host));
        access.GetProperty("permission").GetString().Should().Be("view", "the pages then offer no action");
        (await dev.SendAsync(HttpMethod.Get, "/jobs/api/overview", host: host)).StatusCode.Should().Be(HttpStatusCode.OK, "reads are served as before");
    }

    [Fact]
    [Trait("Req", "INV-302")]
    public async Task ReadOnly_RefusesOperateForEveryone_AndServesReads()
    {
        await using var dev = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).ReadOnly().WithOperateProbe(), recordingStore: false);
        await using var guarded = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.StaffPolicy).ReadOnly().WithOperateProbe(), recordingStore: false);
        await dev.StartAsync();
        await guarded.StartAsync();
        var staff = new Principal("olga", TestAuth.Staff);

        var anonymous = await dev.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        var operate = await guarded.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, staff);

        anonymous.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        operate.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await operate.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("read-only");
        (await dev.WrittenAsync()).Should().Be(0);
        (await guarded.WrittenAsync()).Should().Be(0);
        var access = await Json.ReadAsync(await guarded.GetAsync("/jobs/api/access", staff));
        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("readOnly").GetBoolean().Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "INV-301")]
    public async Task AResultHandlerThatLetsFailuresThrough_StillDoesNotReachTheEndpoint()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireAuthorization(TestAuth.StaffPolicy).WithOperateProbe(),
            services: (s, _) => s.AddSingleton<IAuthorizationMiddlewareResultHandler, CallsNextOnFailure>(),
            recordingStore: false);
        await app.StartAsync();

        var anonymous = await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        var signedIn = await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("vic"));

        anonymous.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        signedIn.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-301")]
    public void AnEndpointWithoutAPermission_CannotBeMapped()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        _ = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path));

        var map = () => dashboard!.Dashboard.Endpoints.Map(HttpMethods.Get, "/api/unclassified", DashboardPermission.None, _ => Task.CompletedTask);

        map.Should().Throw<ArgumentException>().WithMessage("A dashboard endpoint needs view or operate.*");
    }

    /// <summary>
    /// Every endpoint the dashboard maps, with what it needs, its path with each route parameter replaced by its sample
    /// value, and an action's sample body. An endpoint without a classification, with a route parameter that has no
    /// sample value, or an action without a sample body when <paramref name="bodies"/> are given, fails the run, so
    /// endpoints added later cannot skip it.
    /// </summary>
    internal static List<ClassifiedEndpoint> Classify(
        IReadOnlyList<RouteEndpoint> endpoints,
        IReadOnlyDictionary<string, string>? routeValues = null,
        IReadOnlyDictionary<string, string>? bodies = null)
    {
        var classified = new List<ClassifiedEndpoint>();
        foreach (var endpoint in endpoints)
        {
            var needs = endpoint.Metadata.GetMetadata<DashboardEndpointNeeds>();
            needs.Should().NotBeNull($"{endpoint.DisplayName} must say whether it needs view or operate");
            needs!.Permission.Should().BeOneOf(DashboardPermission.View, DashboardPermission.Operate);
            var path = endpoint.RoutePattern.RawText!;
            foreach (var parameter in endpoint.RoutePattern.Parameters)
            {
                string? value = null;
                (routeValues?.TryGetValue(parameter.Name, out value) ?? false).Should()
                    .BeTrue($"{endpoint.DisplayName} has the route parameter {parameter.Name}; give the run a sample value for it");
                path = path.Replace("{" + parameter.Name + "}", value, StringComparison.Ordinal);
            }

            // Creating a key cannot be performed again and again with one body, since a key's name is never reused; the
            // access run gives it a new name each time.
            if (path.EndsWith(KeyCreate, StringComparison.Ordinal))
            {
                continue;
            }

            var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Should().ContainSingle().Subject;
            string? body = null;
            var probe = path.EndsWith(Probes.OperateRoute, StringComparison.Ordinal);
            if (bodies is not null && needs.Permission == DashboardPermission.Operate && !probe)
            {
                bodies.TryGetValue(path, out body).Should().BeTrue($"{endpoint.DisplayName} is an action; give the run a sample body it performs with");
            }

            classified.Add(new ClassifiedEndpoint(
                new HttpMethod(method), path + SampleQuery(path), needs.Permission, body, probe ? StatusCodes.Status204NoContent : (int)Performed(path)));
        }

        return classified;
    }

    /// <summary>
    /// Stores a job with a trace context, a failed attempt, a parameter and a child, so a read of it answers 200 with
    /// every nested object filled in, and gives its id as the sample value of the {id} route parameter.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>> SampleRouteValuesAsync(TestApp app)
    {
        var ct = TestContext.Current.CancellationToken;
        const string node = "sample-node";
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var parent = (await store.CreateJobAsync(
            new NewJob("sample", "{}", "default", traceParent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"), node, ct)).JobId;
        await store.CreateJobAsync(new NewJob("sample", "{}", "default", parentId: parent), node, ct);
        var claimed = (await store.ClaimJobByIdAsync(parent, node, TimeSpan.FromMinutes(1), ct)).Claimed;
        claimed.Should().NotBeNull("the sample job is enqueued");
        var failed = await store.MarkJobFailedAsync(
            parent,
            claimed!.LeaseToken,
            node,
            new JobFailure("System.InvalidOperationException", "sample failure", "System.InvalidOperationException: sample failure"),
            TimeSpan.FromMinutes(1),
            JobTransitionReason.Failed,
            new Dictionary<string, string> { ["sample"] = "1" },
            ct);
        failed.Should().NotBeNull("the sample job is claimed");
        return new Dictionary<string, string> { [DashboardJobs.IdParameter] = parent.Value };
    }

    /// <summary>
    /// Stores a recurring job, a dead letter, a job in a queue, a published notification rule, a store reset and an API
    /// key, and gives each action of the recurring, dead letters, queues, notifications, tags and throttles pages, the
    /// reset's acknowledgement, the key's revocation and a launch, by its path, a body it performs with for an operator,
    /// again and again.
    /// Creating a key is left out (<see cref="KeyCreate"/>). The app's node needs <see cref="SampleRegistrations"/>, or
    /// at least <see cref="ResetRecordingStore"/> and <see cref="SampleJobs"/>.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>> SampleBodiesAsync(TestApp app, string path = TestApp.Path)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = app.App.Services.GetRequiredService<IJobStore>();
        ResetRecordingStore.Of(app).Record(SampleResetAt);
        var now = await store.GetUtcNowAsync(ct);
        await StoreSampleRecurringJobAsync(store);
        await OperateApiChecks.DeadLetterAsync(store, "sample-letter", "default");
        await store.CreateJobAsync(new NewJob("sample", "{}", "sample-queue"), "sample-node", ct);
        var lease = await store.TakeNotificationLeaseAsync("sample-node", TimeSpan.FromMinutes(1), ct);
        lease.Should().NotBeNull("no other node holds the notification lease");
        (await store.PublishNotificationRulesAsync(
            lease!.Token,
            [new PublishedNotificationRule(
                new NotificationRule { Name = "sample-rule", Trigger = NotificationTrigger.DeadLettered, Channel = "sample-channel" },
                NotificationRuleOrigin.Code,
                OverridesConfiguration: false)],
            ct)).Should().BeTrue("the sample node holds the lease");
        (await store.ReleaseNotificationLeaseAsync(lease.Token, ct)).Should().BeTrue();
        (await store.CreateApiKeyAsync(
            new NewApiKey
            {
                Name = "sample-key",
                Scope = ApiKeyScope.View,
                KeyHash = ApiKeyText.Hash(ApiKeyText.Generate()),
                CreatedBy = "sample-operator",
                Dashboard = DashboardPath.Display(path),
                CreatedAt = now,
            },
            ct)).Should().BeTrue();
        var name = OperateApiChecks.Body(("name", "sample-recurring"));
        var queue = OperateApiChecks.Body(("queue", "sample-queue"));

        // No job carries the tag, so its bulk actions read the index and change nothing, again and again.
        var sampleTag = OperateApiChecks.Body(("tag", "sample-tag"));
        var launched = app.App.Services.GetRequiredService<JobRegistry>().TryGet(typeof(SendWelcomeEmail), out var registration)
            ? registration.Name
            : throw new InvalidOperationException("The sample bodies need SendWelcomeEmail registered; see SampleRegistrations.");
        var payload = app.App.Services.GetRequiredService<IJobSerializer>().Serialize(new SendWelcomeEmail("sample@example.com"), typeof(SendWelcomeEmail));
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path + "/api/recurring/trigger"] = name,
            [path + "/api/recurring/pause"] = name,
            [path + "/api/recurring/resume"] = name,
            [path + "/api/recurring/edit"] = OperateApiChecks.Body(("name", "sample-recurring"), ("schedule", "0 4 * * *"), ("timeMode", "utc")),
            [path + "/api/dead-letters/requeue"] = OperateApiChecks.Body(("name", "sample-letter")),
            [path + "/api/queues/pause"] = queue,
            [path + "/api/queues/resume"] = queue,
            [path + NotificationTest] = OperateApiChecks.Body(("rule", "sample-rule")),
            [path + StoreResetAcknowledge] = OperateApiChecks.Body(("resetAt", SampleResetAtText)),
            [path + KeyRevoke] = OperateApiChecks.Body(("name", "sample-key")),
            [path + Launch] = $$"""{"jobName":{{JsonSerializer.Serialize(launched)}},"payload":{{payload}},"mode":"now"}""",
            [path + "/api/tags/requeue"] = sampleTag,
            [path + "/api/tags/cancel"] = sampleTag,
            [path + "/api/tags/delete"] = sampleTag,
            [path + "/api/throttles/max"] = """{"key":"sample-throttle","max":2}""",
            [path + "/api/throttles/rate"] = """{"key":"sample-throttle","limit":10,"window":"00:01:00","kind":"sliding"}""",
        };
    }

    /// <summary>Launching a job, whose body holds a payload object, not only strings.</summary>
    internal const string Launch = "/api/launch";

    /// <summary>Creating an API key, which no sample body performs twice: a key's name is never reused.</summary>
    internal const string KeyCreate = "/api/keys/create";

    /// <summary>Revoking an API key, which needs only the store, so neither client nor worker.</summary>
    internal const string KeyRevoke = "/api/keys/revoke";

    /// <summary>The action that only asks the lease holder to send, so it answers 202 and needs neither client nor worker.</summary>
    internal const string NotificationTest = "/api/notifications/test";

    /// <summary>The acknowledgement of a store reset, which needs only the store, so neither client nor worker.</summary>
    internal const string StoreResetAcknowledge = "/api/store/reset/acknowledge";

    /// <summary>The sample reset's time, to the microsecond, as a store that records resets keeps it.</summary>
    internal const string SampleResetAtText = "2026-11-10T08:30:00.123456Z";

    /// <summary>When the sample store reset was detected.</summary>
    internal static readonly DateTimeOffset SampleResetAt = DateTimeOffset.Parse(SampleResetAtText, CultureInfo.InvariantCulture);

    /// <summary>
    /// The query string a read that needs one is served with, so it answers 200 on any node and store, the read of one
    /// recurring job once <see cref="StoreSampleRecurringJobAsync"/> has stored the job it names; empty for every other path.
    /// </summary>
    internal static string SampleQuery(string path) =>
        path.EndsWith("/recurring/preview", StringComparison.Ordinal) ? "?schedule=0%20*%20*%20*%20*&timeMode=utc"
        : path.EndsWith("/recurring/history", StringComparison.Ordinal) || path.EndsWith("/recurring/job", StringComparison.Ordinal) ? "?name=sample-recurring"
        : string.Empty;

    /// <summary>
    /// Stores the recurring job <see cref="SampleQuery"/> names, due in an hour, or keeps the one stored, so a test that
    /// reads every GET of the dashboard reads that job too.
    /// </summary>
    internal static async Task StoreSampleRecurringJobAsync(IJobStore store)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await store.GetUtcNowAsync(ct);
        await store.AddRecurringJobAsync(OperateApiChecks.Runtime("sample-recurring", "0 * * * *", now.AddHours(1)), ct);
        (await store.GetRecurringJobAsync("sample-recurring", ct)).Should().NotBeNull("the sample recurring job is stored");
    }

    /// <summary>What an action of the sample bodies answers when it is performed.</summary>
    internal static HttpStatusCode Performed(string path) =>
        path.EndsWith(NotificationTest, StringComparison.Ordinal) ? HttpStatusCode.Accepted : HttpStatusCode.OK;

    /// <summary>
    /// What a node needs for the sample bodies' actions to be performed: the client, the recurring job's type, and a
    /// store that records resets.
    /// </summary>
    internal static void SampleRegistrations(BellhopBuilder bellhop) =>
        SampleJobs(ResetRecordingStore.Use(bellhop));

    /// <summary>The client and the recurring job's type, for a node whose store is configured elsewhere.</summary>
    internal static void SampleJobs(BellhopBuilder bellhop) =>
        bellhop.AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>();

    /// <summary>An endpoint as the runs request it.</summary>
    /// <param name="Path">
    /// What is requested: the route with its sample values, followed for a read that needs one by its
    /// <see cref="SampleQuery"/> query string.
    /// </param>
    /// <param name="Body">The action's sample body; null for a read, or for the probe, which takes an empty object.</param>
    /// <param name="Success">What it answers when served.</param>
    internal sealed record ClassifiedEndpoint(HttpMethod Method, string Path, DashboardPermission Needs, string? Body, int Success);

    private static IEnumerable<Principal> Principals(Random random)
    {
        string[] claims = [TestAuth.Staff, "view", "operate"];

        // "admins" differs from a configured role only in case, which does not make it that role.
        string[] roles = [_support, _admins, "admins", "Other"];
        var count = 0;
        while (true)
        {
            // Some carry roles on an identity that is not authenticated: anonymous ones, whom no role may lift above the
            // anonymous grant, and signed-in ones, whose roles count there as ASP.NET Core counts them.
            var unauthenticatedRoles = random.Next(4) == 0 ? Some(roles) : [];
            if (random.Next(4) == 0)
            {
                yield return Principal.Anonymous with { UnauthenticatedRoles = unauthenticatedRoles };
                continue;
            }

            yield return new Principal($"user{count++}", Some(claims)) { Roles = Some(roles), UnauthenticatedRoles = unauthenticatedRoles };
        }

        string[] Some(string[] values) => [.. values.Where(_ => random.Next(2) == 0)];
    }

    /// <summary>
    /// One way of protecting the dashboard, with the level a principal has under it and the response it should get:
    /// the specs' rules and the decisions recorded in the stories, written independently of the dashboard's code.
    /// </summary>
    /// <param name="Requirement">What the host's authorization middleware requires before the dashboard is reached.</param>
    /// <param name="Grants">Who has which level once past the requirement; none means the requirement gives operate.</param>
    private sealed record Setup(
        string Name,
        string Environment,
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder> Map,
        Requirement Requirement,
        bool AllowAnonymous,
        params Grant[] Grants)
    {
        private static readonly Grant _viewClaim = new(DashboardPermission.View, p => p.Has("view"));
        private static readonly Grant _operateClaim = new(DashboardPermission.Operate, p => p.Has("operate"));
        private static readonly Grant _supportViews = new(DashboardPermission.View, p => p.IsInRole(_support));
        private static readonly Grant _adminsOperate = new(DashboardPermission.Operate, p => p.IsInRole(_admins));

        public static Setup[] All { get; } =
        [
            new("open in Development", "Development", d => d, Requirement.None, AllowAnonymous: false),
            new("anonymous viewers", "Production", d => d.AllowAnonymous(), Requirement.None, AllowAnonymous: true),
            new("single policy", "Production", d => d.RequireAuthorization(TestAuth.StaffPolicy), Requirement.Staff, AllowAnonymous: false),
            new("single policy in Development", "Development", d => d.RequireAuthorization(TestAuth.StaffPolicy), Requirement.Staff, AllowAnonymous: false),
            new("separate policies", "Production", d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
                Requirement.SignedIn, AllowAnonymous: false, _viewClaim, _operateClaim),
            new("anonymous viewers and a policy", "Production", d => d.AllowAnonymous().RequireAuthorization(TestAuth.StaffPolicy), Requirement.Staff, AllowAnonymous: true),
            new("anonymous viewers and separate policies", "Staging",
                d => d.AllowAnonymous().RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
                Requirement.SignedIn, AllowAnonymous: true, _viewClaim, _operateClaim),
            new("a policy anonymous requests pass", "Production", d => d.RequireAuthorization(TestAuth.AnyonePolicy), Requirement.Anyone, AllowAnonymous: false),
            new("anonymous viewers and a policy anonymous requests pass", "Production",
                d => d.AllowAnonymous().RequireAuthorization(TestAuth.AnyonePolicy), Requirement.Anyone, AllowAnonymous: true),
            new("roles", "Production", d => d.RequireRole(DashboardPermission.View, _support).RequireRole(DashboardPermission.Operate, _admins),
                Requirement.SignedIn, AllowAnonymous: false, _supportViews, _adminsOperate),
            new("roles in Development", "Development", d => d.RequireRole(DashboardPermission.View, _support).RequireRole(DashboardPermission.Operate, _admins),
                Requirement.SignedIn, AllowAnonymous: false, _supportViews, _adminsOperate),
            new("claims", "Production",
                d => d.RequireClaim(DashboardPermission.View, TestAuth.ClaimType, "view").RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate"),
                Requirement.SignedIn, AllowAnonymous: false, _viewClaim, _operateClaim),
            new("anonymous viewers, a role and a claim", "Staging",
                d => d.AllowAnonymous().RequireRole(DashboardPermission.View, _support).RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate"),
                Requirement.SignedIn, AllowAnonymous: true, _supportViews, _operateClaim),
            new("roles behind a policy", "Production",
                d => d.RequireAuthorization(TestAuth.StaffPolicy).RequireRole(DashboardPermission.View, _support).RequireRole(DashboardPermission.Operate, _admins),
                Requirement.Staff, AllowAnonymous: false, _supportViews, _adminsOperate),
            new("separate policies and a role", "Production",
                d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireRole(DashboardPermission.Operate, _admins),
                Requirement.SignedIn, AllowAnonymous: false, _viewClaim, _operateClaim, _adminsOperate),

            // The claim type in another case, as ASP.NET Core matches it, and no value: any claim of the type grants view.
            new("a claim of any value and a role", "Production",
                d => d.RequireClaim(DashboardPermission.View, TestAuth.ClaimType.ToUpperInvariant()).RequireRole(DashboardPermission.Operate, _admins),
                Requirement.SignedIn, AllowAnonymous: false, new Grant(DashboardPermission.View, p => p.Claims.Length > 0), _adminsOperate),
        ];

        /// <summary>What <see cref="Expected"/> gives for a request the endpoint serves, whatever it then answers.</summary>
        public const int Served = 0;

        public bool OpenInDevelopment => Requirement == Requirement.None && Environment == "Development";

        private DashboardPermission AnonymousGrant =>
            OpenInDevelopment ? DashboardPermission.Operate : AllowAnonymous ? DashboardPermission.View : DashboardPermission.None;

        public DashboardPermission Level(Principal principal)
        {
            if (!Qualifies(principal))
            {
                return AnonymousGrant;
            }

            // Without grants the requirement gives operate; with them, the highest level any gives, operate including view.
            var granted = Grants.Length == 0 ? DashboardPermission.Operate
                : Grants.Where(g => g.Holds(principal)).Select(g => g.Level).DefaultIfEmpty(DashboardPermission.None).Max();
            return granted > AnonymousGrant ? granted : AnonymousGrant;
        }

        public int Expected(Principal principal, DashboardPermission needs, bool readOnly)
        {
            // A scheme that hands back a principal, even one with no authenticated identity, is forbidden, not challenged:
            // ASP.NET Core's policy evaluator reuses the authentication middleware's successful result.
            var schemeSucceeded = principal.IsAuthenticated || principal.UnauthenticatedRoles.Length > 0;
            var challengeOrForbid = schemeSucceeded ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;

            // The host's authorization middleware runs first, unless AllowAnonymous() skips it.
            if (Requirement != Requirement.None && !AllowAnonymous && !Passes(principal))
            {
                return challengeOrForbid;
            }

            if (readOnly && needs == DashboardPermission.Operate)
            {
                return StatusCodes.Status403Forbidden;
            }

            if (Level(principal) >= needs)
            {
                return Served;
            }

            if (Requirement == Requirement.None || Qualifies(principal))
            {
                return StatusCodes.Status403Forbidden;
            }

            // Where signing in could grant the permission, the scheme answers, as on any endpoint; the dashboard itself
            // challenges a request that passed the requirement without being authenticated.
            return Passes(principal) ? StatusCodes.Status401Unauthorized : challengeOrForbid;
        }

        private bool Passes(Principal principal) => Requirement switch
        {
            Requirement.Staff => principal.Has(TestAuth.Staff),
            Requirement.SignedIn => principal.IsAuthenticated,
            Requirement.Anyone => true,
            _ => false,
        };

        // Outside the Development grant, more than the anonymous grant needs an authenticated principal (dashboard A-7).
        private bool Qualifies(Principal principal) => principal.IsAuthenticated && Passes(principal);

        public override string ToString() => Name;
    }

    /// <summary>A level, and who holds it.</summary>
    private sealed record Grant(DashboardPermission Level, Func<Principal, bool> Holds);

    private enum Requirement
    {
        None,
        Staff,
        SignedIn,
        Anyone,
    }

    /// <summary>A result handler that lets every request through, as a careless customisation might.</summary>
    private sealed class CallsNextOnFailure : IAuthorizationMiddlewareResultHandler
    {
        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult) =>
            next(context);
    }
}
