using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

public sealed class DashboardEndpointTests
{
    private static readonly Principal _staff = new("olga", TestAuth.Staff);
    private static readonly Principal _other = new("vic");

    [Fact]
    [Trait("Req", "TECH-88")]
    public void MapBellhopDashboard_ReturnsAConventionBuilder_TheStandardConventionsChainOn()
    {
        _ = TestApp.Create("Production", a =>
        {
            IEndpointConventionBuilder plain = a.MapBellhopDashboard("/jobs");
            plain.Should().NotBeNull();
            return a.MapBellhopDashboard("/other")
                .RequireAuthorization(TestAuth.StaffPolicy)
                .AllowAnonymous()
                .RequireHost("jobs.example")
                .ReadOnly();
        });
    }

    [Fact]
    [Trait("Req", "TECH-88")]
    public void TheDashboardIsItsOwnAssembly_AndTheCoreReferencesNoAspNetCore()
    {
        typeof(BellhopDashboardConventionBuilder).Assembly.GetName().Name.Should().Be("Bellhop.Dashboard");
        typeof(BellhopBuilder).Assembly.GetReferencedAssemblies()
            .Should().NotContain(a => a.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-88")]
    public async Task RequireAuthorization_ProtectsEveryEndpoint_AsOnAControlEndpoint()
    {
        await using var app = TestApp.Create("Production", a =>
        {
            a.MapGet("/control", () => "ok").RequireAuthorization(TestAuth.StaffPolicy);
            return a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy);
        }, DashboardAccessTests.SampleRegistrations, recordingStore: false);
        await app.StartAsync();
        var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app);
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app);

        foreach (var principal in new[] { Principal.Anonymous, _other, _staff })
        {
            var control = (await app.GetAsync("/control", principal)).StatusCode;
            foreach (var endpoint in DashboardAccessTests.Classify(app.DashboardEndpoints(), routeValues, bodies))
            {
                // Disposed, so the event stream ends.
                using var response = await app.SendAsync(endpoint.Method, endpoint.Path, principal, body: endpoint.Body);
                response.StatusCode.Should().Be(control == HttpStatusCode.OK ? (HttpStatusCode)endpoint.Success : control, $"{principal} -> {endpoint.Path}");
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-88")]
    public async Task RequireHost_ServesOnlyThatHost_AsOnAControlEndpoint()
    {
        await using var app = TestApp.Create("Development", a =>
        {
            a.MapGet("/control", () => "ok").RequireHost("jobs.example");
            return a.MapBellhopDashboard(TestApp.Path).RequireHost("jobs.example");
        });
        await app.StartAsync();

        foreach (var host in new[] { "jobs.example", "other.example" })
        {
            var control = (await app.SendAsync(HttpMethod.Get, "/control", host: host)).StatusCode;
            var dashboard = (await app.SendAsync(HttpMethod.Get, "/jobs/api/access", host: host)).StatusCode;
            dashboard.Should().Be(control, host);
        }

        (await app.SendAsync(HttpMethod.Get, "/jobs/api/access", host: "other.example")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("Req", "TECH-90")]
    public async Task TheHostsApiExplorerAndOpenApiDocument_LeaveOutEveryDashboardEndpoint()
    {
        await using var app = TestApp.Create(
            "Development",
            a =>
            {
                a.MapGet("/orders", () => "orders");
                a.MapOpenApi();

                // Makes the dashboard's endpoints look like route handlers to the API explorer, so only the exclusion keeps them out.
                var handler = typeof(DashboardEndpointTests).GetMethod(nameof(Handler), BindingFlags.NonPublic | BindingFlags.Static)!;
                var dashboard = a.MapBellhopDashboard(TestApp.Path);
                dashboard.Add(b => b.Metadata.Add(handler));
                return dashboard;
            },
            services: (s, _) =>
            {
                s.AddEndpointsApiExplorer();
                s.AddOpenApi();
            });
        await app.StartAsync();

        foreach (var endpoint in app.DashboardEndpoints())
        {
            endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>()!.ExcludeFromDescription.Should().BeTrue(endpoint.DisplayName);
        }

        var described = app.App.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(g => g.Items)
            .Select(d => "/" + d.RelativePath)
            .ToList();
        described.Should().Contain("/orders");
        described.Should().NotContain(p => p.StartsWith("/jobs", StringComparison.OrdinalIgnoreCase));

        using var document = JsonDocument.Parse(await (await app.GetAsync("/openapi/v1.json")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var paths = document.RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        paths.Should().Contain("/orders");
        paths.Should().NotContain(p => p.StartsWith("/jobs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task TheOpenApiDocument_DescribesExactlyTheJsonApiTheDashboardMaps()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path));
        await app.StartAsync();

        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));

        // By route pattern, so a route parameter is compared as the document writes it: /jobs/{id}.
        var endpoints = app.DashboardEndpoints();
        var mapped = endpoints
            .Select(e => (Method: e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single(), Path: e.RoutePattern.RawText!))
            .Where(e => e.Path.StartsWith("/jobs/api/", StringComparison.Ordinal) && e.Path != "/jobs" + DashboardApi.DocumentRoute)
            .Select(e => $"{e.Method.ToUpperInvariant()} {e.Path["/jobs/api".Length..]}")
            .ToList();
        var documented = document.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject().Select(o => $"{o.Name.ToUpperInvariant()} {p.Name}"))
            .ToList();
        mapped.Should().NotBeEmpty();
        documented.Should().BeEquivalentTo(mapped);

        // Each operation documents exactly its route's parameters, and the jobs list and the paged lists exactly the
        // query parameters they take; an action takes no parameter, only a required JSON body of exactly the documented
        // properties.
        var schemas = document.GetProperty("components").GetProperty("schemas");
        foreach (var endpoint in endpoints.Where(e => e.RoutePattern.RawText!.StartsWith("/jobs/api/", StringComparison.Ordinal)))
        {
            var path = endpoint.RoutePattern.RawText!["/jobs/api".Length..];
            if (!document.GetProperty("paths").TryGetProperty(path, out var item))
            {
                continue;
            }

            var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single();
            var operation = item.GetProperty(method.ToLowerInvariant());
            if (endpoint.Metadata.GetMetadata<DashboardEndpointNeeds>()!.Permission == DashboardPermission.Operate)
            {
                method.Should().Be(HttpMethods.Post, path);
                var requestBody = operation.GetProperty("requestBody");
                requestBody.GetProperty("required").GetBoolean().Should().BeTrue(path);
                var content = requestBody.GetProperty("content").EnumerateObject().Should().ContainSingle(path).Subject;
                content.Name.Should().Be("application/json", path);
                var schema = Resolve(content.Value.GetProperty("schema"), schemas);
                schema.GetProperty("type").GetString().Should().Be("object", path);
                schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse("{0} refuses a property it does not take", path);
                schema.GetProperty("required").EnumerateArray().Select(r => r.GetString())
                    .Should().BeSubsetOf(schema.GetProperty("properties").EnumerateObject().Select(p => p.Name), path);
            }
            else
            {
                operation.TryGetProperty("requestBody", out _).Should().BeFalse("a read takes no body ({0})", path);
            }

            var parameters = operation.TryGetProperty("parameters", out var listed) ? listed.EnumerateArray().ToList() : [];
            parameters.Where(p => p.GetProperty("in").GetString() == "path").Select(p => p.GetProperty("name").GetString())
                .Should().BeEquivalentTo(endpoint.RoutePattern.Parameters.Select(p => p.Name), path);
            parameters.Where(p => p.GetProperty("in").GetString() == "query").Select(p => p.GetProperty("name").GetString())
                .Should().BeEquivalentTo(
                    path switch
                    {
                        "/jobs" => JobListRequest.Parameters,
                        "/recurring/preview" => DashboardRecurring.PreviewParameters,
                        "/recurring/history" => DashboardRecurring.HistoryParameters,
                        "/recurring/job" => DashboardRecurring.JobParameters,
                        "/tags" => DashboardTags.ListParameters,
                        "/throttles" => DashboardThrottles.ListParameters,
                        "/queues" => DashboardQueues.ListParameters,
                        "/recurring" => DashboardRecurring.ListParameters,
                        "/keys" => DashboardApiKeys.ListParameters,
                        "/nodes" or "/nodes/events" => DashboardNodes.ListParameters,
                        _ => [],
                    },
                    path);
        }

        // Every endpoint the dashboard maps is under its path, so the JSON API is too.
        app.DashboardEndpoints().Should().OnlyContain(e => e.RoutePattern.RawText!.StartsWith("/jobs/", StringComparison.Ordinal));
        document.GetProperty("servers")[0].GetProperty("url").GetString().Should().Be("/jobs/api");
        document.GetProperty("openapi").GetString().Should().StartWith("3.");
        document.GetProperty("info").GetProperty("version").GetString().Should().MatchRegex(@"^\d+\.\d+\.\d+");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "REQ-415")]
    public async Task EveryDocumentedRead_AnswersWithTheDocumentedProperties()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();

        // A node record, so the nested node objects are checked too.
        await app.App.Services.GetRequiredService<IJobStore>().RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), TestContext.Current.CancellationToken);

        // A worker node's sample and a client node's, so the nodes' latest figures and history are checked with and without the worker.
        var now = app.App.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        foreach (var (node, concurrency, utilisation) in new[] { ("worker-1", (int?)4, (double?)0.5), ("client-1", null, null) })
        {
            await app.App.Services.GetRequiredService<IJobStore>().WriteNodeSampleAsync(
                new NodeSample
                {
                    Node = node, TakenAt = now, Cpu = 0.25, WorkingSet = 1 << 20, GcHeap = 1 << 19, ThreadPoolQueue = 1, InFlight = concurrency is null ? 0 : 2,
                    Concurrency = concurrency, WorkerUtilisation = utilisation,
                },
                TestContext.Current.CancellationToken);
        }

        // A job with a failed attempt and a child, whose detail fills every nested object.
        var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app);

        // A pending and a failed delivery, so both lists of the notifications hold deliveries, with and without a due time and an error.
        var store = app.App.Services.GetRequiredService<IJobStore>();
        await NotificationSeed.AsHolderAsync(store, async token =>
        {
            await NotificationSeed.CreateAsync(store, token, "dead-letters", "job-1");
            var failed = await NotificationSeed.CreateAsync(store, token, "dead-letters", "job-2", isTest: true);
            return await NotificationSeed.WriteAsync(store, token, failed.Id, NotificationDeliveryState.Failed, 5, "The channel answered 503.");
        });
        // The recurring job the sample query names, so the read of one recurring job answers it, and the list holds one.
        await DashboardAccessTests.StoreSampleRecurringJobAsync(store);
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");

        foreach (var path in document.GetProperty("paths").EnumerateObject().Where(p => p.Value.TryGetProperty("get", out _)))
        {
            var content = path.Value.GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("content");
            var mediaType = content.EnumerateObject().Should().ContainSingle(path.Name).Subject;
            var requestPath = routeValues.Aggregate(path.Name, (p, v) => p.Replace("{" + v.Key + "}", v.Value, StringComparison.Ordinal));
            if (mediaType.Name == EventStream.ContentType)
            {
                // Each event's data answers with the properties of its name's schema: the overview stream's first event is
                // an overview, a job stream's a job and then a log.
                (string Event, string Schema)[] first = path.Name switch
                {
                    "/events" => [("overview", "Overview")],
                    "/nodes/events" => [("nodes", "NodeList")],
                    _ => [("job", "JobStreamDetail"), ("log", "JobLogUpdate")],
                };
                await using var stream = await app.OpenStreamAsync("/jobs/api" + requestPath);
                foreach (var (name, schema) in first)
                {
                    var message = await stream.ReadAsync();
                    while (message.IsComment)
                    {
                        message = await stream.ReadAsync();
                    }

                    message.Event.Should().Be(name, path.Name);
                    using var data = JsonDocument.Parse(message.Data!);
                    ShouldMatch(data.RootElement, schemas.GetProperty(schema), schemas, $"{path.Name} {name} event");
                }

                continue;
            }

            mediaType.Name.Should().Be("application/json", path.Name);
            var response = await Json.ReadAsync(await app.GetAsync("/jobs/api" + requestPath + DashboardAccessTests.SampleQuery(requestPath)));
            ShouldMatch(response, Resolve(mediaType.Value.GetProperty("schema"), schemas), schemas, path.Name);
        }
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public async Task AJobsDetail_WithALogAndProgressAndWithout_AnswersWithTheDocumentedProperties_AndOnlyDocumentedLevels()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var (logged, _) = await JobsApiChecks.LoggedJobAsync(store);
        var plain = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", TestContext.Current.CancellationToken)).JobId;
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var detailSchema = Resolve(
            document.GetProperty("paths").GetProperty("/jobs/{id}").GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema"),
            schemas);
        var levels = schemas.GetProperty("JobLogLine").GetProperty("properties").GetProperty("level").GetProperty("enum")
            .EnumerateArray().Select(l => l.GetString()).ToList();

        var withLog = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + logged.Value));
        var without = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + plain.Value));

        withLog.GetProperty("log").GetProperty("lines").GetArrayLength().Should().BeGreaterThan(0, "the walk below reaches the lines' schema");
        withLog.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Object, "the walk below reaches the progress's schema");
        ShouldMatch(withLog, detailSchema, schemas, "a detail with a log and progress");
        ShouldMatch(without, detailSchema, schemas, "a detail without either");
        without.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null);
        withLog.GetProperty("log").GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("level").GetString())
            .Should().BeSubsetOf(levels, "every level shown is one the document lists");
        levels.Should().BeEquivalentTo(
            Enum.GetValues<Microsoft.Extensions.Logging.LogLevel>().Where(l => l != Microsoft.Extensions.Logging.LogLevel.None).Select(LogLevelText.ToText),
            "the document lists exactly the names the dashboard writes");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    public async Task TheJobsList_AndADetailsChildren_WithProgressAndWithout_AnswerWithTheDocumentedProperties()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var (logged, _) = await JobsApiChecks.LoggedJobAsync(store);
        var child = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: logged), "client", ct)).JobId;
        var run = (await store.ClaimJobByIdAsync(child, "node-a", TimeSpan.FromMinutes(1), ct)).Claimed!;
        (await store.SetJobProgressAsync(child, run.LeaseToken, 0.25, "a quarter", ct)).Should().BeTrue();
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: logged), "client", ct);
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        Func<string, JsonElement> schemaOf = path => Resolve(
            document.GetProperty("paths").GetProperty(path).GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema"),
            schemas);

        var list = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs"));
        var detail = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + logged.Value));

        list.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("progress").ValueKind).Should().Contain(
            [JsonValueKind.Object, JsonValueKind.Null], "the walk below reaches a listed progress and a listed null");
        detail.GetProperty("children").EnumerateArray().Select(j => j.GetProperty("progress").ValueKind).Should().Contain(
            [JsonValueKind.Object, JsonValueKind.Null], "the walk below reaches a child's progress and a child's null");
        ShouldMatch(list, schemaOf("/jobs"), schemas, "the jobs list");
        ShouldMatch(detail, schemaOf("/jobs/{id}"), schemas, "a detail with children");
        var fraction = schemas.GetProperty("JobSummaryProgress").GetProperty("properties").GetProperty("fraction");
        (fraction.GetProperty("minimum").GetDouble(), fraction.GetProperty("maximum").GetDouble()).Should().Be((0, 1), "the document bounds the fraction as the dashboard does");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-317")]
    public async Task EachRelation_EveryConditionABatchAndAParentGone_AnswersWithTheDocumentedProperties_InTheDetailAndTheStream()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", ct)).JobId;
        var samples = new List<JobId> { parent };
        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion })
        {
            samples.Add((await store.CreateContinuationAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), condition, "client", ct))!.JobId);
        }

        var batch = await store.CreateBatchAsync(
            new NewBatch(
                "nightly-export",
                [new NewJob("PlainJob", "{}", "batch")],
                [
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchCompleted),
                ]),
            "client",
            ct);
        samples.AddRange([batch.Members[0].JobId, .. batch.Continuations.Select(c => c.JobId)]);
        var gone = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", ct)).JobId;
        samples.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: gone), "client", ct)).JobId);
        (await store.DeleteJobAsync(gone, "operator", ct)).Should().NotBeNull();
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var detailSchema = Resolve(
            document.GetProperty("paths").GetProperty("/jobs/{id}").GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema"),
            schemas);
        var conditions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in samples)
        {
            var detail = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + id.Value));
            await using var stream = await app.OpenJobStreamAsync(id);
            var job = await stream.NextEventAsync("job");

            ShouldMatch(detail, detailSchema, schemas, $"the detail of {id}");
            ShouldMatch(job, schemas.GetProperty("JobStreamDetail"), schemas, $"the job event of {id}");
            if (detail.GetProperty("continuationCondition").GetString() is { } condition)
            {
                conditions.Add(condition);
            }
        }

        var documented = schemas.GetProperty("ContinuationCondition").GetProperty("enum").EnumerateArray().Select(v => v.GetString()).ToList();
        conditions.Should().BeEquivalentTo(documented, "the samples show every documented condition");
        documented.Should().BeEquivalentTo(Enum.GetValues<ContinuationCondition>().Select(ContinuationConditionText.ToText), "the document lists exactly the names the dashboard writes");
        schemas.GetProperty("JobBatch").GetProperty("properties").GetProperty("state").GetProperty("enum").EnumerateArray().Select(v => v.GetString())
            .Should().BeEquivalentTo(Enum.GetValues<BatchState>().Select(BatchStateText.ToText));
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + batch.Members[0].JobId.Value))).GetProperty("batch").ValueKind
            .Should().Be(JsonValueKind.Object, "the walk above reached the batch's schema");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-318")]
    public async Task AJobWithALinkAndOneWithout_AnswerWithTheDocumentedProperties_InTheDetailAndTheStream()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path).AddJobLink<SendWelcomeEmail>("Open the customer", job => new Uri($"https://crm.example/customers/{Uri.EscapeDataString(job.Email)}")),
            b => b.AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var linked = (await store.CreateJobAsync(new NewJob("send-welcome-email", "{\"Email\":\"ana@example.com\"}", "default"), "client", ct)).JobId;
        var plain = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", ct)).JobId;
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var detailSchema = Resolve(
            document.GetProperty("paths").GetProperty("/jobs/{id}").GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema"),
            schemas);

        foreach (var (id, kind) in new[] { (linked, JsonValueKind.Object), (plain, JsonValueKind.Null) })
        {
            var detail = await Json.ReadAsync(await app.GetAsync("/jobs/api/jobs/" + id.Value));
            await using var stream = await app.OpenJobStreamAsync(id);
            var job = await stream.NextEventAsync("job");

            detail.GetProperty("link").ValueKind.Should().Be(kind, "the walk reaches the link's schema and its null");
            ShouldMatch(detail, detailSchema, schemas, $"the detail of {id}");
            ShouldMatch(job, schemas.GetProperty("JobStreamDetail"), schemas, $"the job event of {id}");
            job.GetProperty("link").GetRawText().Should().Be(detail.GetProperty("link").GetRawText(), "the stream carries the detail's link");
        }

        var text = schemas.GetProperty("JobLink").GetProperty("properties").GetProperty("text");
        text.GetProperty("maxLength").GetInt32().Should().Be(BellhopDashboardConventionBuilder.MaxLinkTextLength, "the document bounds the text as AddJobLink does");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-525")]
    public async Task TheStoreReset_NoneUnacknowledgedAndAcknowledged_AnswersWithTheDocumentedProperties()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), b => ResetRecordingStore.Decorate(b), recordingStore: false);
        await app.StartAsync();
        var resets = ResetRecordingStore.Of(app);
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var schema = Resolve(
            document.GetProperty("paths").GetProperty("/store/reset").GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema"),
            schemas);
        var shown = new List<string>();

        foreach (var step in new[] { "none", "unacknowledged", "acknowledged" })
        {
            switch (step)
            {
                case "unacknowledged":
                    resets.Record(DashboardAccessTests.SampleResetAt);
                    break;
                case "acknowledged":
                    (await resets.AcknowledgeResetAsync(DashboardAccessTests.SampleResetAt, TestContext.Current.CancellationToken)).Outcome
                        .Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
                    break;
            }

            var reset = await Json.ReadAsync(await app.GetAsync("/jobs/api/store/reset"));

            ShouldMatch(reset, schema, schemas, $"the store reset, {step}");
            shown.Add(reset.GetRawText());
        }

        shown.Should().OnlyHaveUniqueItems("each step answers differently");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task EveryJsonAnswer_AProblemIncluded_TellsTheBrowserNotToSniffItsType()
    {
        await using var app = TestApp.Create(
            "Development", a => a.MapBellhopDashboard(TestApp.Path), DashboardAccessTests.SampleRegistrations, recordingStore: false);
        await app.StartAsync();
        var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app);
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app);
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        // The document does not list itself.
        var answered = new List<(string Path, HttpStatusCode Status)>
        {
            ("/openapi.json", HttpStatusCode.OK), ("/jobs?limit=0", HttpStatusCode.BadRequest), ("/jobs/ABC", HttpStatusCode.NotFound),
        };
        foreach (var path in document.GetProperty("paths").EnumerateObject().Where(p => p.Value.TryGetProperty("get", out _)))
        {
            var content = path.Value.GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("content");
            if (content.TryGetProperty(EventStream.ContentType, out _))
            {
                continue;
            }

            var requestPath = routeValues.Aggregate(path.Name, (p, v) => p.Replace("{" + v.Key + "}", v.Value, StringComparison.Ordinal));
            answered.Add((requestPath + DashboardAccessTests.SampleQuery(requestPath), HttpStatusCode.OK));
        }

        answered.Select(a => a.Path).Should().Contain(
            ["/jobs", "/jobs/" + routeValues[DashboardJobs.IdParameter], "/overview", "/access", "/openapi.json"], "every JSON read is in the run");
        foreach (var (path, status) in answered)
        {
            using var response = await app.GetAsync("/jobs/api" + path);

            response.StatusCode.Should().Be(status, path);
            (response.Headers.TryGetValues("X-Content-Type-Options", out var sniffing) ? sniffing : []).Should().Equal(["nosniff"], path);
        }

        // Every action, served and refused.
        foreach (var (path, body) in bodies)
        {
            foreach (var (sent, status) in new[] { (body, DashboardAccessTests.Performed(path)), ("[]", HttpStatusCode.BadRequest) })
            {
                using var response = await app.SendAsync(HttpMethod.Post, path, body: sent);

                response.StatusCode.Should().Be(status, path);
                (response.Headers.TryGetValues("X-Content-Type-Options", out var sniffing) ? sniffing : []).Should().Equal(["nosniff"], path);
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    public async Task EveryDocumentedAction_TakesExactlyItsDocumentedBody_AndAnswersWithTheDocumentedProperties()
    {
        // Accepting API keys, so a key can be created; each action is performed once here.
        await using var app = TestApp.Create(
            "Development", a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey(), DashboardAccessTests.SampleRegistrations, recordingStore: false);
        await app.StartAsync();
        var bodies = new Dictionary<string, string>(await DashboardAccessTests.SampleBodiesAsync(app), StringComparer.Ordinal)
        {
            [TestApp.Path + DashboardAccessTests.KeyCreate] = OperateApiChecks.Body(("name", "documented-key"), ("scope", "view")),
        };
        var document = await Json.ReadAsync(await app.GetAsync("/jobs/api/openapi.json"));
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var actions = document.GetProperty("paths").EnumerateObject().Where(p => p.Value.TryGetProperty("post", out _)).ToList();
        actions.Select(a => "/jobs/api" + a.Name).Should().BeEquivalentTo(bodies.Keys, "every documented action is in the run");

        foreach (var action in actions)
        {
            var path = "/jobs/api" + action.Name;
            var operation = action.Value.GetProperty("post");
            var request = Resolve(operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema"), schemas);
            var documented = request.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
            var required = request.GetProperty("required").EnumerateArray().Select(r => r.GetString()!).ToList();
            // As nodes, since a launch's payload is an object.
            var sample = JsonSerializer.Deserialize<Dictionary<string, JsonNode?>>(bodies[path])!;
            sample.Keys.Should().BeSubsetOf(documented, path);

            // Every documented property is taken, a null one as not given.
            var full = documented.ToDictionary(p => p, p => sample.GetValueOrDefault(p));
            using (var response = await app.SendAsync(HttpMethod.Post, path, body: JsonSerializer.Serialize(full)))
            {
                var performed = DashboardAccessTests.Performed(path);
                var json = await Json.ReadAsync(response, performed);
                ShouldMatch(json, Resolve(operation.GetProperty("responses").GetProperty(((int)performed).ToString(CultureInfo.InvariantCulture)).GetProperty("content")
                    .GetProperty("application/json").GetProperty("schema"), schemas), schemas, path);
            }

            // No other property is.
            var extra = new Dictionary<string, JsonNode?>(sample) { ["undocumented"] = "x" };
            (await ProblemAsync(app, path, JsonSerializer.Serialize(extra), HttpStatusCode.BadRequest)).Should().Contain("does not take", path);

            // And each required one must be given.
            foreach (var property in required)
            {
                var without = sample.Where(p => p.Key != property).ToDictionary(p => p.Key, p => p.Value);
                (await ProblemAsync(app, path, JsonSerializer.Serialize(without), HttpStatusCode.BadRequest)).Should().Contain(property, path);
            }
        }
    }

    private static async Task<string> ProblemAsync(TestApp app, string path, string body, HttpStatusCode status)
    {
        using var response = await app.SendAsync(HttpMethod.Post, path, body: body);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(status, "{0} {1} answered {2}", path, body, text);
        using var problem = JsonDocument.Parse(text);
        return problem.RootElement.GetProperty("detail").GetString()!;
    }

    /// <summary>
    /// The value has exactly the documented properties, all required, and so does every object nested in it whose
    /// schema the document names.
    /// </summary>
    private static void ShouldMatch(JsonElement value, JsonElement schema, JsonElement schemas, string at)
    {
        // A nullable reference: null where the document allows it, else the referenced schema.
        if (schema.TryGetProperty("anyOf", out var anyOf))
        {
            var branches = anyOf.EnumerateArray().ToList();
            var isNull = (JsonElement b) => b.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "null";
            if (value.ValueKind == JsonValueKind.Null)
            {
                branches.Should().Contain(b => isNull(b), at);
                return;
            }

            ShouldMatch(value, Resolve(branches.Should().ContainSingle(b => !isNull(b), at).Subject, schemas), schemas, at);
            return;
        }

        if (schema.TryGetProperty("properties", out var properties))
        {
            value.ValueKind.Should().Be(JsonValueKind.Object, at);
            var documented = properties.EnumerateObject().Select(p => p.Name).ToList();
            value.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(documented, at);
            schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().BeEquivalentTo(documented, at);
            foreach (var property in properties.EnumerateObject())
            {
                ShouldMatch(value.GetProperty(property.Name), Resolve(property.Value, schemas), schemas, $"{at}.{property.Name}");
            }
        }
        else if (schema.TryGetProperty("items", out var items) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                ShouldMatch(item, Resolve(items, schemas), schemas, $"{at}[]");
            }
        }
    }

    private static JsonElement Resolve(JsonElement schema, JsonElement schemas) =>
        schema.TryGetProperty("$ref", out var reference) ? schemas.GetProperty(reference.GetString()!.Split('/')[^1]) : schema;

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task TheDocumentsServer_FollowsThePathBase()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), pipeline: a => a.UsePathBase("/base"));
        await app.StartAsync();

        var document = await Json.ReadAsync(await app.GetAsync("/base/jobs/api/openapi.json"));

        document.GetProperty("servers")[0].GetProperty("url").GetString().Should().Be("/base/jobs/api");
    }

    public static TheoryData<string> Registrations => ["none", "client", "worker"];

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "REQ-51")]
    public async Task TheDashboardIsServed_ExactlyWhenMapped_WhateverIsRegistered(string registration)
    {
        Action<BellhopBuilder> register = registration switch
        {
            "client" => b => b.AddClient(),
            "worker" => b => b.AddWorker(),
            _ => _ => { },
        };
        await using var mapped = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy), register);
        await using var unmapped = TestApp.Create("Production", bellhop: register);
        await mapped.StartAsync();
        await unmapped.StartAsync();

        (await mapped.GetAsync("/jobs/api/access", _staff)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await mapped.GetAsync("/jobs/api/openapi.json", _staff)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await mapped.GetAsync("/jobs/api/access", _other)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var unmappedPath = (await unmapped.GetAsync("/not-mapped", _staff)).StatusCode;
        (await unmapped.GetAsync("/jobs/api/access", _staff)).StatusCode.Should().Be(unmappedPath);
        unmapped.DashboardEndpoints().Should().BeEmpty();
    }

    private static string Handler() => "dashboard";
}
