using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The tags page's JSON API over the in-memory store, on a node that registers neither the client nor the worker: each
/// tag in use with its job, succeeded and dead-lettered counts, paged; the jobs list a tag links to; and the bulk
/// requeue, cancel and delete by tag with their counts, the 1000 jobs one request takes, the refusals and the audit entry.
/// </summary>
public sealed class DashboardTagsTests
{
    private static readonly Principal _operator = OperateApi.Operator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Actions => new("requeue", "cancel", "delete");

    // ---- The list ----

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "INV-301")]
    public async Task TheTagsList_ForAViewer_CountsEachTagsJobs_AJobWithBothTagsCountingInEach()
    {
        await using var app = await StartAsync();
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t1"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t1"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t1", "t2"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t2"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, []);

        var (status, body) = await GetAsync(app, "/api/tags", OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        Listed(body).Should().Equal(("t1", 3, 0, 0), ("t2", 2, 0, 0));
        body.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null, "no tag follows");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    public async Task ASucceededJob_CountsAsASuccessOnly_ADeadLetteredOneAsAFailureOnly_AndNoOtherStateCountsInEither()
    {
        await using var app = await StartAsync();
        await TaggedJobs.OneInEveryStateAsync(app.Memory, "t1");
        await TaggedJobs.InStateAsync(app.Memory, JobState.Succeeded, ["t2"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.DeadLettered, ["t3"]);

        var (_, body) = await GetAsync(app, "/api/tags", OperateApi.Viewer);

        Listed(body).Should().Equal(
            [("t1", Enum.GetValues<JobState>().Length, 1, 1), ("t2", 1, 1, 0), ("t3", 1, 0, 1)],
            "a failed job awaiting its retry, a cancelled job and every other state count in neither");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-167")]
    public async Task ATagTheRunningHandlerSets_IsListedWithItsJob()
    {
        await using var app = await StartAsync();
        var script = new FlowScript().On("tagging", (ctx, _, ct) => ctx.AddTagAsync("handled:yes", ct));
        await using var worker = await JobNode.StartAsync(app.Memory, worker: true, configure: b => b.AddFlowJobs(script));

        var id = (await worker.Client.EnqueueAsync(new FlowJob("tagging"), new EnqueueOptions { Tags = ["given"] }, Ct)).JobId;
        await Eventually.Async(
            () => app.Memory.GetJobAsync(id, Ct).GetAwaiter().GetResult()!.State == JobState.Succeeded,
            "the handler ran and the job succeeded",
            () => worker.Clock.Advance(worker.PollInterval));

        var (_, body) = await GetAsync(app, "/api/tags", OperateApi.Viewer);
        Listed(body).Should().Equal(("given", 1, 1, 0), ("handled:yes", 1, 1, 0));
        (await JobsTaggedAsync(app, "handled:yes")).Should().Equal(id.Value);
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-308")]
    public async Task TheJobsListATagLinksTo_ListsExactlyTheJobsWithThatTag()
    {
        await using var app = await StartAsync();
        var t1 = new List<string>();
        foreach (var state in Enum.GetValues<JobState>())
        {
            t1.Add((await TaggedJobs.InStateAsync(app.Memory, state, ["t1"])).Value);
        }

        t1.Add((await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t1", "t2"])).Value);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t2"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["t10"]);
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, []);

        var (_, tags) = await GetAsync(app, "/api/tags", OperateApi.Viewer);
        var listed = Listed(tags).Single(t => t.Tag == "t1");

        // The page links a tag to #/jobs?tag=<tag>, which the jobs page reads as api/jobs?tag=<tag>.
        var jobs = await JobsTaggedAsync(app, "t1");
        jobs.Should().BeEquivalentTo(t1, "the jobs list filtered by t1 shows exactly its jobs, in every state");
        jobs.Should().HaveCount((int)listed.Jobs, "the count on the tags page is the number of jobs the link lists");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    public async Task TheTagsList_IsPagedAHundredAtATime_EachTagOnce_TheNextOfAPageStartingTheFollowingOne()
    {
        await using var app = await StartAsync();
        var tags = Enumerable.Range(0, 2 * DashboardTags.PageSize + 7).Select(i => $"tag-{i:D3}").ToList();
        foreach (var chunk in tags.Chunk(10))
        {
            await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, chunk);
        }

        var seen = new List<string>();
        var sizes = new List<int>();
        string? after = null;
        do
        {
            var (status, body) = await GetAsync(app, after is null ? "/api/tags" : $"/api/tags?after={Uri.EscapeDataString(after)}", OperateApi.Viewer);
            status.Should().Be(HttpStatusCode.OK, body.ToString());
            var page = Listed(body);
            page.Should().OnlyContain(t => t.Jobs == 1);
            sizes.Add(page.Count);
            seen.AddRange(page.Select(t => t.Tag));
            after = body.GetProperty("next").GetString();
        }
        while (after is not null);

        sizes.Should().Equal(DashboardTags.PageSize, DashboardTags.PageSize, 7);
        seen.Should().Equal(tags, "every tag is listed once, in the store's order (ordinal on the in-memory store)");
    }

    [Theory]
    [Trait("Req", "REQ-325")]
    [InlineData("after=tag-1&after=tag-2")]
    [InlineData("before=tag-1")]
    [InlineData("after=a%00b")]
    [InlineData("long")]
    public async Task TheTagsList_WithAQueryItDoesNotTake_Is400(string query)
    {
        await using var app = await StartAsync();
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["tag-1"]);
        query = query == "long" ? "after=" + new string('t', TagSummaryPage.MaxAfterLength + 1) : query;

        var (status, problem) = await GetAsync(app, "/api/tags?" + query, OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        problem.GetProperty("detail").GetString().Should().NotContain("tag-1", "a problem never quotes what was sent");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    public async Task TheTagsList_WithACursorTheStoreRefuses_Is400UnknownCursor_AndNotLoggedAsAStoreFailure()
    {
        await using var app = await StartAsync();
        app.Store.TagSummariesFailure = new ArgumentException("The cursor is not one this store gives.", "page");

        var (status, problem) = await GetAsync(app, "/api/tags?after=other-store", OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        problem.GetProperty("detail").GetString().Should().Be(DashboardTags.UnknownCursor);
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("the request's cursor is at fault, not the store");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    public async Task TheTagsListsFirstPage_TheStoreFailsWithAnArgumentException_Is503_AndLoggedAsAStoreFailure()
    {
        await using var app = await StartAsync();
        app.Store.TagSummariesFailure = new ArgumentException("The store's own fault.", "page");

        var (status, problem) = await GetAsync(app, "/api/tags", OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.ServiceUnavailable, problem.ToString());
        problem.GetProperty("detail").GetString().Should().NotBe(DashboardTags.UnknownCursor, "the first page sends no cursor");
        app.App.Logged("DashboardJobsReadFailed").Should().ContainSingle("a store failure is logged");
    }

    // ---- The bulk actions ----

    [Theory]
    [MemberData(nameof(Actions))]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    public async Task ABulkActionOnATagsJobsInEveryState_ChangesThoseItAppliesTo_AndAnswersHowManyWereChangedAndSkipped(string action)
    {
        await using var app = await StartAsync();
        var jobs = await TaggedJobs.OneInEveryStateAsync(app.Memory, "t");
        var untagged = await TaggedJobs.InStateAsync(app.Memory, action == "requeue" ? JobState.DeadLettered : JobState.Enqueued, ["other"]);

        var (status, answer) = await ActAsync(app, action, "t");

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        JobState[] changes = action switch
        {
            "requeue" => [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled],
            "cancel" => [JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable, JobState.Processing],
            _ => [.. Enum.GetValues<JobState>().Where(s => s != JobState.Processing)],
        };
        Answer(answer).Should().Be((changes.Length, jobs.Count - changes.Length, 0, false, null));
        foreach (var (state, id) in jobs)
        {
            var job = await app.Memory.GetJobAsync(id, Ct);
            var expected = !changes.Contains(state) ? (JobState?)state : action switch
            {
                "requeue" => JobState.Enqueued,
                "cancel" => state == JobState.Processing ? JobState.Processing : JobState.Cancelled,
                _ => null,
            };
            job?.State.Should().Be(expected, "a {0} job after the bulk {1}", state, action);
            (job is null).Should().Be(expected is null, "a {0} job after the bulk {1}", state, action);
        }

        if (action == "cancel")
        {
            (await app.Memory.GetJobAsync(jobs[JobState.Processing], Ct))!.CancellationRequested.Should().BeTrue("a processing job has its cancellation recorded");
        }

        if (action == "requeue")
        {
            (await app.Memory.GetJobAsync(jobs[JobState.Succeeded], Ct))!.Attempt.Should().Be(0, "a requeued job starts again at attempt zero");
        }

        (await app.Memory.GetJobAsync(untagged, Ct))!.State.Should().Be(action == "requeue" ? JobState.DeadLettered : JobState.Enqueued, "a job without the tag is not taken");
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "INV-129")]
    public async Task ABulkRequeueOfAJobWhoseUniqueKeyIsHeld_LeavesIt_AndCountsItAsSkippedForTheHeldKey()
    {
        await using var app = await StartAsync();
        var held = await TaggedJobs.InStateAsync(app.Memory, JobState.DeadLettered, ["t"], uniqueKey: "order-42");
        await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, [], uniqueKey: "order-42");
        var free = await TaggedJobs.InStateAsync(app.Memory, JobState.DeadLettered, ["t"], uniqueKey: "order-43");
        var running = await TaggedJobs.InStateAsync(app.Memory, JobState.Processing, ["t"]);

        var (status, answer) = await ActAsync(app, "requeue", "t");

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        Answer(answer).Should().Be((1, 2, 1, false, null), "the held key's job and the processing job are skipped, and one of them for its key");
        (await app.Memory.GetJobAsync(held, Ct))!.State.Should().Be(JobState.DeadLettered);
        (await app.Memory.GetJobAsync(free, Ct))!.State.Should().Be(JobState.Enqueued);
        (await app.Memory.GetJobAsync(running, Ct))!.State.Should().Be(JobState.Processing);
        app.App.Logged("DashboardActionPerformed").Should().ContainSingle()
            .Which.Value("Result").Should().Be("requeued 1, skipped 2 (1 whose unique key is held)");
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    public async Task ABulkActionTakesAtMostAThousandJobs_SaysMoreRemainAfterTheLast_AndOneAfterItTakesTheRest()
    {
        await using var app = await StartAsync();
        for (var i = 0; i < JobIndexPage.MaxSize + 1; i++)
        {
            await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "tagged", tags: ["many"]), "client", Ct);
        }

        var snapshot = await app.Memory.QueryAsync(IJobIndex.TagIndex, "many", new JobIndexPage(JobIndexPage.MaxSize), Ct);
        var last = snapshot[^1].Value;

        var (_, first) = await ActAsync(app, "cancel", "many");
        var (_, rest) = await ActAsync(app, "cancel", "many", after: last);

        Answer(first).Should().Be((JobIndexPage.MaxSize, 0, 0, true, last), "one request takes the first 1000 jobs and names the last");
        Answer(rest).Should().Be((1, 0, 0, false, null), "a request after it takes the rest");
        (await app.Memory.QueryJobsAsync(new JobQuery(state: JobState.Cancelled), new JobIndexPage(JobIndexPage.MaxSize), Ct)).Should().HaveCount(JobIndexPage.MaxSize);
        var performed = app.App.Logged("DashboardActionPerformed");
        performed.Select(e => (e.Value("Target"), e.Value("Result"))).Should().Equal(
            ("the jobs tagged \"many\"", $"cancelled 1000, skipped 0 (0 whose unique key is held), more remain after job {last}"),
            ($"the jobs tagged \"many\", after job {last}", "cancelled 1, skipped 0 (0 whose unique key is held)"));
    }

    [Theory]
    [MemberData(nameof(Actions))]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task ABulkActionByAViewer_Or_OnAReadOnlyDashboard_Is403_AndChangesNothing(string action)
    {
        await using var app = await StartAsync();
        await using var readOnly = await StartAsync(readOnly: true, shared: app);
        await TaggedJobs.OneInEveryStateAsync(app.Memory, "t");
        var before = await StoreSnapshot.TakeAsync(app.Memory, ("tag", "t"));

        var (viewed, viewProblem) = await ActAsync(app, action, "t", principal: OperateApi.Viewer);
        var (refused, readOnlyProblem) = await ActAsync(readOnly, action, "t");

        (viewed, viewProblem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.Forbidden, "This request has view permission; this needs operate."));
        (refused, readOnlyProblem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal));
        await before.ShouldBeUnchangedAsync(app.Memory, "a refused bulk action changes nothing", ("tag", "t"));
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
        readOnly.App.Logged("DashboardActionPerformed").Should().BeEmpty();
        (await GetAsync(readOnly, "/api/tags", OperateApi.Viewer)).Status.Should().Be(HttpStatusCode.OK, "the list is a read, which a read-only dashboard serves");
    }

    [Theory]
    [MemberData(nameof(Actions))]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "INV-301")]
    public async Task ABulkAction_IsAuditedWithTheOperator_TheActionAndTheTagQuoted(string action)
    {
        await using var app = await StartAsync();
        var tag = "campaign:\"spring\"\\north";
        await TaggedJobs.InStateAsync(app.Memory, action == "requeue" ? JobState.DeadLettered : JobState.Enqueued, [tag]);

        (await ActAsync(app, action, tag)).Status.Should().Be(HttpStatusCode.OK);

        var performed = app.App.Logged("DashboardActionPerformed").Should().ContainSingle().Subject;
        (performed.Value("Principal"), performed.Value("Action"), performed.Value("Target")).Should().Be(
            ("\"olga\"", $"{action} jobs by tag", "the jobs tagged \"campaign:\\\"spring\\\"\\\\north\""));
        performed.Value("Result").Should().Be($"{Done(action)} 1, skipped 0 (0 whose unique key is held)");
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "INV-301")]
    public async Task ABulkActionTheStoreFailsWithAnArgumentExceptionPartWay_Is503_KeepsTheJobsChangedBefore_AndIsLoggedAsFailed()
    {
        await using var app = await StartAsync();
        var jobs = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await TaggedJobs.InStateAsync(app.Memory, JobState.DeadLettered, ["t"]));
        }

        var requeues = 0;
        app.Store.BeforeRequeue = _ =>
        {
            if (Interlocked.Increment(ref requeues) == 3)
            {
                throw new ArgumentException("The store refused this job's row.", "jobId");
            }
        };

        var (status, problem) = await ActAsync(app, "requeue", "t");

        status.Should().Be(HttpStatusCode.ServiceUnavailable, problem.ToString());
        problem.GetProperty("detail").GetString().Should().Be(DashboardActions.Failed);
        var states = new List<JobState>();
        foreach (var id in jobs)
        {
            states.Add((await app.Memory.GetJobAsync(id, Ct))!.State);
        }

        states.Count(s => s == JobState.Enqueued).Should().Be(2, "the two jobs requeued before the failure stay requeued");
        states.Count(s => s == JobState.DeadLettered).Should().Be(3, "the job the store failed on and those after it are untouched");
        app.App.Logged("DashboardActionFailed").Should().ContainSingle()
            .Which.Value("Target").Should().Be("the jobs tagged \"t\"");
        app.App.Logged("DashboardActionRejected").Should().BeEmpty("jobs were changed, so it is not a refusal");
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    public static TheoryData<string> BadBodies => new(
        """{}""",
        """{"tag":null}""",
        """{"tag":""}""",
        """{"tag":"a\u0000b"}""",
        $$"""{"tag":"{{new string('t', IJobIndex.MaxValueLength + 1)}}"}""",
        """{"tag":7}""",
        """{"tag":"t","after":"Not An Id"}""",
        """{"tag":"t","after":7}""",
        """{"tag":"t","state":"dead"}""",
        """{"tag":"t","tag":"t"}""",
        """["t"]""",
        """not json""");

    [Theory]
    [MemberData(nameof(BadBodies))]
    [Trait("Req", "REQ-326")]
    public async Task ABulkActionWithABodyItCannotTake_Is400_ChangingNothing(string body)
    {
        await using var app = await StartAsync();
        await TaggedJobs.OneInEveryStateAsync(app.Memory, "t");
        var before = await StoreSnapshot.TakeAsync(app.Memory, ("tag", "t"));

        foreach (var action in new[] { "requeue", "cancel", "delete" })
        {
            var (status, problem) = await PostAsync(app, $"/api/tags/{action}", body, _operator);

            status.Should().Be(HttpStatusCode.BadRequest, "{0} {1} answered {2}", action, body, problem);
        }

        await before.ShouldBeUnchangedAsync(app.Memory, "a refused bulk action changes nothing", ("tag", "t"));
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    // ---- Helpers ----

    /// <summary>
    /// A node with only the dashboard, behind the view and operate policies, read-only when asked; on the clock and store
    /// of <paramref name="shared"/> when given.
    /// </summary>
    private static Task<OverviewApp> StartAsync(bool readOnly = false, OverviewApp? shared = null) =>
        OverviewApp.StartAsync(
            protect: d =>
            {
                var guarded = d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy);
                return readOnly ? guarded.ReadOnly() : guarded;
            },
            environment: "Production",
            shared: shared);

    private static string Done(string action) => action switch
    {
        "requeue" => "requeued",
        "cancel" => "cancelled",
        _ => "deleted",
    };

    private static List<(string Tag, long Jobs, long Succeeded, long Failed)> Listed(JsonElement body) =>
    [
        .. body.GetProperty("tags").EnumerateArray().Select(t => (
            t.GetProperty("tag").GetString()!,
            t.GetProperty("jobs").GetInt64(),
            t.GetProperty("succeeded").GetInt64(),
            t.GetProperty("failed").GetInt64())),
    ];

    private static (long Changed, long Skipped, long SkippedKeyHeld, bool More, string? Next) Answer(JsonElement answer)
    {
        answer.EnumerateObject().Select(p => p.Name).Should().Equal("changed", "skipped", "skippedKeyHeld", "more", "next");
        return (
            answer.GetProperty("changed").GetInt64(),
            answer.GetProperty("skipped").GetInt64(),
            answer.GetProperty("skippedKeyHeld").GetInt64(),
            answer.GetProperty("more").GetBoolean(),
            answer.GetProperty("next").GetString());
    }

    /// <summary>The ids the jobs list filtered by <paramref name="tag"/> shows, every page read.</summary>
    private static async Task<List<string>> JobsTaggedAsync(OverviewApp app, string tag)
    {
        var ids = new List<string>();
        string? after = null;
        do
        {
            var query = $"tag={Uri.EscapeDataString(tag)}" + (after is null ? string.Empty : $"&after={after}");
            var (status, page) = await GetAsync(app, "/api/jobs?" + query, OperateApi.Viewer);
            status.Should().Be(HttpStatusCode.OK, page.ToString());
            ids.AddRange(JobsApi.Ids(page));
            after = page.GetProperty("next").GetString();
        }
        while (after is not null);

        return ids;
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> ActAsync(
        OverviewApp app, string action, string tag, string? after = null, Principal? principal = null)
    {
        var body = new JsonObject { ["tag"] = tag };
        if (after is not null)
        {
            body["after"] = after;
        }

        return PostAsync(app, $"/api/tags/{action}", body.ToJsonString(), principal ?? _operator);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(OverviewApp app, string relative, string body, Principal principal)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApp.Path + relative)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        principal.Apply(request);
        using var response = await app.App.Client.SendAsync(request, Ct);
        return (response.StatusCode, await ReadAsync(response));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(OverviewApp app, string relative, Principal principal)
    {
        using var response = await app.App.GetAsync(TestApp.Path + relative, principal);
        return (response.StatusCode, await ReadAsync(response));
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);

        // A challenge (401) has no body.
        using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        return document.RootElement.Clone();
    }
}
