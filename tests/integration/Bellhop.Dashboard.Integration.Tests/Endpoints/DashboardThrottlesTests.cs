using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The throttles page's JSON API over the in-memory store, on a node that registers neither the client nor the worker:
/// each key with its limit, holders, waiting count and longest wait, paged; a key's Max and a rate limit set, replaced
/// and removed; and a changed Max judged at the next claim of a worker node on the same store while the running holders
/// are left alone. Refusals change no limit.
/// </summary>
public sealed class DashboardThrottlesTests
{
    // Long enough that no handler waiting for the test is abandoned while the fake clocks move on.
    private static readonly EnqueueOptions _keyed = new() { ConcurrencyKey = "k", Timeout = TimeSpan.FromDays(30) };

    private static readonly Principal _operator = OperateApi.Operator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The list ----

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "INV-301")]
    public async Task AKeyWithMaxTwo_TwoHoldersAndThreeWaiting_IsListedWithItsLimit_ItsHolders_ThreeWaiting_AndTheLongestWait()
    {
        await using var app = await StartAsync();
        (await app.Memory.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().BeTrue();
        var jobs = new List<JobId>();
        var enqueuedAt = new List<DateTimeOffset>();
        for (var i = 0; i < 5; i++)
        {
            enqueuedAt.Add(app.Clock.GetUtcNow());
            jobs.Add((await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "throttled", concurrencyKey: "k"), "client", Ct)).JobId);
            app.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (var holder in jobs.Take(2))
        {
            (await app.Memory.ClaimJobByIdAsync(holder, "node-a", TimeSpan.FromHours(1), Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        }

        var (status, body) = await GetAsync(app, "/api/throttles", OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var key = body.GetProperty("keys").EnumerateArray().Should().ContainSingle().Subject;
        key.EnumerateObject().Select(p => p.Name).Should().Equal("key", "max", "rateLimit", "running", "holders", "waiting", "waitingSince");
        (key.GetProperty("key").GetString(), key.GetProperty("max").GetInt32(), key.GetProperty("rateLimit").ValueKind, key.GetProperty("running").GetInt64())
            .Should().Be(("k", 2, JsonValueKind.Null, 2L));
        Holders(key).Should().Equal(jobs.Take(2).Select(j => j.Value).Order(StringComparer.Ordinal));
        key.GetProperty("waiting").GetInt64().Should().Be(3);
        key.GetProperty("waitingSince").GetDateTimeOffset().Should().Be(enqueuedAt[2], "the longest-waiting job entered Enqueued then");
        body.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "INV-109")]
    public async Task ARateLimitKey_IsListedWithItsLimit_AndAKeyOnlyAProcessingJobHolds_WithNoMax()
    {
        await using var app = await StartAsync();
        (await app.Memory.SetRateLimitAsync("r", new RateLimit(100, TimeSpan.FromMinutes(1), RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        (await app.Memory.SetRateLimitAsync("daily", new RateLimit(5, TimeSpan.FromDays(1), RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        var held = (await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "throttled", concurrencyKey: "held"), "client", Ct)).JobId;
        (await app.Memory.ClaimJobByIdAsync(held, "node-a", TimeSpan.FromHours(1), Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);

        var (_, body) = await GetAsync(app, "/api/throttles", OperateApi.Viewer);

        var keys = body.GetProperty("keys").EnumerateArray().ToList();
        keys.Select(k => k.GetProperty("key").GetString()).Should().Equal("daily", "held", "r");
        RateLimitOf(keys[0]).Should().Be((5, "1.00:00:00", "fixed"));
        RateLimitOf(keys[2]).Should().Be((100, "00:01:00", "sliding"));
        foreach (var rate in new[] { keys[0], keys[2] })
        {
            (rate.GetProperty("max").ValueKind, rate.GetProperty("running").GetInt64(), Holders(rate).Count, rate.GetProperty("waiting").GetInt64(), rate.GetProperty("waitingSince").ValueKind)
                .Should().Be((JsonValueKind.Null, 0L, 0, 0L, JsonValueKind.Null));
        }

        (keys[1].GetProperty("max").ValueKind, keys[1].GetProperty("rateLimit").ValueKind, keys[1].GetProperty("running").GetInt64())
            .Should().Be((JsonValueKind.Null, JsonValueKind.Null, 1L), "a key no setting names is listed while a job holds it, a mutex");
        Holders(keys[1]).Should().Equal(held.Value);
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    public async Task TheThrottlesList_IsPagedAHundredKeysAtATime_InOrder_TheNextOfAPageStartingTheFollowingOne()
    {
        await using var app = await StartAsync();
        var keys = Enumerable.Range(0, 2 * DashboardThrottles.PageSize + 3).Select(i => $"key-{i:D3}").ToList();
        foreach (var key in keys)
        {
            (await app.Memory.SetConcurrencyKeyMaxAsync(key, 2, Ct)).Should().BeTrue();
        }

        var seen = new List<string>();
        var sizes = new List<int>();
        string? after = null;
        do
        {
            var (status, body) = await GetAsync(app, after is null ? "/api/throttles" : $"/api/throttles?after={Uri.EscapeDataString(after)}", OperateApi.Viewer);
            status.Should().Be(HttpStatusCode.OK, body.ToString());
            var page = body.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("key").GetString()!).ToList();
            sizes.Add(page.Count);
            seen.AddRange(page);
            after = body.GetProperty("next").GetString();
            if (after is not null)
            {
                after.Should().Be(page[^1], "the next page starts after the last key shown");
            }
        }
        while (after is not null);

        sizes.Should().Equal(DashboardThrottles.PageSize, DashboardThrottles.PageSize, 3);
        seen.Should().Equal(keys);
    }

    [Theory]
    [Trait("Req", "REQ-327")]
    [InlineData("after=a&after=b")]
    [InlineData("key=k")]
    [InlineData("after=%20lead")]
    [InlineData("after=a%09b")]
    [InlineData("long")]
    public async Task TheThrottlesList_WithAQueryItDoesNotTake_Is400(string query)
    {
        await using var app = await StartAsync();
        query = query == "long" ? "after=" + new string('k', NewJob.MaxThrottleKeyLength + 1) : query;

        var (status, problem) = await GetAsync(app, "/api/throttles?" + query, OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
    }

    // ---- Changing a limit on a running deployment ----

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task RaisingAMaxFromTwoToThree_AdmitsAThirdHolderAtTheNextClaim_AndLeavesTheRunningHoldersAlone()
    {
        await using var app = await StartAsync();
        var gate = new WaitGate();
        await using var worker = await StartWorkerAsync(app, gate);
        try
        {
            (await ChangedAsync(app, "max", """{"key":"k","max":2}""")).Should().BeTrue();
            var jobs = new List<JobId>();
            for (var i = 1; i <= 4; i++)
            {
                jobs.Add((await worker.Client.EnqueueAsync(new WaitJob(i), _keyed, Ct)).JobId);
            }

            await worker.RunUntilAsync(() => gate.Running == 2, "two holders started");
            await PollAsync(worker, 3);
            gate.Started.Should().HaveCount(2, "the Max of two holds while two slots are free");
            var holders = await ProcessingAsync(app, jobs);

            (await ChangedAsync(app, "max", """{"key":"k","max":3}""")).Should().BeTrue();

            await worker.RunUntilAsync(() => gate.Running == 3, "a third holder started at the next claim");
            await PollAsync(worker, 3);
            gate.Started.Should().HaveCount(3, "the raised Max of three holds");
            foreach (var before in holders)
            {
                var now = (await app.Memory.GetJobAsync(before.Id, Ct))!;
                (now.State, now.Attempt, now.LeaseOwner, now.CancellationRequested).Should().Be((JobState.Processing, 1, before.LeaseOwner, false));
                (await app.Memory.GetJobHistoryAsync(before.Id, Ct))!.Should().HaveCount(2, "a running holder is neither released nor restarted");
            }

            var (_, list) = await GetAsync(app, "/api/throttles", OperateApi.Viewer);
            var key = list.GetProperty("keys").EnumerateArray().Should().ContainSingle().Subject;
            (key.GetProperty("max").GetInt32(), key.GetProperty("running").GetInt64(), Holders(key).Count, key.GetProperty("waiting").GetInt64())
                .Should().Be((3, 3L, 3, 1L));
            worker.Logged("WorkerStarted").Should().ContainSingle("the worker node was not restarted");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task LoweringAMaxToOneWhileTwoHoldIt_StopsNeither_AndAdmitsNoHolderUntilTheHoldersDropBelowIt()
    {
        await using var app = await StartAsync();
        var gate = new WaitGate();
        await using var worker = await StartWorkerAsync(app, gate);
        try
        {
            (await ChangedAsync(app, "max", """{"key":"k","max":2}""")).Should().BeTrue();
            var jobs = new List<JobId>();
            for (var i = 1; i <= 3; i++)
            {
                jobs.Add((await worker.Client.EnqueueAsync(new WaitJob(i), _keyed, Ct)).JobId);
            }

            await worker.RunUntilAsync(() => gate.Running == 2, "two holders started");
            var holders = await ProcessingAsync(app, jobs);
            var waiting = jobs.Single(id => holders.All(h => h.Id != id));

            (await ChangedAsync(app, "max", """{"key":"k","max":1}""")).Should().BeTrue();

            await PollAsync(worker, 3);
            gate.Running.Should().Be(2, "both holders keep running");
            foreach (var before in holders)
            {
                var now = (await app.Memory.GetJobAsync(before.Id, Ct))!;
                (now.State, now.LeaseOwner, now.CancellationRequested).Should().Be((JobState.Processing, before.LeaseOwner, false));
            }

            (await app.Memory.GetJobAsync(waiting, Ct))!.State.Should().Be(JobState.Enqueued);

            gate.Release(Number(gate, holders[0].Id));
            await worker.RunUntilAsync(() => app.Memory.GetJobAsync(holders[0].Id, Ct).GetAwaiter().GetResult()!.State == JobState.Succeeded, "one holder ended");
            await PollAsync(worker, 3);
            (await app.Memory.GetJobAsync(waiting, Ct))!.State.Should().Be(JobState.Enqueued, "one job still holds the key, as many as the new Max");
            gate.Started.Should().HaveCount(2);

            gate.Release(Number(gate, holders[1].Id));
            await worker.RunUntilAsync(() => gate.Started.Count == 3, "the waiting job started once no job held the key");
            (await app.Memory.GetJobAsync(waiting, Ct))!.State.Should().Be(JobState.Processing);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    // ---- Setting, replacing and removing ----

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    public async Task AMax_IsSetChangedAndRemoved_EachAnsweringWhetherItChanged_AndAudited()
    {
        await using var app = await StartAsync();

        var steps = new (string Body, bool Changed, int? Stored, string Result)[]
        {
            ("""{"key":"k","max":3}""", true, 3, "set the Max to 3"),
            ("""{"key":"k","max":3}""", false, 3, "the Max already was 3"),
            ("""{"key":"k","max":2147483647}""", true, int.MaxValue, "set the Max to 2147483647"),
            ("""{"key":"k","max":null}""", true, null, "set the Max to none"),
            ("""{"key":"k","max":null}""", false, null, "the Max already was none"),
        };
        foreach (var (body, changed, stored, _) in steps)
        {
            (await ChangedAsync(app, "max", body)).Should().Be(changed, body);
            ((await ThrottleAsync(app, "k"))?.ConcurrencyKeyMax).Should().Be(stored, body);
        }

        (await ThrottleAsync(app, "k")).Should().BeNull("the removed Max leaves no setting");
        app.App.Logged("DashboardActionPerformed").Select(e => (e.Value("Action"), e.Value("Target"), e.Value("Result"))).Should().Equal(
            steps.Select(s => ((object?)"set concurrency key Max", (object?)"concurrency key \"k\"", (object?)s.Result)));
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    public async Task ARateLimit_IsSetReplacedAndRemoved_EachAnsweringWhetherItChanged_AndAudited()
    {
        await using var app = await StartAsync();
        (await app.Memory.SetConcurrencyKeyMaxAsync("r", 4, Ct)).Should().BeTrue();

        var steps = new (string Body, bool Changed, RateLimit? Stored, string Result)[]
        {
            ("""{"key":"r","limit":10,"window":"00:01:00","kind":"fixed"}""", true, new(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed),
                "set the rate limit to 10 per 00:01:00 (fixed windows)"),
            ("""{"key":"r","limit":10,"window":"00:01:00","kind":"fixed"}""", false, new(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed),
                "the rate limit already was 10 per 00:01:00 (fixed windows)"),
            ("""{"key":"r","limit":5,"window":"1.00:00:00","kind":"sliding"}""", true, new(5, TimeSpan.FromDays(1), RateLimitWindow.Sliding),
                "set the rate limit to 5 per 1.00:00:00 (sliding windows)"),
            ("""{"key":"r","limit":5,"window":"00:00:00.5","kind":"sliding"}""", true, new(5, TimeSpan.FromMilliseconds(500), RateLimitWindow.Sliding),
                "set the rate limit to 5 per 00:00:00.5000000 (sliding windows)"),
            ("""{"key":"r","limit":1,"window":"30.00:00:00","kind":"fixed"}""", true, new(1, RateLimit.MaxWindow, RateLimitWindow.Fixed),
                "set the rate limit to 1 per 30.00:00:00 (fixed windows)"),
            ("""{"key":"r"}""", true, null, "set the rate limit to none"),
            ("""{"key":"r","limit":null,"window":null,"kind":null}""", false, null, "the rate limit already was none"),
        };
        foreach (var (body, changed, stored, _) in steps)
        {
            (await ChangedAsync(app, "rate", body)).Should().Be(changed, body);
            var setting = await ThrottleAsync(app, "r");
            setting!.RateLimit.Should().Be(stored, body);
            setting.ConcurrencyKeyMax.Should().Be(4, "a rate limit's change leaves the key's Max");
        }

        app.App.Logged("DashboardActionPerformed").Select(e => (e.Value("Action"), e.Value("Target"), e.Value("Result"))).Should().Equal(
            steps.Select(s => ((object?)"set rate limit", (object?)"rate-limit key \"r\"", (object?)s.Result)));
    }

    // ---- Refusals ----

    public static TheoryData<string, string> BadBodies => new()
    {
        { "max", """{"key":"k"}""" },
        { "max", """{"key":"k","max":0}""" },
        { "max", """{"key":"k","max":-1}""" },
        { "max", """{"key":"k","max":1.5}""" },
        { "max", """{"key":"k","max":1e3}""" },
        { "max", """{"key":"k","max":2147483648}""" },
        { "max", """{"key":"k","max":"2"}""" },
        { "max", """{"max":2}""" },
        { "max", """{"key":null,"max":2}""" },
        { "max", """{"key":"","max":2}""" },
        { "max", """{"key":" k","max":2}""" },
        { "max", """{"key":"a\tb","max":2}""" },
        { "max", $$"""{"key":"{{new string('k', NewJob.MaxThrottleKeyLength + 1)}}","max":2}""" },
        { "max", """{"key":7,"max":2}""" },
        { "max", """{"key":"k","max":2,"limit":3}""" },
        { "max", """{"key":"k","max":2,"key":"j"}""" },
        { "max", """[]""" },
        { "rate", """{"key":"r","limit":10}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:01:00"}""" },
        { "rate", """{"key":"r","window":"00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":0,"window":"00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":"10","window":"00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"1m","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:00:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:00:00.0001","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"30.00:00:01","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:01:00.","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"-00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":60,"kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:01:00","kind":"hourly"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:01:00","kind":"Fixed"}""" },
        { "rate", """{"limit":10,"window":"00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":" r","limit":10,"window":"00:01:00","kind":"fixed"}""" },
        { "rate", """{"key":"r","limit":10,"window":"00:01:00","kind":"fixed","max":2}""" },
    };

    [Theory]
    [MemberData(nameof(BadBodies))]
    [Trait("Req", "REQ-327")]
    public async Task ALimitChangeWithABodyItCannotTake_Is400_AndChangesNoLimit(string action, string body)
    {
        await using var app = await StartAsync();
        var before = await SeededAsync(app);

        var (status, problem) = await PostAsync(app, $"/api/throttles/{action}", body, _operator);

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        (await SettingsAsync(app)).Should().Be(before, "a refused change changes no limit");
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    [Theory]
    [InlineData("max", """{"key":"k","max":5}""")]
    [InlineData("rate", """{"key":"r","limit":1,"window":"00:00:01","kind":"sliding"}""")]
    [Trait("Req", "REQ-327")]
    public async Task ALimitChangeAReplacedThrottleManagerRefusesWithAnArgumentException_Is400NotValid_AndAuditedAsRefused(string action, string body)
    {
        await using var app = await OverviewApp.StartAsync(
            bellhop: b => b.Services.AddSingleton<IThrottleManager>(new RefusingThrottleManager()),
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            environment: "Production");
        var before = await SeededAsync(app);

        var (status, problem) = await PostAsync(app, $"/api/throttles/{action}", body, _operator);

        (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardThrottles.NotValid), problem.ToString());
        (await SettingsAsync(app)).Should().Be(before, "the manager refused the change");
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("NotValid");
        app.App.Logged("DashboardActionFailed").Should().BeEmpty("a manager's refusal of the value is not a failure");
    }

    public static TheoryData<string, string> Changes => new()
    {
        { "max", """{"key":"k","max":5}""" },
        { "max", """{"key":"k","max":null}""" },
        { "max", """{"key":"new-key","max":5}""" },
        { "rate", """{"key":"r","limit":1,"window":"00:00:01","kind":"sliding"}""" },
        { "rate", """{"key":"r"}""" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task ALimitChangeByAViewer_Or_OnAReadOnlyDashboard_Is403_AndTheLimitIsUnchanged(string action, string body)
    {
        await using var app = await StartAsync();
        await using var readOnly = await StartAsync(readOnly: true, shared: app);
        var before = await SeededAsync(app);

        var (viewed, viewProblem) = await PostAsync(app, $"/api/throttles/{action}", body, OperateApi.Viewer);
        var (refused, readOnlyProblem) = await PostAsync(readOnly, $"/api/throttles/{action}", body, _operator);

        (viewed, viewProblem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.Forbidden, "This request has view permission; this needs operate."));
        (refused, readOnlyProblem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal));
        (await SettingsAsync(app)).Should().Be(before, "a refused change changes no limit");
        (await GetAsync(readOnly, "/api/throttles", OperateApi.Viewer)).Status.Should().Be(HttpStatusCode.OK, "the list is a read");
        (await PostAsync(app, $"/api/throttles/{action}", body, _operator)).Status.Should().Be(HttpStatusCode.OK, "the same change by an operator is made");
        (await SettingsAsync(app)).Should().NotBe(before);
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

    /// <summary>A worker node of its own on the app's store, with four slots, running wait jobs that the gate holds.</summary>
    private static Task<JobNode> StartWorkerAsync(OverviewApp app, WaitGate gate) =>
        JobNode.StartAsync(app.Memory, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 4));

    /// <summary>Lets the worker try <paramref name="claims"/> more claims.</summary>
    private static async Task PollAsync(JobNode worker, int claims)
    {
        var before = worker.Store.ClaimCalls;
        await worker.RunUntilAsync(() => worker.Store.ClaimCalls >= before + claims, $"the worker tried {claims} more claims");
    }

    /// <summary>The jobs of <paramref name="ids"/> that are processing, as stored.</summary>
    private static async Task<List<JobInfo>> ProcessingAsync(OverviewApp app, IEnumerable<JobId> ids)
    {
        var processing = new List<JobInfo>();
        foreach (var id in ids)
        {
            if (await app.Memory.GetJobAsync(id, Ct) is { State: JobState.Processing } job)
            {
                processing.Add(job);
            }
        }

        return processing;
    }

    /// <summary>The wait job's number of the job <paramref name="id"/>, as its handler reported it.</summary>
    private static int Number(WaitGate gate, JobId id) => gate.Contexts.Single(c => c.Value.JobId == id).Key;

    /// <summary>Gives key k a Max of 2 and key r a rate limit, and returns the store's settings.</summary>
    private static async Task<string> SeededAsync(OverviewApp app)
    {
        (await app.Memory.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().BeTrue();
        (await app.Memory.SetRateLimitAsync("r", new RateLimit(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        return await SettingsAsync(app);
    }

    /// <summary>Every throttle setting the store holds, as text.</summary>
    private static async Task<string> SettingsAsync(OverviewApp app) =>
        JsonSerializer.Serialize((await app.Memory.GetThrottlesAsync(Ct)).OrderBy(t => t.Key, StringComparer.Ordinal));

    private static async Task<ThrottleSettings?> ThrottleAsync(OverviewApp app, string key) =>
        (await app.Memory.GetThrottlesAsync(Ct)).SingleOrDefault(t => t.Key == key);

    private static List<string> Holders(JsonElement key) => [.. key.GetProperty("holders").EnumerateArray().Select(h => h.GetString()!)];

    private static (int Limit, string Window, string Kind) RateLimitOf(JsonElement key)
    {
        var limit = key.GetProperty("rateLimit");
        return (limit.GetProperty("limit").GetInt32(), limit.GetProperty("window").GetString()!, limit.GetProperty("kind").GetString()!);
    }

    private static async Task<bool> ChangedAsync(OverviewApp app, string action, string body)
    {
        var (status, answer) = await PostAsync(app, $"/api/throttles/{action}", body, _operator);
        status.Should().Be(HttpStatusCode.OK, "{0} answered {1}", body, answer);
        answer.EnumerateObject().Select(p => p.Name).Should().Equal("changed");
        return answer.GetProperty("changed").GetBoolean();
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

    /// <summary>An application's manager with rules of its own, stricter than Bellhop's, refusing every change.</summary>
    private sealed class RefusingThrottleManager : IThrottleManager
    {
        public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct = default) =>
            throw new ArgumentException("This application allows no Max above 4.", nameof(max));

        public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct = default) =>
            throw new ArgumentException("This application allows no window under a minute.", nameof(limit));

        public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ThrottleSettings>>([]);
    }
}
