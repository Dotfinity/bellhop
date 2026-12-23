using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// <c>GET {path}/api/recurring/history</c> and the settings of <c>GET {path}/api/recurring</c> over the in-memory store,
/// on a fake clock: a recurring job's 50 newest occurrences, made by the scheduler, by the trigger action and by writes
/// to the store, each with its outcome, its job and the run time of its job's latest attempt, and each job's misfire,
/// overlap and validity-window settings. Expectations come from what each test wrote and from the store's own records.
/// </summary>
public sealed class DashboardRecurringHistoryTests
{
    private const string _name = "history-job";
    private const string _node = "history-node";

    private static readonly TimeSpan _lease = TimeSpan.FromHours(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "the report failed", "at Report.Run()");

    private static readonly string[] _occurrenceProperties =
        ["id", "state", "scheduledFor", "jobId", "skipReason", "jobState", "outcome", "startedAt", "endedAt", "durationSeconds"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "REQ-237")]
    public async Task OfSixtyOccurrencesInEveryState_TheFiftyNewestAreShownNewestFirst_EachWithItsOutcomeJobAndTheLastAttemptsRunTime()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        var expected = new Dictionary<long, Expected>();

        // The 42 oldest, written to the store, each run for a time of its own.
        for (var i = 0; i < 42; i++)
        {
            var (id, job) = await StartedAsync(api, OverlapPolicy.Skip);
            expected[id] = Expected.Finished("succeeded", await SucceedAsync(api, job, TimeSpan.FromSeconds(1 + (i % 5))));
        }

        // Three made by the scheduler on the store's clock: one that ran, one whose job is still running when the
        // third is due, which the overlap policy Skip skips.
        await api.Manager.AddAsync(_name, "* * * * *", new SendWelcomeEmail("history@example.com"), ct: Ct);
        var worker = await api.StartWorkerAsync(claims: false);
        var ran = await ScheduledAsync(api, worker);
        ran.State.Should().Be(RecurringOccurrenceState.Started);
        expected[ran.Id] = Expected.Finished("succeeded", await SucceedAsync(api, ran.JobId!, TimeSpan.FromSeconds(2)));
        var running = await ScheduledAsync(api, worker);
        running.State.Should().Be(RecurringOccurrenceState.Started);
        var runningClaim = await ClaimAsync(api, running.JobId!);
        var runningFrom = await api.Store.GetUtcNowAsync(Ct);
        var overlapped = await ScheduledAsync(api, worker);
        (overlapped.State, overlapped.SkipReason).Should().Be((RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap));
        expected[overlapped.Id] = Expected.Skipped("overlap");
        api.Clock.Advance(TimeSpan.FromSeconds(1));
        (await api.Store.EndRunAsync(running.JobId!, runningClaim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        expected[running.Id] = Expected.Finished("succeeded", (await api.Store.GetUtcNowAsync(Ct) - runningFrom).TotalSeconds);

        // Two made by the trigger action: one starts, the second finds its job unfinished.
        var triggered = (await api.ActAsync("recurring/trigger", OperateApiChecks.Body(("name", _name)))).GetProperty("occurrence");
        var refused = (await api.ActAsync("recurring/trigger", OperateApiChecks.Body(("name", _name)))).GetProperty("occurrence");
        (triggered.GetProperty("state").GetString(), refused.GetProperty("skipReason").GetString()).Should().Be(("started", "overlap"));
        expected[refused.GetProperty("id").GetInt64()] = Expected.Skipped("overlap");
        expected[triggered.GetProperty("id").GetInt64()] = Expected.Finished(
            "succeeded", await SucceedAsync(api, new JobId(triggered.GetProperty("jobId").GetString()!), TimeSpan.FromSeconds(1.5)));

        // Thirteen more written to the store, one of each outcome and skip reason.
        var (succeeded, succeededJob) = await StartedAsync(api, OverlapPolicy.Allow);
        expected[succeeded] = Expected.Finished("succeeded", await SucceedAsync(api, succeededJob, TimeSpan.FromSeconds(7)));

        var (retried, retriedJob) = await StartedAsync(api, OverlapPolicy.Allow, maxAttempts: 2);
        var first = await ClaimAsync(api, retriedJob);
        api.Clock.Advance(TimeSpan.FromSeconds(2));
        (await api.Store.EndRunAsync(retriedJob, first.LeaseToken, _node, RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        api.Clock.Advance(TimeSpan.FromSeconds(30));
        (await api.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), _node, Ct)).Promoted.Should().Contain(retriedJob, "its retry is due");
        var second = await ClaimAsync(api, retriedJob);
        api.Clock.Advance(TimeSpan.FromSeconds(5));
        (await api.Store.EndRunAsync(retriedJob, second.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        expected[retried] = Expected.Finished("deadLettered", 5);

        var (cancelledRunning, cancelledRunningJob) = await StartedAsync(api, OverlapPolicy.Allow);
        var cancelClaim = await ClaimAsync(api, cancelledRunningJob);
        (await api.Store.CancelJobAsync(cancelledRunningJob, _node, Ct))!.Job.CancellationRequested.Should().BeTrue();
        api.Clock.Advance(TimeSpan.FromSeconds(3));
        (await api.Store.EndRunAsync(cancelledRunningJob, cancelClaim.LeaseToken, _node, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
        expected[cancelledRunning] = Expected.Finished("cancelled", 3);

        var (cancelledWaiting, cancelledWaitingJob) = await StartedAsync(api, OverlapPolicy.Allow);
        (await api.Store.CancelJobAsync(cancelledWaitingJob, _node, Ct))!.Changed.Should().BeTrue();
        expected[cancelledWaiting] = new Expected("cancelled", null, "cancelled", null, Started: false, Ended: false);

        var (removed, removedJob) = await StartedAsync(api, OverlapPolicy.Allow);
        await SucceedAsync(api, removedJob, TimeSpan.FromSeconds(4));
        (await api.Store.DeleteJobAsync(removedJob, _node, Ct)).Should().NotBeNull();
        expected[removed] = new Expected("jobRemoved", null, null, null, Started: false, Ended: false);

        var (processing, processingJob) = await StartedAsync(api, OverlapPolicy.Allow);
        await ClaimAsync(api, processingJob);
        api.Clock.Advance(TimeSpan.FromSeconds(6));
        expected[processing] = new Expected("unfinished", null, "processing", null, Started: true, Ended: false);

        var (enqueued, _) = await StartedAsync(api, OverlapPolicy.Allow);
        expected[enqueued] = new Expected("unfinished", null, "enqueued", null, Started: false, Ended: false);

        expected[await DecidedAsync(api, OverlapPolicy.Skip, RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap)] = Expected.Skipped("overlap");

        var paused = await DecidedAsync(api, OverlapPolicy.Queue, RecurringOccurrenceState.Waiting);
        (await api.ChangedAsync("recurring/pause", OperateApiChecks.Body(("name", _name)))).Should().BeTrue();
        (await api.ChangedAsync("recurring/resume", OperateApiChecks.Body(("name", _name)))).Should().BeTrue();
        expected[paused] = Expected.Skipped("paused");

        var orphaned = await DecidedAsync(api, OverlapPolicy.Queue, RecurringOccurrenceState.Waiting);
        expected[await DecidedAsync(api, OverlapPolicy.Queue, RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull)] = Expected.Skipped("queueFull");
        var active = await OperateApiChecks.StoredAsync(api, _name);
        (await api.Store.ReplaceRecurringAsync(active, active with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active }, Ct)).Should().BeTrue();
        var orphan = await OperateApiChecks.StoredAsync(api, _name);
        (await api.Store.ReplaceRecurringAsync(orphan, orphan with { State = RecurringJobState.Active, StateBeforeOrphan = null }, Ct)).Should().BeTrue();
        expected[orphaned] = Expected.Skipped("orphaned");

        var removedWhileWaiting = await DecidedAsync(api, OverlapPolicy.Queue, RecurringOccurrenceState.Waiting);
        (await api.Manager.RemoveAsync(_name, Ct)).Should().BeTrue();
        await api.Manager.AddAsync(_name, "* * * * *", new SendWelcomeEmail("history@example.com"), ct: Ct);
        expected[removedWhileWaiting] = Expected.Skipped("removed");

        expected[await DecidedAsync(api, OverlapPolicy.Queue, RecurringOccurrenceState.Waiting)] =
            new Expected("waiting", null, null, null, Started: false, Ended: false);

        var all = await api.Store.GetOccurrencesAsync(_name, Ct);
        all.Should().HaveCount(60);
        expected.Keys.Should().BeEquivalentTo(all.Select(o => o.Id), "the test knows what each occurrence came to");

        var history = await api.ReadAsync("recurring/history?name=" + Uri.EscapeDataString(_name));

        history.EnumerateObject().Select(p => p.Name).Should().Equal(["name", "occurrences"]);
        history.GetProperty("name").GetString().Should().Be(_name);
        var rows = history.GetProperty("occurrences").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("id").GetInt64()).Should().Equal(
            all.Select(o => o.Id).Reverse().Take(DashboardRecurring.HistoryCount), "the 50 newest, newest first");
        rows.Select(r => r.GetProperty("id").GetInt64()).Should().NotIntersectWith(all.Take(10).Select(o => o.Id), "the 10 oldest are not shown");
        foreach (var row in rows)
        {
            await ShouldShowAsync(api, row, all.Single(o => o.Id == row.GetProperty("id").GetInt64()), expected[row.GetProperty("id").GetInt64()]);
        }

        rows.Select(r => r.GetProperty("outcome").GetString()).Distinct().Should().BeEquivalentTo(
            ["succeeded", "deadLettered", "cancelled", "unfinished", "jobRemoved", "waiting", "skipped"], "every outcome is among them");
        rows.Select(r => Text(r.GetProperty("skipReason"))).OfType<string>().Distinct().Should().BeEquivalentTo(
            ["overlap", "queueFull", "paused", "orphaned", "removed"], "every skip reason is among them");
    }

    [Fact]
    [Trait("Req", "REQ-329")]
    public async Task AJobWithSevenOccurrences_ShowsAllSeven_NeverAnotherJobs_AndKeepsThemOnceTheJobIsRemoved()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        await api.Manager.AddAsync("seven", "0 * * * *", new SendWelcomeEmail("seven@example.com"), ct: Ct);
        await api.Manager.AddAsync("seven-neighbour", "0 * * * *", new SendWelcomeEmail("neighbour@example.com"), ct: Ct);
        var seven = new List<long>();
        var neighbour = new List<long>();
        for (var i = 0; i < 7; i++)
        {
            seven.Add((await api.Store.CreateOccurrenceAsync(Occurrence("seven", OverlapPolicy.Allow), _node, Ct)).Occurrence.Id);
            if (i % 2 == 0)
            {
                neighbour.Add((await api.Store.CreateOccurrenceAsync(Occurrence("seven-neighbour", OverlapPolicy.Allow), _node, Ct)).Occurrence.Id);
            }

            await api.TickAsync();
        }

        var shown = await IdsAsync(api, "seven");
        var others = await IdsAsync(api, "seven-neighbour");
        (await api.Manager.RemoveAsync("seven", Ct)).Should().BeTrue();
        var afterRemoval = await IdsAsync(api, "seven");
        var never = await IdsAsync(api, "never-added");

        shown.Should().Equal(Enumerable.Reverse(seven), "all seven, newest first");
        others.Should().Equal(Enumerable.Reverse(neighbour), "the other job's own, and none of the first's");
        afterRemoval.Should().Equal(shown, "occurrences belong to the name, so they outlive the job");
        never.Should().BeEmpty("a name with no occurrence has none to show");
    }

    [Fact]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "INV-202")]
    public async Task TheList_ShowsEachJobsMisfireAndOverlapPolicies_WithTheirMaxima_AndItsValidityWindow()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        var from = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.FromHours(2));
        var until = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        (string Name, RecurringJobOptions? Options, string Misfire, int MaxRunAll, string Overlap, int MaxQueued, DateTimeOffset? From, DateTimeOffset? Until)[] jobs =
        [
            ("set-nothing", null, "runOnce", 1, "skip", 1, null, null),
            ("misfire-skip", new() { MisfirePolicy = MisfirePolicy.Skip }, "skip", 1, "skip", 1, null, null),
            ("misfire-run-all", new() { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 4 }, "runAll", 4, "skip", 1, null, null),
            ("overlap-queue", new() { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 }, "runOnce", 1, "queue", 3, null, null),
            ("overlap-allow", new() { OverlapPolicy = OverlapPolicy.Allow }, "runOnce", 1, "allow", 1, null, null),
            ("overlap-cancel", new() { OverlapPolicy = OverlapPolicy.CancelPrevious }, "runOnce", 1, "cancelPrevious", 1, null, null),
            ("window", new() { ActiveFrom = from, ActiveUntil = until }, "runOnce", 1, "skip", 1, from, until),
            ("window-from", new() { ActiveFrom = from }, "runOnce", 1, "skip", 1, from, null),
            ("window-until", new() { ActiveUntil = until }, "runOnce", 1, "skip", 1, null, until),
        ];
        foreach (var job in jobs)
        {
            await api.Manager.AddAsync(job.Name, "0 * * * *", new SendWelcomeEmail("settings@example.com"), job.Options, Ct);
        }

        var listed = await api.RecurringListAsync();

        foreach (var job in jobs)
        {
            var json = listed.Single(j => j.Name == job.Name).Job;
            var stored = await OperateApiChecks.StoredAsync(api, job.Name);
            (json.GetProperty("misfirePolicy").GetString(), json.GetProperty("maxRunAllOccurrences").GetInt32()).Should().Be((job.Misfire, job.MaxRunAll), job.Name);
            (json.GetProperty("overlapPolicy").GetString(), json.GetProperty("maxQueuedOccurrences").GetInt32()).Should().Be((job.Overlap, job.MaxQueued), job.Name);
            Time(json.GetProperty("activeFrom")).Should().Be(job.From, job.Name).And.Be(stored.ActiveFrom);
            Time(json.GetProperty("activeUntil")).Should().Be(job.Until, job.Name).And.Be(stored.ActiveUntil);
            foreach (var bound in new[] { json.GetProperty("activeFrom"), json.GetProperty("activeUntil") }.Where(b => b.ValueKind != JsonValueKind.Null))
            {
                Time(bound)!.Value.Offset.Should().Be(TimeSpan.Zero, "the window is written in UTC ({0})", job.Name);
            }
        }
    }

    public static TheoryData<string, string> RefusedQueries => new()
    {
        { "", "has no name" },
        { "?name=", "has no name" },
        { "?name=a&name=b", "more than once" },
        { "?name=a&limit=50", "does not take" },
        { "?name=%20padded", "white space" },
        { "?name=bad%07name", "control character" },
        { "?name=" + new string('n', 201), "The query's name" },
    };

    [Theory]
    [MemberData(nameof(RefusedQueries))]
    [Trait("Req", "REQ-329")]
    public async Task AMissingRepeatedUnknownOrInvalidName_Is400SayingWhat_WithoutQuotingIt(string query, string problem)
    {
        await using var api = await MemoryOperateApi.StartAsync();

        var (status, mediaType, body) = await GetAsync(api, "recurring/history" + query, OperateApi.Viewer);

        (status, mediaType).Should().Be((HttpStatusCode.BadRequest, "application/problem+json"), body);
        using var document = JsonDocument.Parse(body);
        var detail = document.RootElement.GetProperty("detail").GetString()!;
        detail.Should().StartWith("The query").And.Contain(problem);
        detail.Should().NotContain("padded").And.NotContain("nnnnn");
        document.RootElement.TryGetProperty("occurrences", out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-329")]
    public async Task AViewer_AndAReadOnlyDashboard_MayReadTheHistory_AndAnAnonymousCallerMayNot()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        await api.Manager.AddAsync(_name, "0 * * * *", new SendWelcomeEmail("read@example.com"), ct: Ct);
        await api.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Skip), _node, Ct);
        var relative = "recurring/history?name=" + _name;

        var viewer = await GetAsync(api, relative, OperateApi.Viewer);
        var readOnly = await GetAsync(api, relative, OperateApi.Viewer, OperateApi.ReadOnlyPath);
        var anonymous = await GetAsync(api, relative, null);

        viewer.Status.Should().Be(HttpStatusCode.OK, viewer.Body);
        JsonDocument.Parse(viewer.Body).RootElement.GetProperty("occurrences").GetArrayLength().Should().Be(1);
        (readOnly.Status, readOnly.Body).Should().Be((HttpStatusCode.OK, viewer.Body), "the history changes nothing, so a read-only dashboard serves it");
        anonymous.Status.Should().Be(HttpStatusCode.Unauthorized, "the history needs view permission");
    }

    // ---- Helpers ----

    /// <summary>What a history row should say of an occurrence, from what the test made of it.</summary>
    /// <param name="Started">Whether the row has the latest attempt's start.</param>
    /// <param name="Ended">Whether the row has that attempt's end.</param>
    private sealed record Expected(string Outcome, string? SkipReason, string? JobState, double? Duration, bool Started, bool Ended)
    {
        public static Expected Finished(string outcome, double seconds) => new(outcome, null, outcome, seconds, Started: true, Ended: true);

        public static Expected Skipped(string reason) => new("skipped", reason, null, null, Started: false, Ended: false);
    }

    /// <summary>Checks one row against the store's occurrence, its job and the job's history, and what the test expects.</summary>
    private static async Task ShouldShowAsync(OperateApi api, JsonElement row, RecurringOccurrence occurrence, Expected expected)
    {
        var id = occurrence.Id;
        row.EnumerateObject().Select(p => p.Name).Should().Equal(_occurrenceProperties, "occurrence {0} carries these and nothing else", id);
        row.GetProperty("state").GetString().Should().Be(Camel(occurrence.State.ToString()), "occurrence {0}", id);
        Time(row.GetProperty("scheduledFor")).Should().Be(occurrence.ScheduledFor, "occurrence {0}", id);
        Text(row.GetProperty("jobId")).Should().Be(occurrence.JobId?.Value, "occurrence {0}", id);
        Text(row.GetProperty("skipReason")).Should().Be(expected.SkipReason, "occurrence {0}", id);
        Text(row.GetProperty("skipReason")).Should().Be(occurrence.SkipReason is { } reason ? Camel(reason.ToString()) : null);
        row.GetProperty("outcome").GetString().Should().Be(expected.Outcome, "occurrence {0}", id);
        Text(row.GetProperty("jobState")).Should().Be(expected.JobState, "occurrence {0}", id);
        Number(row.GetProperty("durationSeconds")).Should().Be(expected.Duration, "occurrence {0} ran its latest attempt for that long", id);
        (Time(row.GetProperty("startedAt")) is not null, Time(row.GetProperty("endedAt")) is not null).Should().Be((expected.Started, expected.Ended), "occurrence {0}", id);
        if (occurrence.JobId is not { } jobId || await api.Store.GetJobAsync(jobId, Ct) is not { } job)
        {
            return;
        }

        Text(row.GetProperty("jobState")).Should().Be(Camel(job.State.ToString()), "the job's state as stored ({0})", id);
        var history = (await api.Store.GetJobHistoryAsync(jobId, Ct))!;
        var start = history.Select((t, i) => (t, i)).LastOrDefault(e => e.t.To == JobState.Processing);
        if (start.t is null)
        {
            return;
        }

        var end = history.Skip(start.i + 1).FirstOrDefault(t => t.From == JobState.Processing);
        Time(row.GetProperty("startedAt")).Should().Be(start.t.At, "the latest attempt's start ({0})", id);
        Time(row.GetProperty("endedAt")).Should().Be(end?.At, "the latest attempt's end ({0})", id);
        if (expected.Duration is not null)
        {
            Number(row.GetProperty("durationSeconds")).Should().Be((end!.At - start.t.At).TotalSeconds, "the latest attempt's end less its start ({0})", id);
        }
    }

    /// <summary>Moves the store's clock just past the job's next run and lets the worker's scheduler run; the occurrence it made.</summary>
    private static async Task<RecurringOccurrence> ScheduledAsync(MemoryOperateApi api, JobNode worker)
    {
        var due = (await OperateApiChecks.StoredAsync(api, _name)).NextRunAt!.Value;
        api.Clock.Advance(due - await api.Store.GetUtcNowAsync(Ct) + TimeSpan.FromSeconds(1));
        var before = (await api.Store.GetOccurrencesAsync(_name, Ct)).Count;

        await worker.RunTriggersAsync();

        var all = await api.Store.GetOccurrencesAsync(_name, Ct);
        all.Should().HaveCount(before + 1, "the scheduler created the occurrence due, on time");
        all[^1].ScheduledFor.Should().Be(due);
        return all[^1];
    }

    private static NewOccurrence Occurrence(string name, OverlapPolicy policy, int maxAttempts = 1) =>
        new(name, new NewJob(OperateApiChecks.WelcomeJob, "{\"Email\":\"history@example.com\"}", "default", maxAttempts: maxAttempts), policy, maxQueuedOccurrences: 1);

    /// <summary>An occurrence written to the store that starts; its id and its job.</summary>
    private static async Task<(long Id, JobId Job)> StartedAsync(OperateApi api, OverlapPolicy policy, int maxAttempts = 1)
    {
        var decision = await api.Store.CreateOccurrenceAsync(Occurrence(_name, policy, maxAttempts), _node, Ct);
        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "nothing is in its way ({0})", policy);
        return (decision.Occurrence.Id, decision.Job!.Id);
    }

    /// <summary>An occurrence written to the store, decided as <paramref name="state"/>; its id.</summary>
    private static async Task<long> DecidedAsync(
        OperateApi api, OverlapPolicy policy, RecurringOccurrenceState state, RecurringOccurrenceSkipReason? reason = null)
    {
        var occurrence = (await api.Store.CreateOccurrenceAsync(Occurrence(_name, policy), _node, Ct)).Occurrence;
        (occurrence.State, occurrence.SkipReason).Should().Be((state, reason), "the unfinished jobs are in its way ({0})", policy);
        return occurrence.Id;
    }

    private static async Task<ClaimedJob> ClaimAsync(OperateApi api, JobId id) =>
        (await api.Store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed ?? throw new InvalidOperationException($"Job {id} could not be claimed.");

    /// <summary>Claims the job, lets the store's clock run for <paramref name="runFor"/> and marks it succeeded; the run time in seconds.</summary>
    private static async Task<double> SucceedAsync(MemoryOperateApi api, JobId id, TimeSpan runFor)
    {
        var claim = await ClaimAsync(api, id);
        api.Clock.Advance(runFor);
        (await api.Store.EndRunAsync(id, claim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        return runFor.TotalSeconds;
    }

    /// <summary>The ids the history lists for <paramref name="name"/>, in its order.</summary>
    private static async Task<List<long>> IdsAsync(OperateApi api, string name) =>
        [.. (await api.ReadAsync("recurring/history?name=" + Uri.EscapeDataString(name))).GetProperty("occurrences").EnumerateArray().Select(o => o.GetProperty("id").GetInt64())];

    private static async Task<(HttpStatusCode Status, string? MediaType, string Body)> GetAsync(
        MemoryOperateApi api, string relative, Principal? principal, string path = OperateApi.Path)
    {
        using var response = await api.App.GetAsync($"{path}/api/{relative}", principal);
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync(Ct));
    }

    private static DateTimeOffset? Time(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture);

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetString();

    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
