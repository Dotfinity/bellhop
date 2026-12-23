using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Two dashboards on one PostgreSQL database and schema, of applications under namespaces a and b. A dashboard shows and
/// acts on its own namespace's jobs only: asked by the id of a job only b has, a's dashboard answers exactly as for an
/// id that was never created, and its actions by name change nothing of b's.
/// </summary>
public sealed class NamespaceDashboardTests(PostgresServer server)
{
    private const string _name = "namespaced-job";

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ADashboardOfA_AskedByTheIdOfAJobOnlyBHas_AnswersExactlyAsForAnIdNeverCreated_InItsDetailAndItsListFilters()
    {
        await using var setup = await Setup.StartAsync(server);
        var (a, b) = (setup.A, setup.B);
        var (parent, child) = (setup.ParentInB, setup.ChildInB);
        var never = await GetAsync(a, $"jobs/{Setup.Never.Value}");

        never.Status.Should().Be(HttpStatusCode.NotFound);
        foreach (var onlyInB in new[] { parent, child, setup.DeadLetterInB })
        {
            var asked = await GetAsync(a, $"jobs/{onlyInB.Value}");

            (asked.Status, asked.MediaType).Should().Be((HttpStatusCode.NotFound, "application/problem+json"));
            asked.Body.Replace(onlyInB.Value, "ID", StringComparison.Ordinal).Should().Be(
                never.Body.Replace(Setup.Never.Value, "ID", StringComparison.Ordinal),
                "a's dashboard tells b's job {0} from a job never created by nothing it answers", onlyInB);
        }

        foreach (var filter in new[] { "parent", "after" })
        {
            var byB = await GetAsync(a, $"jobs?{filter}={parent.Value}");
            byB.Status.Should().Be(HttpStatusCode.OK);
            byB.Should().Be(await GetAsync(a, $"jobs?{filter}={Setup.Never.Value}"), "a's list filtered by {0} b's job lists as by an id never created", filter);
        }

        Ids((await GetAsync(a, "jobs")).Body).Should().BeEquivalentTo(setup.OfA.Select(id => id.Value), "a's list shows a's jobs only");
        Ids((await GetAsync(a, $"jobs?parent={parent.Value}")).Body).Should().BeEmpty();
        Ids((await GetAsync(b, $"jobs?parent={parent.Value}")).Body).Should().Equal([child.Value], "b's list filtered by b's parent finds b's child");
        var detail = await GetAsync(b, $"jobs/{parent.Value}");
        detail.Status.Should().Be(HttpStatusCode.OK, "b's dashboard shows b's job");
        using var document = JsonDocument.Parse(detail.Body);
        document.RootElement.GetProperty("payload").GetString().Should().Contain("\"b\"");
        (await GetAsync(b, $"jobs/{setup.OfA[0].Value}")).Status.Should().Be(HttpStatusCode.NotFound, "nor does b's dashboard show a's");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ADashboardOfA_ActingOnDeadLettersAndRecurringJobs_ChangesNothingOfB_AndAnswersForBsNamesAsForNamesNeverStored()
    {
        await using var setup = await Setup.StartAsync(server);
        var (a, b) = (setup.A, setup.B);
        await b.App.Services.GetRequiredService<IRecurringJobManager>().AddAsync("b-report", "0 5 * * *", new NamespacedJob("b", 0), ct: Ct);
        var recurringBefore = await setup.StoreOfB.GetRecurringJobsAsync(Ct);
        var jobsOfB = await setup.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'b'");

        var requeue = await PostAsync(a, "dead-letters/requeue", $"{{\"name\":\"{_name}\"}}");
        requeue.Status.Should().Be(HttpStatusCode.OK, requeue.Body);
        using (var answer = JsonDocument.Parse(requeue.Body))
        {
            answer.RootElement.GetProperty("requeued").GetInt32().Should().Be(1, "a requeues a's one dead-lettered job, not b's");
        }

        (await setup.StoreOfB.GetJobAsync(setup.DeadLetterInB, Ct))!.State.Should().Be(JobState.DeadLettered);
        (await setup.StoreOfA.GetJobAsync(setup.DeadLetterInA, Ct))!.State.Should().Be(JobState.Enqueued);

        foreach (var (action, body) in new[]
        {
            ("recurring/trigger", "{\"name\":\"NAME\"}"),
            ("recurring/pause", "{\"name\":\"NAME\"}"),
            ("recurring/resume", "{\"name\":\"NAME\"}"),
            ("recurring/edit", "{\"name\":\"NAME\",\"schedule\":\"0 6 * * *\"}"),
        })
        {
            var onB = await PostAsync(a, action, body.Replace("NAME", "b-report", StringComparison.Ordinal));
            var onNever = await PostAsync(a, action, body.Replace("NAME", "never-stored", StringComparison.Ordinal));

            onB.Status.Should().NotBe(HttpStatusCode.OK, "{0} finds no recurring job b-report in a ({1})", action, onB.Body);
            (onB.Status, onB.MediaType, onB.Body.Replace("b-report", "NAME", StringComparison.Ordinal))
                .Should().Be((onNever.Status, onNever.MediaType, onNever.Body.Replace("never-stored", "NAME", StringComparison.Ordinal)),
                    "{0} answers for b's recurring job as for a name never stored", action);
        }

        (await setup.StoreOfB.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(recurringBefore, "a's actions changed no recurring job of b");
        (await setup.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'b'")).Should().Be(jobsOfB, "no trigger in a created a job in b");
        (await GetAsync(a, "recurring")).Body.Should().NotContain("b-report", "a's recurring list holds none of b's");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "TECH-37")]
    public async Task AJobOfAsWhoseParentOrBatchIdNamesBs_ShowsNoParentOrBatch_AndNothingOfBs_InItsDetailOrStream()
    {
        const string BName = "zq-b-only-job";
        const string BBatchName = "zq-b-only-batch";
        await using var setup = await Setup.StartAsync(server);
        var bJob = (await setup.StoreOfB.CreateJobAsync(new NewJob(BName, "{}", "default"), "client", Ct)).JobId;
        var bBatch = (await setup.StoreOfB.CreateBatchAsync(new NewBatch(BBatchName, [new NewJob(BName, "{}", "default")], []), "client", Ct)).BatchId!;
        (await setup.StoreOfB.GetBatchAsync(bBatch, Ct)).Should().NotBeNull("the batch id names b's batch");
        (await setup.StoreOfA.GetBatchAsync(bBatch, Ct)).Should().BeNull("a's store does not read b's batch");

        // Raw writes: a job of a's created with b's job id as its parent, and one whose row is given b's batch id.
        var childOfBs = (await setup.StoreOfA.CreateJobAsync(
            new NewJob(_name, "{\"App\":\"a\",\"Number\":2}", "default", parentId: bJob), "client", Ct)).JobId;
        var inBsBatch = (await setup.StoreOfA.CreateJobAsync(new NewJob(_name, "{\"App\":\"a\",\"Number\":3}", "default"), "client", Ct)).JobId;
        await setup.Db.ExecuteAsync($"UPDATE bellhop.jobs SET batch_id = {long.Parse(bBatch, CultureInfo.InvariantCulture)} WHERE id = {long.Parse(inBsBatch.Value, CultureInfo.InvariantCulture)}");
        (await setup.StoreOfA.GetJobAsync(inBsBatch, Ct))!.BatchId.Should().Be(bBatch, "the row holds b's batch id");

        foreach (var (id, property, value) in new[] { (childOfBs, "parent", bJob.Value), (inBsBatch, "batch", bBatch) })
        {
            var detail = await GetAsync(setup.A, $"jobs/{id.Value}");
            await using var stream = await OpenJobStreamAsync(setup.A, id);
            var job = await stream.NextEventAsync("job");

            detail.Status.Should().Be(HttpStatusCode.OK, detail.Body);
            using var shown = JsonDocument.Parse(detail.Body);
            foreach (var (what, json) in new[] { ("detail", shown.RootElement), ("stream's job event", job) })
            {
                json.GetProperty(property + "Id").GetString().Should().Be(value, "the {0} keeps the id it holds", what);
                json.GetProperty(property).ValueKind.Should().Be(JsonValueKind.Null, "the {0} shows nothing of b's {1}", what, property);
                json.GetRawText().Should().NotContain("zq-b-", "the {0} holds no name of b's", what).And.NotContain("\"open\"", "nor b's batch state");
            }
        }

        var bDetail = await GetAsync(setup.B, $"jobs/{(await setup.StoreOfB.QueryJobsAsync(new JobQuery(names: [BName], queue: "default"), new JobIndexPage(10), Ct))[0].Id.Value}");
        bDetail.Body.Should().Contain(BBatchName, "b's own dashboard shows b's batch, so the names above would show if a read it");
    }

    private static async Task<EventStream> OpenJobStreamAsync(DashboardHost host, JobId id)
    {
        var path = $"{OperateApi.Path}/api/jobs/{id.Value}/events";
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        OperateApi.Viewer.Apply(request);
        var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        return await EventStream.FromAsync(response, path);
    }

    private static Task<(HttpStatusCode Status, string? MediaType, string Body)> GetAsync(DashboardHost host, string relative) =>
        SendAsync(host, new HttpRequestMessage(HttpMethod.Get, $"{OperateApi.Path}/api/{relative}"), OperateApi.Viewer);

    private static Task<(HttpStatusCode Status, string? MediaType, string Body)> PostAsync(DashboardHost host, string relative, string body) =>
        SendAsync(
            host,
            new HttpRequestMessage(HttpMethod.Post, $"{OperateApi.Path}/api/{relative}") { Content = new StringContent(body, Encoding.UTF8, "application/json") },
            OperateApi.Operator);

    private static async Task<(HttpStatusCode Status, string? MediaType, string Body)> SendAsync(DashboardHost host, HttpRequestMessage request, Principal principal)
    {
        using (request)
        {
            principal.Apply(request);
            using var response = await host.Client.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            SecretScan.Scan(text, $"The dashboard's response to {request.Method} {request.RequestUri}");
            return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, text);
        }
    }

    private static List<string> Ids(string list)
    {
        using var document = JsonDocument.Parse(list);
        return [.. document.RootElement.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("id").GetString()!)];
    }

    /// <summary>
    /// The database, a dashboard of each namespace, a store of each for seeding and reading, and the jobs: a has an
    /// enqueued job and a dead-lettered one; b has three enqueued jobs, a dead-lettered one, and a parent with a child.
    /// </summary>
    private sealed class Setup : IAsyncDisposable
    {
        /// <summary>An id of the store's form that was never created.</summary>
        public static readonly JobId Never = new("0000000000000009999");

        private PostgreSqlJobStore? _root;

        private Setup(TestDatabase db) => Db = db;

        public TestDatabase Db { get; }

        public DashboardHost A { get; private set; } = null!;

        public DashboardHost B { get; private set; } = null!;

        public IJobStore StoreOfA { get; private set; } = null!;

        public IJobStore StoreOfB { get; private set; } = null!;

        public List<JobId> OfA { get; } = [];

        public JobId DeadLetterInA { get; private set; } = null!;

        public JobId DeadLetterInB { get; private set; } = null!;

        public JobId ParentInB { get; private set; } = null!;

        public JobId ChildInB { get; private set; } = null!;

        public static async Task<Setup> StartAsync(PostgresServer server)
        {
            var setup = new Setup(await server.CreateDatabaseAsync());
            try
            {
                setup.A = await DashboardAsync(setup.Db, "a");
                setup.B = await DashboardAsync(setup.Db, "b");
                setup._root = setup.Db.CreateStore();
                setup.StoreOfA = setup._root.ForNamespace("a");
                setup.StoreOfB = setup._root.ForNamespace("b");

                setup.OfA.Add(await CreateAsync(setup.StoreOfA, "a", "default"));
                setup.DeadLetterInA = await DeadLetteredAsync(setup.StoreOfA, "a");
                setup.OfA.Add(setup.DeadLetterInA);
                for (var i = 0; i < 3; i++)
                {
                    await CreateAsync(setup.StoreOfB, "b", "default");
                }

                setup.DeadLetterInB = await DeadLetteredAsync(setup.StoreOfB, "b");
                setup.ParentInB = await CreateAsync(setup.StoreOfB, "b", "parents");
                setup.ChildInB = await CreateAsync(setup.StoreOfB, "b", "parents", setup.ParentInB);
                foreach (var onlyInB in new[] { setup.DeadLetterInB, setup.ParentInB, setup.ChildInB })
                {
                    (await setup.StoreOfA.GetJobAsync(onlyInB, Ct)).Should().BeNull("job {0} is b's only", onlyInB);
                }

                (await setup.StoreOfB.GetJobAsync(Never, Ct)).Should().BeNull();
                return setup;
            }
            catch
            {
                await setup.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (A is not null)
            {
                await A.DisposeAsync();
            }

            if (B is not null)
            {
                await B.DisposeAsync();
            }

            if (_root is not null)
            {
                await _root.DisposeAsync();
            }

            await Db.DisposeAsync();
        }

        private static Task<DashboardHost> DashboardAsync(TestDatabase db, string ns) =>
            DashboardHost.StartAsync(
                db.ConnectionString,
                bellhop: b =>
                {
                    b.Configure(o => o.Namespace = ns).AddClient().AddJob<NamespacedJob, NamespacedJobHandler>();
                    b.Services.AddSingleton(new NamespaceRecorder());
                },
                map: app => OperateApi.Map(app));

        private static async Task<JobId> CreateAsync(IJobStore store, string ns, string queue, JobId? parent = null) =>
            (await store.CreateJobAsync(new NewJob(_name, $"{{\"App\":\"{ns}\",\"Number\":1}}", queue, parentId: parent, maxAttempts: 1), "client", Ct)).JobId;

        private static async Task<JobId> DeadLetteredAsync(IJobStore store, string ns)
        {
            var id = await CreateAsync(store, ns, "dead");
            var claimed = (await store.ClaimJobAsync(new JobClaim($"node-{ns}", ["dead"], [_name], TimeSpan.FromMinutes(1)), Ct))!;
            claimed.Job.Id.Should().Be(id);
            (await store.EndRunAsync(id, claimed.LeaseToken, $"node-{ns}", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
            return id;
        }
    }
}
