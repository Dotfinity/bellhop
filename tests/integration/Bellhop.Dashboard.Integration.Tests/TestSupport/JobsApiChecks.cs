using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The JSON API's jobs list (<c>GET {path}/api/jobs</c>) and job detail (<c>GET {path}/api/jobs/{id}</c>), checked the
/// same way on every store: each store's tests call these with its own <see cref="JobsApi"/>. Expectations come from the
/// store's own data and from what each check wrote, never from the dashboard's code.
/// </summary>
internal static class JobsApiChecks
{
    public const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    public const string TraceId = "0af7651916cd43dd8448eb211c80319c";

    /// <summary>The 404 detail the API documents, the same for every job it cannot show.</summary>
    public const string UnknownJob = "No job with this id is stored: it never existed, or it was deleted or removed by retention.";

    /// <summary>A payload with nesting, quotes, markup and text outside ASCII, which the detail must give back unchanged.</summary>
    public const string Payload = "{\"To\":\"ana@example.com\",\"Lines\":[1,2.5,null],\"Note\":\"\\\"quoted\\\" <b>bold</b> & é中\"}";

    /// <summary>The name a job type is registered under, and its aliases, which the hosts register for the name filter.</summary>
    public static readonly string[] WelcomeNames = ["send-welcome-email", "welcome-email", "SendWelcome"];

    /// <summary>A log limit no check's lines reach.</summary>
    private const long _logLimit = 1024 * 1024;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _microsecond = TimeSpan.FromMicroseconds(1);
    private static readonly StringComparer _ordinal = StringComparer.Ordinal;
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "the mail server refused it", "   at Mailer.Send()\n   at Handler.Run()");

    private static readonly string[] _names = ["PlainJob", "send-email", "Send-Email", "send-welcome-email", "welcome-email", "SendWelcome"];
    private static readonly string[] _queues = ["default", "mail", "Mail"];
    private static readonly string[] _values = ["vip", "VIP", " ", "vip "];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The jobs list ----

    public static async Task EachState_UnroutableIncluded_ListsExactlyTheJobsInItAsync(JobsApi api)
    {
        var states = Enum.GetValues<JobState>();
        var inState = states.ToDictionary(s => s, _ => new List<string>());
        foreach (var (state, i) in states.Select((state, i) => (state, i)))
        {
            // One or two jobs in each state, so a state listed in place of another shows.
            for (var n = 0; n <= i % 2; n++)
            {
                inState[state].Add((await api.Jobs.CreateAsync(state)).Value);
            }
        }

        foreach (var state in states)
        {
            var page = await api.ListAsync($"state={Name(state)}");

            JobsApi.Ids(page).Should().Equal(Enumerable.Reverse(inState[state]), "only the jobs in {0}, newest first", state);
            page.GetProperty("jobs").EnumerateArray().Should().OnlyContain(j => j.GetProperty("state").GetString() == Name(state));
        }

        (await api.ListAllAsync("")).Should().BeEquivalentTo(inState.Values.SelectMany(ids => ids), "no state filter lists every job");
    }

    public static async Task EachListedJob_IsSummarisedAsTheStoreHoldsItAsync(JobsApi api)
    {
        var parent = await api.Jobs.CreateAsync(JobState.Succeeded, name: "send-email", queue: "mail");
        await api.Jobs.CreateAsync(JobState.Scheduled, parentId: parent);
        await api.Jobs.CreateAsync(JobState.Failed, createdAt: JobNode.Start.AddMinutes(1));
        await api.Jobs.CreateAsync(JobState.DeadLettered);

        var page = await api.ListAsync();

        var listed = page.GetProperty("jobs").EnumerateArray().ToList();
        listed.Should().HaveCount(4);
        foreach (var json in listed)
        {
            var job = (await api.Store.GetJobAsync(new JobId(json.GetProperty("id").GetString()!), Ct))!;
            json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                ["id", "name", "queue", "state", "priority", "attempt", "maxAttempts", "createdAt", "scheduledAt", "retryAt", "parentId", "progress"],
                "a summary carries these and nothing else");
            ShouldSummarise(json, job);
        }

        listed.Should().Contain(j => j.GetProperty("scheduledAt").ValueKind == JsonValueKind.String, "the scheduled job says when");
        listed.Should().Contain(j => j.GetProperty("retryAt").ValueKind == JsonValueKind.String, "the failed job says when it retries");
        listed.Should().Contain(j => j.GetProperty("parentId").GetString() == parent.Value);
    }

    public static async Task Name_ListsExactlyTheJobsOfThatName_AndQueue_ExactlyTheJobsInItAsync(JobsApi api)
    {
        var plain = await api.Jobs.CreateAsync(name: "PlainJob", queue: "mail");
        var send = await api.Jobs.CreateAsync(name: "send-email", queue: "Mail");
        var upper = await api.Jobs.CreateAsync(name: "Send-Email", queue: "mail2");
        var longer = await api.Jobs.CreateAsync(name: "send-email-v2", queue: "default");
        var other = await api.Jobs.CreateAsync(name: "Other", queue: "mail");

        (await ListIdsAsync(api, "name=send-email")).Should().Equal([send.Value], "a name is matched exactly: not by case, prefix or contains");
        (await ListIdsAsync(api, "name=Send-Email")).Should().Equal(upper.Value);
        (await ListIdsAsync(api, "name=send-email-v2")).Should().Equal(longer.Value);
        (await ListIdsAsync(api, "name=PlainJob")).Should().Equal(plain.Value);
        (await ListIdsAsync(api, "name=send")).Should().BeEmpty();
        (await ListIdsAsync(api, "queue=mail")).Should().Equal([other.Value, plain.Value], "a queue is matched exactly");
        (await ListIdsAsync(api, "queue=Mail")).Should().Equal(send.Value);
        (await ListIdsAsync(api, "queue=mai")).Should().BeEmpty();
    }

    public static async Task TheNameOrAnAliasOfARegisteredType_ListsTheJobsStoredUnderEachOfItsNamesAsync(JobsApi api)
    {
        var stored = new List<string>();
        foreach (var name in WelcomeNames)
        {
            stored.Add((await api.Jobs.CreateAsync(name: name)).Value);
        }

        var unregistered = await api.Jobs.CreateAsync(name: "welcome-email-v2");
        var otherCase = await api.Jobs.CreateAsync(name: "Welcome-Email");
        stored.Reverse();

        foreach (var name in WelcomeNames)
        {
            (await ListIdsAsync(api, "name=" + name)).Should().Equal(stored, "{0} is a name of the registered type, so every one of its names is listed", name);
        }

        (await ListIdsAsync(api, "name=welcome-email-v2")).Should().Equal([unregistered.Value], "a name no type is registered under matches only itself");
        (await ListIdsAsync(api, "name=Welcome-Email")).Should().Equal([otherCase.Value], "names are compared by case");
    }

    public static async Task TagAndCorrelationId_ListExactlyTheJobsTheIndexReturnsForThemAsync(JobsApi api)
    {
        var a = await api.Jobs.CreateAsync();
        var b = await api.Jobs.CreateAsync();
        var c = await api.Jobs.CreateAsync(JobState.Succeeded);
        var d = await api.Jobs.CreateAsync(JobState.DeadLettered);
        await api.Store.AddAsync(a, IJobIndex.TagIndex, "team:billing", Ct);
        await api.Store.AddAsync(c, IJobIndex.TagIndex, "team:billing", Ct);
        await api.Store.AddAsync(c, IJobIndex.TagIndex, "vip", Ct);
        await api.Store.AddAsync(d, IJobIndex.TagIndex, " ", Ct);
        await api.Store.AddAsync(b, IJobIndex.CorrelationIdIndex, "team:billing", Ct);
        await api.Store.AddAsync(d, IJobIndex.CorrelationIdIndex, "order-42", Ct);
        await api.Store.AddAsync(a, IJobIndex.CorrelationIdIndex, "order-42", Ct);
        await api.Store.AddAsync(d, "customer", "team:billing", Ct);

        foreach (var (parameter, index) in new[] { ("tag", IJobIndex.TagIndex), ("correlationId", IJobIndex.CorrelationIdIndex) })
        {
            foreach (var value in new[] { "team:billing", "vip", " ", "order-42", "team", "Team:Billing" })
            {
                var filed = await FiledAsync(api.Store, index, value);

                (await ListIdsAsync(api, $"{parameter}={Uri.EscapeDataString(value)}")).Should().Equal(
                    filed.Select(id => id.Value).OrderDescending(_ordinal), "{0} '{1}' lists what QueryAsync returns for it", parameter, value);
            }
        }

        (await ListIdsAsync(api, "tag=team%3Abilling")).Should().Equal([c.Value, a.Value], "not the correlation id or another index's entry");
        (await ListIdsAsync(api, "correlationId=order-42")).Should().Equal(d.Value, a.Value);
        (await ListIdsAsync(api, "tag=%20")).Should().Equal([d.Value], "a blank tag is a value like any other");
    }

    public static async Task TheTimeRange_ShowsAJobWhenItHoldsItsCreationTime_AtBothEdgesAsync(JobsApi api)
    {
        var from = JobNode.Start.AddHours(1);
        var before = from.AddHours(1);
        var justBeforeFrom = await api.Jobs.CreateAsync(createdAt: from - _microsecond);
        var atFrom = await api.Jobs.CreateAsync(createdAt: from);
        var inside = await api.Jobs.CreateAsync(createdAt: from.AddMinutes(30));
        var justBeforeEnd = await api.Jobs.CreateAsync(createdAt: before - _microsecond);
        var atEnd = await api.Jobs.CreateAsync(createdAt: before);
        string[] range = [justBeforeEnd.Value, inside.Value, atFrom.Value];

        (await ListIdsAsync(api, $"from={Time(from)}")).Should().Equal(
            [atEnd.Value, justBeforeEnd.Value, inside.Value, atFrom.Value], "from is inclusive");
        (await ListIdsAsync(api, $"before={Time(before)}")).Should().Equal(
            [justBeforeEnd.Value, inside.Value, atFrom.Value, justBeforeFrom.Value], "before is exclusive");
        (await ListIdsAsync(api, $"from={Time(from)}&before={Time(before)}")).Should().Equal(range);
        (await ListIdsAsync(api, $"from={Time(from.ToOffset(TimeSpan.FromHours(5)))}&before={Time(before.ToOffset(TimeSpan.FromHours(-3)))}"))
            .Should().Equal(range, "the same instants at other offsets");
        (await ListIdsAsync(api, $"from={Uri.EscapeDataString("2026-11-10T10:00Z")}&before={Uri.EscapeDataString("2026-11-10T11:00:00Z")}"))
            .Should().Equal(range, "a time to the minute or the second is the same instant");
        (await ListIdsAsync(api, $"from={Time(from + _microsecond)}&before={Time(before - _microsecond)}")).Should().Equal(
            [inside.Value], "neither edge job is inside a range a microsecond narrower at each end");
        (await ListIdsAsync(api, $"from={Time(before + _microsecond)}")).Should().BeEmpty("the range holds no job's creation time");
    }

    public static async Task AFilterMatchingNoJob_IsAnEmptyList_NotAnErrorAsync(JobsApi api)
    {
        AssertEmpty(await api.ListAsync(), "an empty store");
        var parent = await api.Jobs.CreateAsync(name: "PlainJob", queue: "default");
        await api.Store.AddAsync(await api.Jobs.CreateAsync(JobState.Failed, parentId: parent), IJobIndex.TagIndex, "vip", Ct);

        foreach (var query in new[]
        {
            "state=cancelled", "state=unroutable", "name=Nothing", "queue=nowhere", "tag=never", "correlationId=never",
            "parent=nosuchjob", $"from={Time(JobNode.Start.AddDays(1))}", $"before={Time(JobNode.Start)}", "state=enqueued&tag=vip",
            $"after={parent.Value}",
        })
        {
            AssertEmpty(await api.ListAsync(query), query);
        }

        static void AssertEmpty(JsonElement page, string because)
        {
            JobsApi.Ids(page).Should().BeEmpty(because);
            page.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null, because);
        }
    }

    public static async Task EveryFilterGiven_MustMatchAsync(JobsApi api)
    {
        var parent = await api.Jobs.CreateAsync(JobState.Succeeded);
        var from = JobNode.Start.AddHours(1);
        var before = from.AddHours(1);
        var inside = from.AddMinutes(30);

        // One job that matches every filter, and for each filter one that matches every other filter but not it.
        var match = await MatchingAsync();
        await MatchingAsync(state: JobState.Scheduled);
        await MatchingAsync(name: "Other");
        await MatchingAsync(queue: "default");
        await MatchingAsync(tag: "other");
        await MatchingAsync(correlationId: "other");
        await MatchingAsync(parentId: match);
        await MatchingAsync(createdAt: from - _microsecond);
        await MatchingAsync(createdAt: before);

        var all = $"state=enqueued&name=send-email&queue=mail&tag=vip&correlationId=order-42&parent={parent.Value}&from={Time(from)}&before={Time(before)}";

        (await ListIdsAsync(api, all)).Should().Equal([match.Value], "every filter given must match");
        (await ListIdsAsync(api, "state=enqueued&queue=mail&tag=vip")).Should().HaveCount(6, "only the filters given count");

        async Task<JobId> MatchingAsync(
            JobState state = JobState.Enqueued,
            string name = "send-email",
            string queue = "mail",
            string tag = "vip",
            string correlationId = "order-42",
            JobId? parentId = null,
            DateTimeOffset? createdAt = null)
        {
            var id = await api.Jobs.CreateAsync(state, createdAt ?? inside, name, queue, parentId ?? parent);
            await api.Store.AddAsync(id, IJobIndex.TagIndex, tag, Ct);
            await api.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, correlationId, Ct);
            return id;
        }
    }

    public static async Task Paging_ListsEachJobOnce_NewestFirst_AndTheLastPageGivesNoNextAsync(JobsApi api)
    {
        var all = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            all.Add((await api.Jobs.CreateAsync(queue: i % 2 == 0 ? "even" : "odd")).Value);
        }

        all.Reverse();
        var even = all.Where((_, i) => i % 2 == 1).ToList();
        for (var limit = 1; limit <= all.Count + 1; limit++)
        {
            (await api.ListAllAsync("", limit)).Should().Equal(all, "pages of {0}", limit);
            (await api.ListAllAsync("queue=even", limit)).Should().Equal(even, "pages of {0} of one queue", limit);
        }

        var full = await api.ListAsync("limit=6");
        JobsApi.Ids(full).Should().Equal(all);
        full.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null, "a page that holds exactly the last jobs has no next page");

        var first = await api.ListAsync("limit=3");
        first.GetProperty("next").GetString().Should().Be(all[2]);
        JobsApi.Ids(await api.ListAsync($"limit=3&after={all[2]}")).Should().Equal(all[3..]);
        JobsApi.Ids(await api.ListAsync("limit=3&after=")).Should().Equal(all[..3], "an empty value is no value");
    }

    /// <summary>For a generated set of jobs, each single filter lists, page by page, exactly the jobs the store's own data says match it, newest first.</summary>
    public static async Task ForGeneratedJobs_EachSingleFilter_ListsTheJobsTheStoresDataMatchesAsync(JobsApi api, Random random)
    {
        var times = Enumerable.Range(0, 4).Select(i => JobNode.Start.AddSeconds(i)).ToArray();
        var states = Enum.GetValues<JobState>();
        var created = new List<JobId>();
        var count = random.Next(0, 14);
        for (var i = 0; i < count; i++)
        {
            var parent = created.Count > 0 && random.Chance() ? random.Pick(created) : null;
            var id = await api.Jobs.CreateAsync(random.Pick(states), random.Pick(times), random.Pick(_names), random.Pick(_queues), parent);
            created.Add(id);
            for (var tags = random.Next(3); tags > 0; tags--)
            {
                await api.Store.AddAsync(id, IJobIndex.TagIndex, random.Pick(_values), Ct);
            }

            if (random.Chance())
            {
                await api.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, random.Pick(_values), Ct);
            }
        }

        if (created.Count > 0 && random.Chance())
        {
            var removed = random.Pick(created);
            if ((await api.Store.GetJobAsync(removed, Ct))!.State != JobState.Processing)
            {
                (await api.Store.DeleteJobAsync(removed, "operator", Ct)).Should().NotBeNull();
            }
        }

        await api.Store.AddAsync(new JobId("nosuchjob"), IJobIndex.TagIndex, random.Pick(_values), Ct);

        var jobs = await api.Jobs.AllJobsAsync();
        var cases = new List<(string Query, Func<JobInfo, bool> Matches)> { ("", _ => true) };
        cases.AddRange(states.Select(state => ($"state={Name(state)}", (Func<JobInfo, bool>)(j => j.State == state))));
        foreach (var name in _names)
        {
            var names = WelcomeNames.Contains(name, StringComparer.Ordinal) ? WelcomeNames : [name];
            cases.Add(($"name={name}", j => names.Contains(j.Name, StringComparer.Ordinal)));
        }

        cases.AddRange(_queues.Select(queue => ($"queue={queue}", (Func<JobInfo, bool>)(j => j.Queue == queue))));
        foreach (var value in _values)
        {
            var tagged = await FiledAsync(api.Store, IJobIndex.TagIndex, value);
            var correlated = await FiledAsync(api.Store, IJobIndex.CorrelationIdIndex, value);
            cases.Add(($"tag={Uri.EscapeDataString(value)}", j => tagged.Contains(j.Id)));
            cases.Add(($"correlationId={Uri.EscapeDataString(value)}", j => correlated.Contains(j.Id)));
        }

        foreach (var parent in created.Take(3).Append(new JobId("nosuchjob")))
        {
            cases.Add(($"parent={parent.Value}", j => j.ParentId == parent));
        }

        foreach (var at in times)
        {
            cases.Add(($"from={Time(at)}", j => j.CreatedAt >= at));
            cases.Add(($"before={Time(at)}", j => j.CreatedAt < at));
        }

        foreach (var (query, matches) in cases)
        {
            var expected = jobs.Where(matches).Select(j => j.Id.Value).OrderDescending(_ordinal).ToList();
            int? limit = random.Next(4) == 0 ? null : random.Next(1, 6);

            (await api.ListAllAsync(query, limit)).Should().Equal(expected, "'{0}' in pages of {1}", query, limit ?? JobsApi.DefaultLimit);
        }
    }

    // ---- The job detail ----

    public static async Task TheDetail_ShowsThePayloadTimelineAttemptsParametersTraceParentAndChildrenAsync(JobsApi api)
    {
        var store = api.Store;
        var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var id = (await store.CreateJobAsync(
            new NewJob("send-email", Payload, "mail", priority: 3, parentId: parent, traceParent: TraceParent, traceState: "congo=t61rcWkgMzE", maxAttempts: 3),
            "client",
            Ct)).JobId;
        var first = await ClaimAsync(store, id, "node-a");
        (await store.EndRunAsync(id, first.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Contain(id, "its retry is due at once");
        var second = await ClaimAsync(store, id, "node-b");
        var parameters = new Dictionary<string, string> { ["step"] = "2", ["label"] = "\"done\" <ok>", ["Alpha"] = "a b" };
        (await store.EndRunAsync(id, second.LeaseToken, "node-b", RunOutcome.Succeeded(parameters), Ct)).Should().NotBeNull();
        var olderChild = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: id), "node-b", Ct)).JobId;
        var newerChild = (await store.CreateJobAsync(new NewJob("send-email", "{}", "mail", parentId: id), "node-b", Ct)).JobId;
        var job = (await store.GetJobAsync(id, Ct))!;
        var history = (await store.GetJobHistoryAsync(id, Ct))!;

        var detail = await api.DetailAsync(id);

        ShouldSummarise(detail, job);
        detail.GetProperty("state").GetString().Should().Be("succeeded");
        detail.GetProperty("attempt").GetInt32().Should().Be(2);
        detail.GetProperty("priority").GetInt32().Should().Be(3);
        detail.GetProperty("parentId").GetString().Should().Be(parent.Value);
        detail.GetProperty("cancellationRequested").GetBoolean().Should().BeFalse();
        detail.GetProperty("payload").GetString().Should().Be(Payload, "the payload is given back as stored, as a string");
        detail.GetProperty("parameters").EnumerateArray().Select(p => (p.GetProperty("key").GetString(), p.GetProperty("value").GetString()))
            .Should().Equal([("Alpha", "a b"), ("label", "\"done\" <ok>"), ("step", "2")], "every parameter, by key in ordinal order");
        detail.GetProperty("traceParent").GetString().Should().Be(TraceParent);
        detail.GetProperty("traceId").GetString().Should().Be(TraceId);
        detail.TryGetProperty("traceState", out _).Should().BeFalse("the tracestate is not shown");

        var timeline = detail.GetProperty("timeline").EnumerateArray().ToList();
        timeline.Should().HaveCount(history.Count).And.HaveCount(6);
        for (var i = 0; i < history.Count; i++)
        {
            var change = timeline[i];
            var stored = history[i];
            (change.GetProperty("from").ValueKind == JsonValueKind.Null ? null : change.GetProperty("from").GetString())
                .Should().Be(stored.From is { } from ? Name(from) : null, "change {0}", i);
            change.GetProperty("to").GetString().Should().Be(Name(stored.To), "change {0}", i);
            change.GetProperty("at").GetDateTimeOffset().Should().Be(stored.At, "change {0}", i);
            change.GetProperty("at").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero, "times are written in UTC");
            change.GetProperty("node").GetString().Should().Be(stored.Node, "change {0}", i);
            change.GetProperty("reason").GetString().Should().Be(Camel(stored.Reason.ToString()), "change {0}", i);
        }

        timeline.Select(c => c.GetProperty("reason").GetString()).Should().Equal("created", "claimed", "failed", "promoted", "claimed", "succeeded");
        timeline.Select(c => c.GetProperty("node").GetString()).Should().Equal("client", "node-a", "node-a", "promoter", "node-b", "node-b");

        var attempts = detail.GetProperty("attempts").EnumerateArray().ToList();
        attempts.Should().HaveCount(2);
        ShouldBeAttempt(attempts[0], 1, "node-a", history[1].At, history[2].At, "failed", "failed");
        var failure = attempts[0].GetProperty("failure");
        (failure.GetProperty("exceptionType").GetString(), failure.GetProperty("message").GetString(), failure.GetProperty("stackTrace").GetString())
            .Should().Be((_failure.ExceptionType, _failure.Message, _failure.StackTrace));
        ShouldBeAttempt(attempts[1], 2, "node-b", history[4].At, history[5].At, "succeeded", "succeeded");
        attempts[1].GetProperty("failure").ValueKind.Should().Be(JsonValueKind.Null);
        attempts.Should().OnlyContain(a => a.GetProperty("detachment").ValueKind == JsonValueKind.Null);

        ChildIds(detail).Should().Equal([newerChild.Value, olderChild.Value], "each child, newest first");
        foreach (var child in detail.GetProperty("children").EnumerateArray())
        {
            ShouldSummarise(child, (await store.GetJobAsync(new JobId(child.GetProperty("id").GetString()!), Ct))!);
        }

        detail.GetProperty("moreChildren").GetBoolean().Should().BeFalse();
        ChildIds(await api.DetailAsync(parent)).Should().Equal([id.Value], "the parent lists the job, not its children");
    }

    public static async Task AnAttemptEndedByLeaseExpiry_IsInterrupted_DistinctFromOneThatFailedAsync(JobsApi api)
    {
        var store = api.Store;
        var retried = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 5), "client", Ct)).JobId;
        var lastAttempt = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 1), "client", Ct)).JobId;
        var cancelling = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 5), "client", Ct)).JobId;
        var first = await ClaimAsync(store, retried, "node-a");
        (await store.EndRunAsync(retried, first.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Contain(retried);
        await ClaimAsync(store, retried, "node-b");
        await ClaimAsync(store, lastAttempt, "node-b");
        await ClaimAsync(store, cancelling, "node-b");
        (await store.CancelJobAsync(cancelling, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue("a running job is asked to stop");
        foreach (var id in new[] { retried, lastAttempt, cancelling })
        {
            await api.ExpireLeaseAsync(id);
        }

        (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Select(j => (j.Id, j.State)).Should().BeEquivalentTo(
            [(retried, JobState.Enqueued), (lastAttempt, JobState.DeadLettered), (cancelling, JobState.Cancelled)]);
        await ClaimAsync(store, retried, "node-c");

        var detail = await api.DetailAsync(retried);

        var history = (await store.GetJobHistoryAsync(retried, Ct))!;
        var attempts = detail.GetProperty("attempts").EnumerateArray().ToList();
        attempts.Select(a => a.GetProperty("outcome").GetString()).Should().Equal("failed", "interrupted", "running");
        ShouldBeAttempt(attempts[1], 2, "node-b", history[4].At, history[5].At, "interrupted", "interrupted");
        attempts[1].GetProperty("failure").ValueKind.Should().Be(JsonValueKind.Null, "an interrupted attempt threw nothing");
        attempts[0].GetProperty("failure").ValueKind.Should().Be(JsonValueKind.Object, "a failed attempt carries its exception");
        ShouldBeAttempt(attempts[2], 3, "node-c", history[6].At, null, "running", null);
        detail.GetProperty("timeline")[5].GetProperty("node").GetString().Should().Be("sweeper", "the node that took the job back");
        foreach (var (id, state) in new[] { (lastAttempt, "deadLettered"), (cancelling, "cancelled") })
        {
            var ended = await api.DetailAsync(id);
            ended.GetProperty("state").GetString().Should().Be(state);
            var attempt = ended.GetProperty("attempts").EnumerateArray().Should().ContainSingle().Subject;
            attempt.GetProperty("outcome").GetString().Should().Be("interrupted", "its lease expired, whatever came of the job");
            attempt.GetProperty("reason").GetString().Should().Be("interrupted");
        }
    }

    public static async Task AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgainAsync(JobsApi api)
    {
        var store = api.Store;
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 2), "client", Ct)).JobId;
        var claims = new List<ClaimedJob>();
        claims.Add(await ClaimAsync(store, id, "node-a"));
        (await store.EndRunAsync(id, claims[^1].LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().NotBeNull();
        claims.Add(await ClaimAsync(store, id, "node-b"));
        (await store.EndRunAsync(id, claims[^1].LeaseToken, "node-b", RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Contain(id);
        claims.Add(await ClaimAsync(store, id, "node-c"));
        (await store.EndRunAsync(id, claims[^1].LeaseToken, "node-c", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        (await store.RequeueJobAsync(id, "operator", null, Ct))!.Job.State.Should().Be(JobState.Enqueued);
        claims.Add(await ClaimAsync(store, id, "node-d"));

        var detail = await api.DetailAsync(id);

        var attempts = detail.GetProperty("attempts").EnumerateArray().ToList();
        attempts.Select(a => (a.GetProperty("number").GetInt32(), a.GetProperty("node").GetString(), a.GetProperty("outcome").GetString()))
            .Should().Equal((1, "node-a", "releasedAtShutdown"), (1, "node-b", "failed"), (2, "node-c", "failed"), (1, "node-d", "running"));
        attempts.Select(a => a.GetProperty("number").GetInt32()).Should().Equal(claims.Select(c => c.Job.Attempt), "each number is the store's own count at the claim");
        attempts[0].GetProperty("reason").GetString().Should().Be("shutdown");
        attempts[0].GetProperty("failure").ValueKind.Should().Be(JsonValueKind.Null);
        attempts[2].GetProperty("reason").GetString().Should().Be("attemptsExhausted");
        detail.GetProperty("attempt").GetInt32().Should().Be(1, "a requeue starts the count again");
    }

    public static async Task AJobWithoutParametersParentChildrenOrTrace_ShowsTheRestAsync(JobsApi api)
    {
        var id = (await api.Store.CreateJobAsync(new NewJob("PlainJob", "not json at all", "default"), "client", Ct)).JobId;

        var detail = await api.DetailAsync(id);

        ShouldSummarise(detail, (await api.Store.GetJobAsync(id, Ct))!);
        detail.GetProperty("payload").GetString().Should().Be("not json at all", "a payload that is not JSON is shown as it is");
        detail.GetProperty("parameters").GetArrayLength().Should().Be(0);
        detail.GetProperty("traceParent").ValueKind.Should().Be(JsonValueKind.Null);
        detail.GetProperty("traceId").ValueKind.Should().Be(JsonValueKind.Null);
        detail.GetProperty("parentId").ValueKind.Should().Be(JsonValueKind.Null);
        detail.GetProperty("children").GetArrayLength().Should().Be(0);
        detail.GetProperty("moreChildren").GetBoolean().Should().BeFalse();
        detail.GetProperty("attempts").GetArrayLength().Should().Be(0, "it has not run");
        var created = detail.GetProperty("timeline").EnumerateArray().Should().ContainSingle().Subject;
        created.GetProperty("from").ValueKind.Should().Be(JsonValueKind.Null);
        (created.GetProperty("to").GetString(), created.GetProperty("reason").GetString()).Should().Be(("enqueued", "created"));
    }

    public static async Task FiftyChildrenAreListed_AndTheFiftyFirstOnlySaysMoreFollowAsync(JobsApi api)
    {
        var parent = (await api.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var children = new List<string>();
        for (var i = 0; i < 50; i++)
        {
            children.Add((await api.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "client", Ct)).JobId.Value);
        }

        children.Reverse();
        var fifty = await api.DetailAsync(parent);
        ChildIds(fifty).Should().Equal(children);
        fifty.GetProperty("moreChildren").GetBoolean().Should().BeFalse("fifty children are all listed");

        children.Insert(0, (await api.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "client", Ct)).JobId.Value);
        var more = await api.DetailAsync(parent);

        ChildIds(more).Should().Equal(children[..50], "the newest fifty");
        more.GetProperty("moreChildren").GetBoolean().Should().BeTrue();
        var page = await api.ListAsync($"parent={parent.Value}");
        JobsApi.Ids(page).Should().Equal(children[..50], "the list's default page is fifty jobs");
        (await api.ListAllAsync($"parent={parent.Value}")).Should().Equal(children, "the list pages through every child");
    }

    public static async Task AnUnknownMalformedOrDeletedId_Is404WithTheSameDetailAsync(JobsApi api)
    {
        var deleted = await api.Jobs.CreateAsync(JobState.Succeeded);
        (await api.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        var kept = await api.Jobs.CreateAsync();

        foreach (var (id, what) in new[]
        {
            (deleted.Value, "a deleted job"),
            ("9999999999999999999", "an id no job has"),
            ("nosuchjob", "an id no job has"),
            ("ABC", "an id with capitals"),
            ("a%2Fb", "an id with an encoded slash"),
            ("a%20b", "an id with a space"),
            ("a.b", "an id with a dot"),
            (new string('1', JobId.MaxLength + 1), "an id longer than the longest"),
        })
        {
            var detail = await api.ProblemAsync("jobs/" + id, HttpStatusCode.NotFound);

            detail.Should().Be(UnknownJob, what);
            detail.Should().NotContain(Uri.UnescapeDataString(id), "the answer does not echo the id ({0})", what);
        }

        (await api.DetailAsync(kept)).GetProperty("id").GetString().Should().Be(kept.Value, "a stored job is shown, so the 404s above are about the ids");
    }

    // ---- The job's captured log and progress ----

    public static async Task TheDetail_ShowsEveryAttemptsLogLinesInOrder_TheTruncationMark_AndTheLatestProgressAsync(JobsApi api)
    {
        var (id, written) = await LoggedJobAsync(api.Store);
        var stored = (await api.Store.GetJobLogAsync(id, Ct))!;
        var progress = (await api.Store.GetJobAsync(id, Ct))!.Progress!;

        var detail = await api.DetailAsync(id);

        var log = detail.GetProperty("log");
        log.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["lines", "truncated"], "a log carries these and nothing else");
        log.GetProperty("truncated").GetBoolean().Should().BeTrue("the second attempt's writer dropped lines after its last");
        var lines = log.GetProperty("lines").EnumerateArray().ToList();
        lines.Should().HaveCount(written.Count, "every line written").And.HaveCount(stored.Lines.Count, "every line stored");
        lines.Select(l => l.GetProperty("level").GetString()).Should().Equal("information", "warning", "information", "error");
        lines.Select(l => l.GetProperty("attempt").GetInt32()).Should().Equal([1, 1, 2, 2], "each line names the attempt that wrote it, in the order written");
        for (var i = 0; i < lines.Count; i++)
        {
            var json = lines[i];
            var line = written[i];
            json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                ["at", "level", "category", "message", "properties", "exception", "attempt"], "a line carries these and nothing else ({0})", i);
            json.GetProperty("at").GetDateTimeOffset().Should().Be(line.At, "line {0} keeps its time", i);
            json.GetProperty("at").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero, "times are written in UTC (line {0})", i);
            json.GetProperty("category").GetString().Should().Be(line.Category, "line {0}", i);
            json.GetProperty("message").GetString().Should().Be(line.Message, "line {0}", i);
            json.GetProperty("properties").EnumerateArray().Select(p => (p.GetProperty("key").GetString()!, Text(p.GetProperty("value"))))
                .Should().Equal(line.Properties.Select(p => (p.Key, p.Value)), "every property in the order written, a null value as null (line {0})", i);
            Text(json.GetProperty("exception")).Should().Be(line.Exception, "line {0}", i);
        }

        var shown = detail.GetProperty("progress");
        shown.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["fraction", "message", "attempt", "reportedAt"], "a progress carries these and nothing else");
        shown.GetProperty("fraction").GetDouble().Should().Be(0.5, "the latest report, not the first attempt's");
        shown.GetProperty("message").GetString().Should().Be("sent 1 of 2 parts");
        shown.GetProperty("attempt").GetInt32().Should().Be(2);
        shown.GetProperty("reportedAt").GetDateTimeOffset().Should().Be(progress.ReportedAt, "when the store says the report was stored");
        shown.GetProperty("reportedAt").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero, "times are written in UTC");
    }

    public static async Task AJobWithoutLogOrProgress_ShowsNoProgress_AndAnEmptyUntruncatedLogAsync(JobsApi api)
    {
        var store = api.Store;
        var enqueued = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var ran = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = await ClaimAsync(store, ran, "node-a");
        (await store.EndRunAsync(ran, claim.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        foreach (var (id, what) in new[] { (enqueued, "a job that has not run"), (ran, "a job that ran without logging or reporting") })
        {
            var detail = await api.DetailAsync(id);

            detail.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null, what);
            detail.GetProperty("log").GetProperty("lines").GetArrayLength().Should().Be(0, what);
            detail.GetProperty("log").GetProperty("truncated").GetBoolean().Should().BeFalse(what);
        }
    }

    public static async Task AProgressWithoutAMessage_ShowsANullMessage_AndEachFractionExactlyAsync(JobsApi api)
    {
        var store = api.Store;
        foreach (var (fraction, message) in new (double, string?)[] { (0, null), (1.0 / 3, null), (1, "done") })
        {
            var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            var claim = await ClaimAsync(store, id, "node-a");
            (await store.SetJobProgressAsync(id, claim.LeaseToken, fraction, message, Ct)).Should().BeTrue("the run holds job {0}", id);

            var progress = (await api.DetailAsync(id)).GetProperty("progress");

            progress.GetProperty("fraction").GetDouble().Should().Be(fraction, "the fraction is given back exactly");
            Text(progress.GetProperty("message")).Should().Be(message, "a report without a message shows null ({0})", fraction);
            progress.GetProperty("attempt").GetInt32().Should().Be(1);
        }
    }

    /// <summary>
    /// Every summary, a listed job's or a child's in a detail, shows the job's latest progress as its fraction alone and
    /// null without one, whichever statement listed it; no report's message leaves in a summary, since a list holds no
    /// payload to mask it by. The detail writes its own job's whole report, once.
    /// </summary>
    public static async Task EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnceAsync(JobsApi api)
    {
        const string Hidden = "zq-progress-message";
        var store = api.Store;
        var parent = await api.Jobs.CreateAsync();
        var parentRun = await ClaimAsync(store, parent, "node-a");
        (await store.SetJobProgressAsync(parent, parentRun.LeaseToken, 1, Hidden + " of the parent", Ct)).Should().BeTrue();

        var third = await api.Jobs.CreateAsync(parentId: parent);
        var run = await ClaimAsync(store, third, "node-a");
        (await store.SetJobProgressAsync(third, run.LeaseToken, 1.0 / 3, Hidden + " of a child", Ct)).Should().BeTrue();
        (await store.EndRunAsync(third, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var none = await api.Jobs.CreateAsync(parentId: parent);
        var zero = await api.Jobs.CreateAsync(parentId: parent);
        run = await ClaimAsync(store, zero, "node-a");
        (await store.SetJobProgressAsync(zero, run.LeaseToken, 0, Hidden + " at the start", Ct)).Should().BeTrue();
        var ranWithout = await api.Jobs.CreateAsync(JobState.Succeeded);
        foreach (var id in new[] { parent, third, none })
        {
            await store.AddAsync(id, IJobIndex.TagIndex, "vip", Ct);
        }

        foreach (var id in new[] { zero, ranWithout })
        {
            await store.AddAsync(id, IJobIndex.CorrelationIdIndex, "order-7", Ct);
        }

        var fractions = new Dictionary<string, double?>
        {
            [parent.Value] = 1,
            [third.Value] = 1.0 / 3,
            [none.Value] = null,
            [zero.Value] = 0,
            [ranWithout.Value] = null,
        };
        var lists = new (string Query, JobId[] Matched)[]
        {
            ("", [ranWithout, zero, none, third, parent]),
            ("state=processing", [zero, parent]),
            ("tag=vip", [none, third, parent]),
            ("correlationId=order-7", [ranWithout, zero]),
            ("parent=" + parent.Value, [zero, none, third]),
        };

        foreach (var (query, matched) in lists)
        {
            var (_, _, body) = await api.GetAsync(query.Length == 0 ? "jobs" : "jobs?" + query);
            var page = await api.ListAsync(query);

            JobsApi.Ids(page).Should().Equal(matched.Select(id => id.Value), "the jobs of \"{0}\"", query);
            foreach (var json in page.GetProperty("jobs").EnumerateArray())
            {
                ShouldShowFraction(json, fractions[json.GetProperty("id").GetString()!], $"a row of \"{query}\"");
            }

            body.Should().NotContain(Hidden, "no report's message is listed (\"{0}\")", query);
        }

        var detail = await api.DetailAsync(parent);
        var (_, _, detailBody) = await api.GetAsync("jobs/" + parent.Value);

        detail.EnumerateObject().Count(p => p.Name == "progress").Should().Be(1, "the detail writes its job's progress once");
        var progress = detail.GetProperty("progress");
        progress.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["fraction", "message", "attempt", "reportedAt"], "the detail shows the whole report");
        progress.GetProperty("fraction").GetDouble().Should().Be(1);
        progress.GetProperty("message").GetString().Should().Be(Hidden + " of the parent");
        ChildIds(detail).Should().Equal([zero.Value, none.Value, third.Value]);
        foreach (var child in detail.GetProperty("children").EnumerateArray())
        {
            child.EnumerateObject().Count(p => p.Name == "progress").Should().Be(1, "a child's progress is written once");
            ShouldShowFraction(child, fractions[child.GetProperty("id").GetString()!], "a child");
        }

        detailBody.Should().NotContain(Hidden + " of a child", "a child's message is not shown in its parent's detail")
            .And.NotContain(Hidden + " at the start");

        static void ShouldShowFraction(JsonElement summary, double? fraction, string what)
        {
            var id = summary.GetProperty("id").GetString();
            var progress = summary.GetProperty("progress");
            if (fraction is not { } expected)
            {
                progress.ValueKind.Should().Be(JsonValueKind.Null, "{0} without progress shows none ({1})", id, what);
                return;
            }

            progress.EnumerateObject().Select(p => p.Name).Should().Equal(["fraction"], "a summary's progress is its fraction alone ({0}, {1})", id, what);
            progress.GetProperty("fraction").GetDouble().Should().Be(expected, "the latest fraction of {0}, exactly ({1})", id, what);
        }
    }

    // ---- The job's stream of live updates ----

    public static async Task TheJobStream_OfAnUnknownMalformedOrDeletedId_AnswersExactlyAsTheDetail_BeforeAnyStreamByteAsync(JobsApi api)
    {
        var deleted = await api.Jobs.CreateAsync(JobState.Succeeded);
        (await api.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        var kept = await api.Jobs.CreateAsync();

        foreach (var (id, what) in new[]
        {
            (deleted.Value, "a deleted job"),
            ("9999999999999999999", "an id no job has"),
            ("nosuchjob", "an id no job has"),
            ("ABC", "an id with capitals"),
            ("a%2Fb", "an id with an encoded slash"),
            ("a%20b", "an id with a space"),
            ("a.b", "an id with a dot"),
            (new string('1', JobId.MaxLength + 1), "an id longer than the longest"),
        })
        {
            var detail = await api.GetAsync("jobs/" + id);
            var stream = await api.GetAsync($"jobs/{id}/events");

            detail.Status.Should().Be(HttpStatusCode.NotFound, what);
            stream.Should().Be(detail, "the stream of {0} answers exactly as its detail, with no stream byte", what);
        }

        await using var opened = await api.OpenJobStreamAsync(kept);
        (await opened.NextEventAsync("job")).GetProperty("id").GetString().Should().Be(kept.Value, "a stored job's stream opens, so the 404s above are about the ids");
    }

    public static async Task TheJobStream_SendsTheJobThenEveryLine_ThenOnlyWhatChanged_AndEndsWhenTheJobIsDeletedAsync(JobsApi api)
    {
        var store = api.Store;
        var id = await api.Jobs.CreateAsync();
        var run = await ClaimAsync(store, id, "node-a");
        await AppendAsync(store, id, run, [StreamLine("first", 0), StreamLine("second", 1)], truncated: false, JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(id, run.LeaseToken, 0.25, "starting", Ct)).Should().BeTrue();
        await using var stream = await api.OpenJobStreamAsync(id);

        var opened = await stream.ReadAsync();
        var job = await stream.NextEventAsync("job");
        var log = await stream.NextEventAsync("log");

        (opened.Comment, opened.Retry).Should().Be(("open", 2000), "the stream opens with a comment and asks for a reconnect after 2 s");
        var detail = await api.DetailAsync(id);
        ShouldBeTheDetailWithoutItsLog(job, detail);
        ShouldBeTheLogFrom(log, detail, 0);
        log.GetProperty("lines").GetArrayLength().Should().Be(2, "every stored line");

        await AppendAsync(store, id, run, [StreamLine("third", 2)], truncated: false, JobLogAppendOutcome.Appended);
        var added = await stream.NextEventAsync("log");

        ShouldBeTheLogFrom(added, await api.DetailAsync(id), 2);
        added.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("message").GetString()).Should().Equal(["third"], "only the line added");

        (await store.SetJobProgressAsync(id, run.LeaseToken, 0.75, "most of it", Ct)).Should().BeTrue();
        var reported = await stream.NextEventAsync("job");

        ShouldBeTheDetailWithoutItsLog(reported, await api.DetailAsync(id));
        (reported.GetProperty("progress").GetProperty("fraction").GetDouble(), reported.GetProperty("progress").GetProperty("message").GetString())
            .Should().Be((0.75, "most of it"), "a report changes the job, so it is sent again, with no log event as no line was added");

        await AppendAsync(store, id, run, [StreamLine("fourth", 3)], truncated: true, JobLogAppendOutcome.Truncated);
        var cut = await stream.NextEventAsync("log");

        ShouldBeTheLogFrom(cut, await api.DetailAsync(id), 3);
        cut.GetProperty("truncated").GetBoolean().Should().BeTrue("the log was cut after its last line");

        (await store.EndRunAsync(id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var succeeded = await stream.NextEventAsync("job");

        succeeded.GetProperty("state").GetString().Should().Be("succeeded");
        ShouldBeTheDetailWithoutItsLog(succeeded, await api.DetailAsync(id));

        (await store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();

        (await stream.EndedAsync()).Should().BeTrue("the stream ends once its job is no longer stored");
        var reconnect = await api.GetAsync(JobsApi.JobEventsPath(id));
        reconnect.Status.Should().Be(HttpStatusCode.NotFound);
        reconnect.Should().Be(await api.GetAsync("jobs/" + id.Value), "a reconnect gets the detail's 404");
    }

    // ---- The job's relations ----

    public static async Task TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedToAsync(JobsApi api)
    {
        var store = api.Store;
        var parent = await api.Jobs.CreateAsync();
        await ClaimAsync(store, parent, "node-a");
        var onSuccess = await ContinueAsync(store, parent, ContinuationCondition.OnSuccess);
        var onFailure = await ContinueAsync(store, parent, ContinuationCondition.OnFailure);
        var onCompletion = await ContinueAsync(store, parent, ContinuationCondition.OnCompletion);
        var enqueuedByHandler = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "node-a", Ct)).JobId;
        var batch = await BatchAsync(store, "nightly-export", members: 2);
        var lone = await api.Jobs.CreateAsync();
        var goneParent = await api.Jobs.CreateAsync();
        var orphan = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: goneParent), "node-a", Ct)).JobId;
        (await store.DeleteJobAsync(goneParent, "operator", Ct)).Should().NotBeNull();
        JobId[] every = [parent, onSuccess, onFailure, onCompletion, enqueuedByHandler, .. batch.Members, .. batch.Continuations, lone, goneParent, orphan];
        var parentRow = (await api.ListAsync()).GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("id").GetString() == parent.Value);

        var expected = new (JobId Id, string? Condition, JobId? ParentId, bool ParentStored, bool InBatch, JobId[] Children)[]
        {
            (parent, null, null, false, false, [enqueuedByHandler, onCompletion, onFailure, onSuccess]),
            (onSuccess, "onSuccess", parent, true, false, []),
            (onFailure, "onFailure", parent, true, false, []),
            (onCompletion, "onCompletion", parent, true, false, []),
            (enqueuedByHandler, null, parent, true, false, []),
            (batch.Members[0], null, null, false, true, []),
            (batch.Members[1], null, null, false, true, []),
            (batch.Continuations[0], "onBatchSucceeded", null, false, true, []),
            (batch.Continuations[1], "onBatchCompleted", null, false, true, []),
            (lone, null, null, false, false, []),
            (orphan, null, goneParent, false, false, []),
        };

        foreach (var (id, condition, parentId, parentStored, inBatch, children) in expected)
        {
            var detail = await api.DetailAsync(id);

            Text(detail.GetProperty("continuationCondition")).Should().Be(condition, "job {0}'s condition", id);
            Text(detail.GetProperty("parentId")).Should().Be(parentId?.Value, "job {0}'s parent id is kept, stored or not", id);
            if (parentStored)
            {
                detail.GetProperty("parent").GetRawText().Should().Be(parentRow.GetRawText(), "job {0}'s parent is shown as the jobs list shows it", id);
            }
            else
            {
                detail.GetProperty("parent").ValueKind.Should().Be(JsonValueKind.Null, "job {0} has no stored parent", id);
            }

            Text(detail.GetProperty("batchId")).Should().Be(inBatch ? batch.Id : null, "job {0}'s batch id", id);
            if (inBatch)
            {
                ShouldBeBatch(detail.GetProperty("batch"), batch.Id, "nightly-export", "open", 2);
            }
            else
            {
                detail.GetProperty("batch").ValueKind.Should().Be(JsonValueKind.Null, "job {0} is in no batch", id);
            }

            ChildIds(detail).Should().Equal(children.Select(c => c.Value), "job {0}'s children, newest first", id);
            JobId?[] related = [id, parentId, .. children];
            var shown = TextsOutsideTheBatch(detail);
            every.Where(j => shown.Contains(j.Value)).Should().BeEquivalentTo(
                related.OfType<JobId>(), "the detail of {0} names only the job, its parent and its children", id);
        }

        foreach (var member in batch.Members)
        {
            await SucceedAsync(store, member);
        }

        ShouldBeBatch((await api.DetailAsync(batch.Members[0])).GetProperty("batch"), batch.Id, "nightly-export", "succeeded", 2);
        ShouldBeBatch((await api.DetailAsync(batch.Continuations[1])).GetProperty("batch"), batch.Id, "nightly-export", "succeeded", 2);
        var failing = await BatchAsync(store, "one that fails", members: 1);
        var run = await ClaimAsync(store, failing.Members[0], "node-a");
        (await store.EndRunAsync(failing.Members[0], run.LeaseToken, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.PermanentFailure), Ct))
            .Should().NotBeNull();
        ShouldBeBatch((await api.DetailAsync(failing.Members[0])).GetProperty("batch"), failing.Id, "one that fails", "completed", 1);
    }

    public static async Task TheJobStream_ResendsTheJob_WhenItsParentAChildOrItsBatchChangesStateAsync(JobsApi api)
    {
        var store = api.Store;
        var parent = await api.Jobs.CreateAsync();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "node-a", Ct)).JobId;
        var child = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: id), "node-a", Ct)).JobId;
        await using (var stream = await api.OpenJobStreamAsync(id))
        {
            (await stream.NextEventAsync("job")).GetProperty("parent").GetProperty("state").GetString().Should().Be("enqueued");
            await stream.NextEventAsync("log");

            await ClaimAsync(store, parent, "node-a");
            var parentClaimed = await stream.NextEventAsync("job");

            parentClaimed.GetProperty("parent").GetProperty("state").GetString().Should().Be("processing", "the parent's new state is sent");
            ShouldBeTheDetailWithoutItsLog(parentClaimed, await api.DetailAsync(id));

            await ClaimAsync(store, child, "node-a");
            var childClaimed = await stream.NextEventAsync("job");

            childClaimed.GetProperty("children")[0].GetProperty("state").GetString().Should().Be("processing", "the child's new state is sent");
            ShouldBeTheDetailWithoutItsLog(childClaimed, await api.DetailAsync(id));
        }

        var batch = await BatchAsync(store, "nightly-export", members: 1);
        await using (var stream = await api.OpenJobStreamAsync(batch.Continuations[1]))
        {
            (await stream.NextEventAsync("job")).GetProperty("batch").GetProperty("state").GetString().Should().Be("open");
            await stream.NextEventAsync("log");

            var run = await ClaimAsync(store, batch.Members[0], "node-a");
            (await store.EndRunAsync(batch.Members[0], run.LeaseToken, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.PermanentFailure), Ct))
                .Should().NotBeNull();

            // The batch is read after the job in each tick, so the first event after the write shows the batch's new state.
            (await stream.NextEventAsync("job")).GetProperty("batch").GetProperty("state").GetString().Should().Be("completed", "the batch's new state is sent");
        }
    }

    /// <summary>Every string the detail holds but those of its batch, whose id the store may number as it numbers jobs.</summary>
    private static HashSet<string> TextsOutsideTheBatch(JsonElement detail)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        Collect(detail);
        return texts;

        void Collect(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    texts.Add(element.GetString()!);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item);
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject().Where(p => p.Name is not ("batch" or "batchId")))
                    {
                        Collect(property.Value);
                    }

                    break;
            }
        }
    }

    private static void ShouldBeBatch(JsonElement batch, string id, string name, string state, int members)
    {
        batch.EnumerateObject().Select(p => p.Name).Should().Equal(["id", "name", "state", "memberCount"], "a batch carries these and nothing else");
        (batch.GetProperty("id").GetString(), batch.GetProperty("name").GetString(), batch.GetProperty("state").GetString(), batch.GetProperty("memberCount").GetInt32())
            .Should().Be((id, name, state, members));
    }

    private static async Task<JobId> ContinueAsync(IJobStore store, JobId parent, ContinuationCondition condition) =>
        (await store.CreateContinuationAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), condition, "node-a", Ct))!.JobId;

    /// <summary>A batch of <paramref name="members"/> plain jobs with an OnBatchSucceeded and an OnBatchCompleted continuation, in that order.</summary>
    private static async Task<(string Id, JobId[] Members, JobId[] Continuations)> BatchAsync(IJobStore store, string name, int members)
    {
        var creation = await store.CreateBatchAsync(
            new NewBatch(
                name,
                [.. Enumerable.Range(0, members).Select(_ => new NewJob("PlainJob", "{}", "batch"))],
                [
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchCompleted),
                ]),
            "client",
            Ct);
        creation.BatchId.Should().NotBeNull();
        return (creation.BatchId!, [.. creation.Members.Select(m => m.JobId)], [.. creation.Continuations.Select(c => c.JobId)]);
    }

    private static async Task SucceedAsync(IJobStore store, JobId id)
    {
        var run = await ClaimAsync(store, id, "node-a");
        (await store.EndRunAsync(id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
    }

    /// <summary>
    /// A job stream's job event: the job's detail as <c>GET jobs/{id}</c> answers it, every property but its log, which
    /// log events carry, byte for byte.
    /// </summary>
    public static void ShouldBeTheDetailWithoutItsLog(JsonElement job, JsonElement detail)
    {
        job.EnumerateObject().Select(p => p.Name).Should().Equal(
            detail.EnumerateObject().Select(p => p.Name).Where(n => n != "log"), "a job event is the detail without its log, in its order");
        foreach (var property in job.EnumerateObject())
        {
            property.Value.GetRawText().Should().Be(detail.GetProperty(property.Name).GetRawText(), "the job event's {0} is the detail's", property.Name);
        }
    }

    /// <summary>A job stream's log event: the detail's lines from line <paramref name="from"/> on, byte for byte, and its cut.</summary>
    public static void ShouldBeTheLogFrom(JsonElement log, JsonElement detail, int from)
    {
        log.EnumerateObject().Select(p => p.Name).Should().Equal(["from", "lines", "truncated"], "a log event carries these and nothing else");
        log.GetProperty("from").GetInt32().Should().Be(from);
        var shown = detail.GetProperty("log");
        log.GetProperty("lines").EnumerateArray().Select(l => l.GetRawText()).Should().Equal(
            shown.GetProperty("lines").EnumerateArray().Skip(from).Select(l => l.GetRawText()), "the lines from {0} on, as the detail shows them", from);
        log.GetProperty("truncated").GetBoolean().Should().Be(shown.GetProperty("truncated").GetBoolean());
    }

    private static JobLogLine StreamLine(string message, int second) => new()
    {
        At = JobNode.Start.AddSeconds(second),
        Level = LogLevel.Information,
        Category = "Mail.SendHandler",
        Message = message,
        Properties = [new("Second", second.ToString(CultureInfo.InvariantCulture))],
        Attempt = 1,
    };

    private static async Task AppendAsync(IJobStore store, JobId id, ClaimedJob run, JobLogLine[] lines, bool truncated, JobLogAppendOutcome outcome) =>
        (await store.AppendJobLogAsync(id, run.LeaseToken, new JobLogAppend { Lines = lines, Truncated = truncated, Limit = _logLimit }, Ct)).Should().Be(outcome);

    /// <summary>
    /// Stores a job through the store's own operations whose log holds lines of two attempts at three levels, with
    /// properties (a null value and a repeated key among them), quotes, markup and text outside ASCII in a message, an
    /// empty message and an exception, and is marked truncated; its latest progress, 0.5 with a message, was reported in
    /// the second attempt after one in the first, and the job then succeeded. Returns its id and the lines as written.
    /// </summary>
    public static async Task<(JobId Id, IReadOnlyList<JobLogLine> Lines)> LoggedJobAsync(IJobStore store)
    {
        var at = new DateTimeOffset(2026, 11, 10, 9, 30, 0, TimeSpan.Zero);
        JobLogLine[] first =
        [
            new()
            {
                At = at,
                Level = LogLevel.Information,
                Category = "Mail.SendHandler",
                Message = "exporting \"rows\" <b>zq</b> & é中",
                Properties = [new("Rows", "42"), new("Note", null)],
                Attempt = 1,
            },
            new()
            {
                // The same instant at another offset, which the API writes in UTC.
                At = at.ToOffset(TimeSpan.FromHours(2)).AddSeconds(1).AddMilliseconds(250),
                Level = LogLevel.Warning,
                Category = "Mail.Client",
                Message = "the mail server is slow",
                Attempt = 1,
            },
        ];
        JobLogLine[] second =
        [
            new()
            {
                At = at.AddMinutes(1),
                Level = LogLevel.Information,
                Category = "Mail.SendHandler",
                Message = string.Empty,
                Properties = [new("Part", "1"), new("Part", "2")],
                Attempt = 2,
            },
            new()
            {
                At = at.AddMinutes(1) + TimeSpan.FromMicroseconds(1500),
                Level = LogLevel.Error,
                Category = "Mail.SendHandler",
                Message = "the send failed",
                Exception = "System.InvalidOperationException: the mail server refused it\n   at Mailer.Send()",
                Attempt = 2,
            },
        ];

        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 3), "client", Ct)).JobId;
        var claim = await ClaimAsync(store, id, "node-a");
        (await store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = first, Limit = _logLimit }, Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0.25, "starting", Ct)).Should().BeTrue();
        (await store.EndRunAsync(id, claim.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Contain(id, "its retry is due at once");
        claim = await ClaimAsync(store, id, "node-b");
        (await store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = second, Truncated = true, Limit = _logLimit }, Ct))
            .Should().Be(JobLogAppendOutcome.Truncated, "the writer dropped lines after these");
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0.5, "sent 1 of 2 parts", Ct)).Should().BeTrue();
        (await store.EndRunAsync(id, claim.LeaseToken, "node-b", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        return (id, [.. first, .. second]);
    }

    // ---- Helpers ----

    /// <summary>A state's or reason's name in the JSON API: the enum member's name in camel case.</summary>
    public static string Name(JobState state) => Camel(state.ToString());

    /// <summary>A time as the list's from and before take it: ISO 8601 with its offset, to the tick, percent-encoded.</summary>
    public static string Time(DateTimeOffset at) =>
        Uri.EscapeDataString(at.Offset == TimeSpan.Zero
            ? at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture)
            : at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture));

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static async Task<List<string>> ListIdsAsync(JobsApi api, string query) => await api.ListAllAsync(query, JobsApi.DefaultLimit);

    private static List<string> ChildIds(JsonElement detail) =>
        [.. detail.GetProperty("children").EnumerateArray().Select(j => j.GetProperty("id").GetString()!)];

    private static async Task<ClaimedJob> ClaimAsync(IJobStore store, JobId id, string node)
    {
        var claimed = (await store.ClaimJobByIdAsync(id, node, _lease, Ct)).Claimed;
        claimed.Should().NotBeNull("{0} is enqueued", id);
        return claimed!;
    }

    private static void ShouldSummarise(JsonElement json, JobInfo job)
    {
        json.GetProperty("id").GetString().Should().Be(job.Id.Value);
        json.GetProperty("name").GetString().Should().Be(job.Name);
        json.GetProperty("queue").GetString().Should().Be(job.Queue);
        json.GetProperty("state").GetString().Should().Be(Name(job.State));
        json.GetProperty("priority").GetInt32().Should().Be(job.Priority);
        json.GetProperty("attempt").GetInt32().Should().Be(job.Attempt);
        json.GetProperty("maxAttempts").GetInt32().Should().Be(job.MaxAttempts);
        json.GetProperty("createdAt").GetDateTimeOffset().Should().Be(job.CreatedAt);
        json.GetProperty("createdAt").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero, "times are written in UTC");
        At(json, "scheduledAt").Should().Be(job.ScheduledAt);
        At(json, "retryAt").Should().Be(job.RetryAt);
        (json.GetProperty("parentId").ValueKind == JsonValueKind.Null ? null : json.GetProperty("parentId").GetString()).Should().Be(job.ParentId?.Value);
    }

    private static void ShouldBeAttempt(JsonElement attempt, int number, string node, DateTimeOffset? startedAt, DateTimeOffset? endedAt, string outcome, string? reason)
    {
        attempt.GetProperty("number").GetInt32().Should().Be(number);
        attempt.GetProperty("node").GetString().Should().Be(node);
        At(attempt, "startedAt").Should().Be(startedAt);
        At(attempt, "endedAt").Should().Be(endedAt);
        attempt.GetProperty("outcome").GetString().Should().Be(outcome);
        (attempt.GetProperty("reason").ValueKind == JsonValueKind.Null ? null : attempt.GetProperty("reason").GetString()).Should().Be(reason);
    }

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetString();

    private static DateTimeOffset? At(JsonElement json, string property) =>
        json.GetProperty(property).ValueKind == JsonValueKind.Null ? null : json.GetProperty(property).GetDateTimeOffset();

    private static async Task<HashSet<JobId>> FiledAsync(IJobStore store, string index, string value)
    {
        var filed = new HashSet<JobId>();
        JobId? after = null;
        IReadOnlyList<JobId> page;
        do
        {
            page = await store.QueryAsync(index, value, new JobIndexPage(JobIndexPage.MaxSize, after), Ct);
            filed.UnionWith(page);
            after = page.Count > 0 ? page[^1] : after;
        }
        while (page.Count == JobIndexPage.MaxSize);

        // The index can hold entries of jobs no longer stored; the list shows only stored jobs.
        var stored = new HashSet<JobId>();
        foreach (var id in filed)
        {
            if (await store.GetJobAsync(id, Ct) is not null)
            {
                stored.Add(id);
            }
        }

        return stored;
    }
}
