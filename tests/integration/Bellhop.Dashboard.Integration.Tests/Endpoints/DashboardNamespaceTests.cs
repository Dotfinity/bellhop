using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// Applications A and B share one in-memory store under namespaces orders and billing, each with its dashboard. A's
/// dashboard answers for a job id or a recurring job name that exists only in B's namespace exactly as for one that never
/// existed, lists and counts nothing of B's, and its actions by id or name change nothing of B's. What the store shares
/// by name, queue pauses and the notification lease, rules and deliveries, both dashboards show and change alike.
/// </summary>
public sealed class DashboardNamespaceTests
{
    private const string _path = "/jobs";
    private const string _jobName = "send-welcome-email";

    private static readonly JobId _neverCreated = new("0000000000000999999");

    private static readonly Principal _operator = OperateApi.Operator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task AsJobDetail_OfAnIdOnlyBHolds_AnswersExactlyAsForAnIdNeverCreated()
    {
        await using var apps = await Apps.StartAsync();
        var aJob = await Apps.CreateAsync(apps.A, "a1@example.com");
        var bOnly = new List<JobId>
        {
            await Apps.CreateAsync(apps.B, "b1@example.com"),
            await Apps.DeadLetteredAsync(apps.B, "b2@example.com"),
            await Apps.SucceededAsync(apps.B, "b3@example.com"),
            (await JobsApiChecks.LoggedJobAsync(apps.B)).Id,
        };

        var unknown = await Apps.GetAsync(apps.AppA, $"jobs/{_neverCreated.Value}");
        unknown.Status.Should().Be(HttpStatusCode.NotFound);
        foreach (var id in bOnly)
        {
            (await Apps.GetAsync(apps.AppA, $"jobs/{id.Value}")).Should().Be(unknown, "job {0} exists only in B's namespace, and A's answer must not tell", id);
            (await Apps.GetAsync(apps.AppB, $"jobs/{id.Value}")).Status.Should().Be(HttpStatusCode.OK, "B's dashboard shows B's job {0}", id);
        }

        (await Apps.GetAsync(apps.AppB, $"jobs/{aJob.Value}")).Should().Be(await Apps.GetAsync(apps.AppB, $"jobs/{_neverCreated.Value}"), "and the other way round");
        (await Apps.ReadAsync(apps.AppA, $"jobs/{aJob.Value}")).GetRawText().Should().Contain("a1@example.com");
        (await Apps.ReadAsync(apps.AppB, $"jobs/{bOnly[^1].Value}")).GetProperty("progress").GetProperty("message").GetString()
            .Should().Be("sent 1 of 2 parts", "B's dashboard shows the log and progress of B's job that A's does not tell of");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-316")]
    public async Task AsJobStream_OfAnIdOnlyBHolds_AnswersExactlyAsTheDetailOfAnIdNeverCreated_WhileBsOpens()
    {
        await using var apps = await Apps.StartAsync();
        var aJob = await Apps.CreateAsync(apps.A, "a1@example.com");
        var bOnly = new List<JobId>
        {
            await Apps.CreateAsync(apps.B, "b1@example.com"),
            await Apps.DeadLetteredAsync(apps.B, "b2@example.com"),
            (await JobsApiChecks.LoggedJobAsync(apps.B)).Id,
        };

        var unknown = await Apps.GetAsync(apps.AppA, $"jobs/{_neverCreated.Value}");
        unknown.Status.Should().Be(HttpStatusCode.NotFound);
        (await Apps.GetAsync(apps.AppA, $"jobs/{_neverCreated.Value}/events")).Should().Be(unknown, "an id never created has no stream");
        foreach (var id in bOnly)
        {
            (await Apps.GetAsync(apps.AppA, $"jobs/{id.Value}/events")).Should().Be(unknown, "job {0} exists only in B's namespace, and A's stream must not tell", id);
            using var bs = await apps.AppB.SendAsync(HttpMethod.Get, $"{_path}/api/jobs/{id.Value}/events", _operator);
            (bs.StatusCode, bs.Content.Headers.ContentType?.MediaType).Should().Be((HttpStatusCode.OK, EventStream.ContentType), "B's dashboard streams B's job {0}", id);
        }

        (await Apps.GetAsync(apps.AppB, $"jobs/{aJob.Value}/events")).Should().Be(await Apps.GetAsync(apps.AppB, $"jobs/{_neverCreated.Value}"), "and the other way round");
        await using var aStream = await apps.AppA.OpenJobStreamAsync(aJob, _operator);
        (await aStream.NextEventAsync("job")).GetRawText().Should().Contain("a1@example.com", "A's dashboard streams A's job");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-317")]
    public async Task AJobOfAsWhoseParentOrBatchIdNamesBs_ShowsNoParentOrBatch_AndNothingOfBs_InItsDetailOrStream()
    {
        const string BName = "zq-b-only-job";
        const string BBatchName = "zq-b-only-batch";
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var b = root.ForNamespace("billing");
        var bJob = (await ((IJobStore)b).CreateJobAsync(new NewJob(BName, "{}", "default"), "client", Ct)).JobId;
        var bBatch = (await ((IJobStore)b).CreateBatchAsync(new NewBatch(BBatchName, [new NewJob(BName, "{}", "default")], []), "client", Ct)).BatchId!;
        (await ((IJobStore)b).GetBatchAsync(bBatch, Ct)).Should().NotBeNull("the batch id names B's batch");
        var a = new ObservedStore(root.ForNamespace("orders"));
        await using var app = TestApp.Create(
            "Production",
            map => map.MapBellhopDashboard(_path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            bellhop => bellhop.UseStore(a).Configure(o => o.Namespace = "orders").AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();

        // A raw write: a job created with B's job id as its parent, and one a store double gives B's batch id.
        var childOfBs = (await ((IJobStore)a).CreateJobAsync(new NewJob(_jobName, "{\"Email\":\"a1@example.com\"}", "default", parentId: bJob), "client", Ct)).JobId;
        var inBsBatch = await Apps.CreateAsync(a, "a2@example.com");
        a.ChangeJob = job => job.Id != inBsBatch ? job : new JobInfo
        {
            Id = job.Id, Name = job.Name, State = job.State, Queue = job.Queue, Payload = job.Payload, CreatedAt = job.CreatedAt, BatchId = bBatch,
        };

        foreach (var (id, property, value) in new[] { (childOfBs, "parent", bJob.Value), (inBsBatch, "batch", bBatch) })
        {
            var detail = await Apps.GetAsync(app, $"jobs/{id.Value}");
            await using var stream = await app.OpenJobStreamAsync(id, _operator);
            var job = await stream.NextEventAsync("job");

            detail.Status.Should().Be(HttpStatusCode.OK, detail.Body);
            using var shown = JsonDocument.Parse(detail.Body);
            foreach (var (what, json) in new[] { ("detail", shown.RootElement), ("stream's job event", job) })
            {
                json.GetProperty(property + "Id").GetString().Should().Be(value, "the {0} keeps the id it holds", what);
                json.GetProperty(property).ValueKind.Should().Be(JsonValueKind.Null, "the {0} shows nothing of B's {1}", what, property);
                json.GetRawText().Should().NotContain("zq-b-", "the {0} holds no name of B's", what);
            }

            detail.Body.Should().NotContain("billing").And.NotContain("\"open\"", "nor B's batch state");
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task AsListsFiltersAndOverview_ShowNothingOfBs_AndBsShowOnlyBs()
    {
        await using var apps = await Apps.StartAsync();
        var aJob = await Apps.CreateAsync(apps.A, "a1@example.com", queue: "a-queue");
        var bParent = await Apps.CreateAsync(apps.B, "b1@example.com");
        var bChild = (await apps.B.CreateContinuationAsync(
            new NewJob(_jobName, "{\"Email\":\"b2@example.com\"}", "default", parentId: bParent), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
        var bJobs = new[] { bParent, bChild, await Apps.DeadLetteredAsync(apps.B, "b3@example.com"), await Apps.SucceededAsync(apps.B, "b4@example.com") };
        await apps.A.RecordHeartbeatAsync(new NodeHeartbeat("node-a", [_jobName]), Ct);
        await apps.B.RecordHeartbeatAsync(new NodeHeartbeat("node-b", [_jobName]), Ct);

        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, "jobs")).Should().Equal(aJob.Value);
        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, "jobs?state=deadLettered")).Should().BeEmpty();
        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, "jobs?queue=default")).Should().BeEmpty("B's jobs in the queue of that name are B's");
        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, $"jobs?name={_jobName}")).Should().Equal(aJob.Value);
        (await Apps.GetAsync(apps.AppA, $"jobs?parent={bParent.Value}")).Should().Be(
            await Apps.GetAsync(apps.AppA, $"jobs?parent={_neverCreated.Value}"), "B's parent is as unknown to A as one never created");
        JobsApi.Ids(await Apps.ReadAsync(apps.AppB, $"jobs?parent={bParent.Value}")).Should().Equal(bChild.Value);
        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, $"jobs?after={bJobs[^1].Value}")).Should().Equal([aJob.Value], "a page after B's id lists A's older job alone");
        JobsApi.Ids(await Apps.ReadAsync(apps.AppB, "jobs")).Should().BeEquivalentTo(bJobs.Select(id => id.Value));

        var aOverview = await Apps.ReadAsync(apps.AppA, "overview");
        aOverview.GetProperty("counts").EnumerateObject().Select(p => (p.Name, p.Value.GetInt64()))
            .Should().OnlyContain(p => p.Item2 == (p.Name == "enqueued" ? 1 : 0), "A counts A's one enqueued job alone");
        aOverview.GetProperty("recent").GetProperty("succeeded").GetInt64().Should().Be(0);
        Nodes(aOverview).Should().Equal(["node-a"], "B's node is not A's");
        var bOverview = await Apps.ReadAsync(apps.AppB, "overview");
        bOverview.GetProperty("counts").GetProperty("enqueued").GetInt64().Should().Be(1);
        bOverview.GetProperty("counts").GetProperty("awaiting").GetInt64().Should().Be(1);
        bOverview.GetProperty("recent").GetProperty("succeeded").GetInt64().Should().Be(1);
        Nodes(bOverview).Should().Equal(["node-b"]);

        Queues(await Apps.ReadAsync(apps.AppA, "queues")).Should().Equal(("a-queue", 1L, false));
        Queues(await Apps.ReadAsync(apps.AppB, "queues")).Should().Equal(("default", 1L, false));
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task AsRecurringPageAndActionsOnBsRecurringJob_AnswerExactlyAsForAnUnknownName_AndLeaveItAsItWas()
    {
        await using var apps = await Apps.StartAsync();
        await Apps.ManagerOf(apps.AppB).AddAsync("nightly", "0 3 * * *", new SendWelcomeEmail("b@example.com"), ct: Ct);
        var before = await apps.B.GetRecurringJobsAsync(Ct);

        Names(await Apps.ReadAsync(apps.AppA, "recurring")).Should().BeEmpty("the recurring job is B's");
        Names(await Apps.ReadAsync(apps.AppB, "recurring")).Should().Equal("nightly");
        foreach (var (action, body) in new[]
        {
            ("recurring/trigger", "{{\"name\":\"{0}\"}}"),
            ("recurring/pause", "{{\"name\":\"{0}\"}}"),
            ("recurring/resume", "{{\"name\":\"{0}\"}}"),
            ("recurring/edit", "{{\"name\":\"{0}\",\"schedule\":\"0 4 * * *\",\"timeMode\":\"utc\"}}"),
        })
        {
            var unknown = await Apps.PostAsync(apps.AppA, action, string.Format(CultureInfo.InvariantCulture, body, "never-defined"));
            var bs = await Apps.PostAsync(apps.AppA, action, string.Format(CultureInfo.InvariantCulture, body, "nightly"));

            unknown.Status.Should().Be(HttpStatusCode.NotFound, "{0} of an unknown name: {1}", action, unknown.Body);
            bs.Should().Be(unknown, "A's {0} of B's job answers as for a name never defined", action);
        }

        (await apps.B.GetRecurringJobsAsync(Ct)).Should().Equal(before, "no action of A changed B's job");
        (await apps.B.AllOccurrencesAsync("nightly", Ct)).Should().BeEmpty("A's trigger created nothing in B");
        (await apps.A.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        (await apps.A.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();

        var paused = await Apps.PostAsync(apps.AppB, "recurring/pause", "{\"name\":\"nightly\"}");
        paused.Status.Should().Be(HttpStatusCode.OK, paused.Body);
        (await apps.B.GetRecurringJobsAsync(Ct)).Single().State.Should().Be(RecurringJobState.Paused, "B's dashboard acts on B's job");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task AsDeadLetterRequeue_RequeuesOnlyAs_ButAQueuePauseFromEitherDashboardIsTheStoresAndShowsInBoth()
    {
        await using var apps = await Apps.StartAsync();
        var bDead = await Apps.DeadLetteredAsync(apps.B, "b1@example.com");
        var aDead = await Apps.DeadLetteredAsync(apps.A, "a1@example.com");
        var bWaiting = await Apps.CreateAsync(apps.B, "b2@example.com");

        var requeued = await Apps.ActAsync(apps.AppA, "dead-letters/requeue", $"{{\"name\":\"{_jobName}\"}}");
        requeued.GetProperty("requeued").GetInt32().Should().Be(1, "A requeues A's one dead letter");
        (await apps.A.GetJobAsync(aDead, Ct))!.State.Should().Be(JobState.Enqueued);
        (await apps.B.GetJobAsync(bDead, Ct))!.State.Should().Be(JobState.DeadLettered, "B's dead letter of that name is B's");

        (await Apps.ActAsync(apps.AppA, "queues/pause", "{\"queue\":\"default\"}")).GetProperty("changed").GetBoolean().Should().BeTrue();
        Queues(await Apps.ReadAsync(apps.AppB, "queues")).Should().Equal([("default", 1L, true)], "a queue pause is the store's, by name");
        (await apps.B.ClaimJobByIdAsync(bWaiting, "worker-b", TimeSpan.FromMinutes(1), Ct)).Outcome
            .Should().Be(JobClaimByIdOutcome.ProcessingControls, "A's pause holds B's job back too");
        (await Apps.ActAsync(apps.AppB, "queues/pause", "{\"queue\":\"default\"}")).GetProperty("changed").GetBoolean()
            .Should().BeFalse("the shared queue is paused already");
        (await Apps.ActAsync(apps.AppB, "queues/resume", "{\"queue\":\"default\"}")).GetProperty("changed").GetBoolean().Should().BeTrue();
        Queues(await Apps.ReadAsync(apps.AppA, "queues")).Should().Equal([("default", 1L, false)], "B's resume is A's too");

        (await Apps.ActAsync(apps.AppB, "dead-letters/requeue", $"{{\"name\":\"{_jobName}\"}}")).GetProperty("requeued").GetInt32().Should().Be(1);
        (await apps.B.GetJobAsync(bDead, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task TheNotificationsPage_ShowsTheStoresOneLeaseAndRules_InBothDashboards()
    {
        await using var apps = await Apps.StartAsync();
        var lease = (await apps.B.HoldNotificationLeaseAsync("alerts-b", TimeSpan.FromMinutes(5), Ct))!;
        var rule = new PublishedNotificationRule(
            new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" }, NotificationRuleOrigin.Code, false);
        (await apps.B.PublishNotificationRulesAsync(lease.Token, [rule], Ct)).Should().BeTrue();

        var aPage = await Apps.ReadAsync(apps.AppA, "notifications");
        var bPage = await Apps.ReadAsync(apps.AppB, "notifications");

        aPage.GetProperty("lease").GetProperty("node").GetString().Should().Be("alerts-b", "the lease is the store's, held for every namespace");
        aPage.GetProperty("published").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("name").GetString())
            .Should().Equal(["dead-letters"], "the rules are the store's");
        aPage.GetRawText().Should().Be(bPage.GetRawText(), "both dashboards show the one shared state");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-405")]
    public async Task AsReadsOfAsHttpJob_StillMaskItsSensitiveHeader_AndBsDashboardAnswersAsForAnUnknownId()
    {
        await using var apps = await Apps.StartAsync();
        const string Stored = """{"url": "https://a.example/", "headers": {"X-Api-Key": "CANARY", "X-Trace": "shown"}, "sensitiveHeaders": ["X-Api-Key"]}""";
        var id = (await apps.A.CreateJobAsync(
            new NewJob(HttpRequestJob.JobName, Stored.Replace("CANARY", SecretScan.CanaryHeaderValue, StringComparison.Ordinal), "default"), "writer", Ct)).JobId;

        var detail = await Apps.ReadAsync(apps.AppA, $"jobs/{id.Value}");
        var list = await Apps.GetAsync(apps.AppA, "jobs");

        var payload = detail.GetProperty("payload").GetString()!;
        payload.Should().NotContain(SecretScan.CanaryHeaderValue).And.Contain("***").And.Contain("shown");
        list.Body.Should().NotContain(SecretScan.CanaryHeaderValue);
        JobsApi.Ids(await Apps.ReadAsync(apps.AppA, "jobs")).Should().Equal(id.Value);
        (await Apps.GetAsync(apps.AppB, $"jobs/{id.Value}")).Should().Be(await Apps.GetAsync(apps.AppB, $"jobs/{_neverCreated.Value}"));
    }

    private static List<(string Name, long Depth, bool Paused)> Queues(JsonElement list) =>
        [.. list.GetProperty("queues").EnumerateArray().Select(q => (q.GetProperty("name").GetString()!, q.GetProperty("depth").GetInt64(), q.GetProperty("paused").GetBoolean()))];

    private static List<string> Names(JsonElement list) =>
        [.. list.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("name").GetString()!)];

    private static List<string> Nodes(JsonElement overview) =>
        [.. overview.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("node").GetString()!)];

    /// <summary>The two applications, their dashboards at <see cref="_path"/>, and the stores of their namespaces.</summary>
    private sealed class Apps : IAsyncDisposable
    {
        private Apps(InMemoryJobStore root, TestApp appA, TestApp appB)
        {
            AppA = appA;
            AppB = appB;
            A = root.ForNamespace("orders");
            B = root.ForNamespace("billing");
        }

        public TestApp AppA { get; }

        public TestApp AppB { get; }

        public IJobStore A { get; }

        public IJobStore B { get; }

        public static async Task<Apps> StartAsync()
        {
            var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var appA = Create(root, "orders");
            var appB = Create(root, "billing");
            await appA.StartAsync();
            await appB.StartAsync();
            return new Apps(root, appA, appB);
        }

        public static IRecurringJobManager ManagerOf(TestApp app) => app.App.Services.GetRequiredService<IRecurringJobManager>();

        public static async Task<JobId> CreateAsync(IJobStore store, string email, string queue = "default") =>
            (await store.CreateJobAsync(new NewJob(_jobName, $"{{\"Email\":\"{email}\"}}", queue), "client", Ct)).JobId;

        public static async Task<JobId> DeadLetteredAsync(IJobStore store, string email)
        {
            var id = await CreateAsync(store, email);
            var claim = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
            (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.PermanentFailure), Ct))
                .Should().NotBeNull();
            return id;
        }

        public static async Task<JobId> SucceededAsync(IJobStore store, string email)
        {
            var id = await CreateAsync(store, email);
            var claim = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
            (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            return id;
        }

        /// <summary><c>GET {Path}/api/{relative}</c> as the operator, read whole.</summary>
        public static async Task<Answer> GetAsync(TestApp app, string relative)
        {
            using var response = await app.SendAsync(HttpMethod.Get, $"{_path}/api/{relative}", _operator);
            return new Answer(response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync(Ct));
        }

        /// <summary><c>POST {Path}/api/{relative}</c> with the JSON body, as the operator, read whole.</summary>
        public static async Task<Answer> PostAsync(TestApp app, string relative, string body)
        {
            using var response = await app.SendAsync(HttpMethod.Post, $"{_path}/api/{relative}", _operator, body: body);
            return new Answer(response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync(Ct));
        }

        public static async Task<JsonElement> ReadAsync(TestApp app, string relative) => Parse(await GetAsync(app, relative), relative);

        public static async Task<JsonElement> ActAsync(TestApp app, string relative, string body) => Parse(await PostAsync(app, relative, body), relative);

        public async ValueTask DisposeAsync()
        {
            await AppA.DisposeAsync();
            await AppB.DisposeAsync();
        }

        private static JsonElement Parse(Answer answer, string relative)
        {
            answer.Status.Should().Be(HttpStatusCode.OK, "{0} answered {1}", relative, answer.Body);
            using var document = JsonDocument.Parse(answer.Body);
            return document.RootElement.Clone();
        }

        private static TestApp Create(InMemoryJobStore root, string ns) => TestApp.Create(
            "Production",
            app => app.MapBellhopDashboard(_path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            b => b.UseStore(root).Configure(o => o.Namespace = ns).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
    }

    private sealed record Answer(HttpStatusCode Status, string? MediaType, string Body);
}
