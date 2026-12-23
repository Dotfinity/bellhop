using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The JSON API's recurring jobs (<c>/api/recurring</c>), dead letters (<c>/api/jobs?state=deadLettered</c> and
/// <c>/api/dead-letters/requeue</c>) and queues (<c>/api/queues</c>), checked the same way on every store: each store's
/// tests call these with its own <see cref="OperateApi"/>. Expectations come from the store's own data, the core's
/// public API and what each check wrote, never from the dashboard's code.
/// </summary>
internal static class OperateApiChecks
{
    /// <summary>The job type the recurring jobs create, registered on the dashboard's node and the worker's.</summary>
    public const string WelcomeJob = "send-welcome-email";

    public const string UnknownRecurringJob = "No recurring job with this name is stored, so nothing was changed.";

    /// <summary>Every operate action of these pages, by route.</summary>
    public static readonly string[] Actions =
        ["recurring/trigger", "recurring/pause", "recurring/resume", "recurring/edit", "dead-letters/requeue", "queues/pause", "queues/resume"];

    private const string _node = "checks-node";
    private const string _tag = "team:billing";
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- GET /api/recurring ----

    public static async Task TheList_ShowsEachJobDefinedInCodeAndAtRuntime_AsStored_WithItsNextRunsInItsZoneAsync(OperateApi api)
    {
        await api.Manager.AddAsync("runtime-hourly", "0 * * * *", new SendWelcomeEmail("hourly@example.com"), ct: Ct);
        await api.Manager.AddAsync(
            "runtime-kolkata",
            "17 4 * * *",
            new SendWelcomeEmail("kolkata@example.com"),
            new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Asia/Kolkata" },
            Ct);
        await api.Manager.PauseAsync("runtime-kolkata", Ct);
        await AddStoredAsync(api, Code("code-fixed", "0 3 * * *", At(2026, 12, 1, 3)));
        await AddStoredAsync(api, Code("code-overridable", "0 9 * * 1-5", At(2026, 12, 1, 14), allowOverride: true) with
        {
            TimeMode = TimeMode.Local,
            TimeZone = "America/New_York",
        });
        await AddStoredAsync(api, Code("config-quarterly", "@every 00:15:00", At(2026, 12, 1)) with { Origin = RecurringJobOrigin.Configuration });
        await AddStoredAsync(api, Code("code-orphaned", "17 5 * * *", null, allowOverride: true) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });
        var stored = await api.Store.GetRecurringJobsAsync(Ct);

        var listed = await api.RecurringListAsync();

        listed.Select(j => j.Name).Should().Equal(stored.Select(j => j.Name).Order(StringComparer.Ordinal), "every stored job, by name");
        foreach (var (name, json) in listed)
        {
            var job = stored.Single(j => j.Name == name);
            json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                [
                    "name", "origin", "state", "jobName", "schedule", "timeMode", "timeZone", "editable", "misfirePolicy", "maxRunAllOccurrences",
                    "overlapPolicy", "maxQueuedOccurrences", "activeFrom", "activeUntil", "nextRunAt", "nextRuns", "nextRunsProblem", "lastOutcome",
                ]);
            json.GetProperty("origin").GetString().Should().Be(Camel(job.Origin.ToString()), name);
            json.GetProperty("state").GetString().Should().Be(Camel(job.State.ToString()), name);
            json.GetProperty("jobName").GetString().Should().Be(job.JobName, name);
            json.GetProperty("schedule").GetString().Should().Be(job.Schedule, name);
            json.GetProperty("timeMode").GetString().Should().Be(job.TimeMode == TimeMode.Utc ? "utc" : "local", name);
            json.GetProperty("timeZone").GetString().Should().Be(job.TimeMode == TimeMode.Utc ? "UTC" : job.TimeZone, "the zone is shown next to every schedule");
            Time(json.GetProperty("nextRunAt")).Should().Be(job.NextRunAt, name);
            json.GetProperty("nextRunsProblem").ValueKind.Should().Be(JsonValueKind.Null, name);
            json.GetProperty("lastOutcome").ValueKind.Should().Be(JsonValueKind.Null, "{0} has never had an outcome", name);

            var zone = job.TimeMode == TimeMode.Utc ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(job.TimeZone!);
            var runs = NextRuns(json);
            runs.Select(r => r.UtcDateTime).Should().Equal(
                (await api.Manager.GetNextOccurrencesAsync(name, 5, Ct)).Select(o => o.UtcDateTime), "{0}'s next runs are its schedule's", name);
            runs.Should().AllSatisfy(r => r.Offset.Should().Be(zone.GetUtcOffset(r), "{0}'s runs are shown in its own zone", name));
        }

        Editable(listed, "runtime-hourly").Should().BeTrue("a job defined at runtime can be edited");
        Editable(listed, "runtime-kolkata").Should().BeTrue("a paused runtime job can be edited");
        Editable(listed, "code-fixed").Should().BeFalse("a code job not marked AllowRuntimeOverride cannot");
        Editable(listed, "code-overridable").Should().BeTrue("a code job marked AllowRuntimeOverride can");
        Editable(listed, "config-quarterly").Should().BeFalse("a configuration job cannot");
        Editable(listed, "code-orphaned").Should().BeFalse("an orphaned job cannot");

        NextRuns(listed.Single(j => j.Name == "code-fixed").Job).Should().Equal(
            [At(2026, 12, 1, 3), At(2026, 12, 2, 3), At(2026, 12, 3, 3), At(2026, 12, 4, 3), At(2026, 12, 5, 3)], "five runs from nextRunAt");
        NextRuns(listed.Single(j => j.Name == "code-overridable").Job).Select(r => r.ToString("yyyy-MM-ddTHH:mmzzz", CultureInfo.InvariantCulture))
            .Should().Equal(["2026-12-01T09:00-05:00", "2026-12-02T09:00-05:00", "2026-12-03T09:00-05:00", "2026-12-04T09:00-05:00", "2026-12-07T09:00-05:00"]);
        NextRuns(listed.Single(j => j.Name == "runtime-kolkata").Job).Should().HaveCount(5)
            .And.AllSatisfy(r => r.ToString("HH:mmzzz", CultureInfo.InvariantCulture).Should().Be("04:17+05:30"));
    }

    public static async Task LastOutcome_IsEachKindAsTheStoreRecordedItAsync(OperateApi api)
    {
        foreach (var kind in Enum.GetValues<RecurringJobOutcomeKind>())
        {
            var name = "outcome-" + Camel(kind.ToString());
            await api.Manager.AddAsync(name, "0 3 * * *", new SendWelcomeEmail("o@example.com"), ct: Ct);
            var first = await api.Store.CreateOccurrenceAsync(Occurrence(name), _node, Ct);
            var id = first.Job!.Id;
            switch (kind)
            {
                case RecurringJobOutcomeKind.Succeeded:
                    var claimed = (await api.Store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
                    (await api.Store.EndRunAsync(id, claimed.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                    break;
                case RecurringJobOutcomeKind.DeadLettered:
                    var run = (await api.Store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
                    (await api.Store.EndRunAsync(id, run.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
                    break;
                case RecurringJobOutcomeKind.Cancelled:
                    (await api.Store.CancelJobAsync(id, _node, Ct))!.Changed.Should().BeTrue();
                    break;
                default:
                    (await api.Store.CreateOccurrenceAsync(Occurrence(name), _node, Ct)).Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped);
                    break;
            }
        }

        var listed = await api.RecurringListAsync();

        foreach (var kind in Enum.GetValues<RecurringJobOutcomeKind>())
        {
            var name = "outcome-" + Camel(kind.ToString());
            var recorded = (await api.Store.LastOutcomeAsync(name, Ct))!;
            recorded.Kind.Should().Be(kind, "the setup ends {0} so", name);
            var json = listed.Single(j => j.Name == name).Job.GetProperty("lastOutcome");
            json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["kind", "occurrenceId", "scheduledFor", "jobId", "skipReason", "at"]);
            json.GetProperty("kind").GetString().Should().Be(Camel(kind.ToString()));
            json.GetProperty("occurrenceId").GetInt64().Should().Be(recorded.OccurrenceId);
            Time(json.GetProperty("scheduledFor")).Should().Be(recorded.ScheduledFor);
            Text(json.GetProperty("jobId")).Should().Be(recorded.JobId?.Value);
            Text(json.GetProperty("skipReason")).Should().Be(recorded.SkipReason is { } reason ? Camel(reason.ToString()) : null);
            Time(json.GetProperty("at")).Should().Be(recorded.At);
        }
    }

    public static async Task NextRuns_OfALocalJob_FollowTheDaylightSavingRules_InTheZonesOffsetAsync(OperateApi api)
    {
        // Europe/Berlin moves 02:00 to 03:00 on 2026-03-29 and 03:00 back to 02:00 on 2026-10-25.
        await AddStoredAsync(api, Runtime("berlin-spring", "30 2 * * *", At(2026, 3, 28, 1, 30)) with { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" });
        await AddStoredAsync(api, Runtime("berlin-fall", "30 2 * * *", At(2026, 10, 24, 0, 30)) with { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" });

        var listed = await api.RecurringListAsync();

        Shown(NextRuns(listed.Single(j => j.Name == "berlin-spring").Job)).Should().Equal(
            ["2026-03-28T02:30:00+01:00", "2026-03-29T03:00:00+02:00", "2026-03-30T02:30:00+02:00", "2026-03-31T02:30:00+02:00", "2026-04-01T02:30:00+02:00"],
            "the skipped 02:30 runs once at the end of the gap, 03:00 summer time (REQ-228)");
        Shown(NextRuns(listed.Single(j => j.Name == "berlin-fall").Job)).Should().Equal(
            ["2026-10-24T02:30:00+02:00", "2026-10-25T02:30:00+02:00", "2026-10-26T02:30:00+01:00", "2026-10-27T02:30:00+01:00", "2026-10-28T02:30:00+01:00"],
            "the repeated 02:30 runs once, at its first instance, summer time (REQ-229)");
        listed.Single(j => j.Name == "berlin-fall").Job.GetProperty("timeZone").GetString().Should().Be("Europe/Berlin");
    }

    // ---- POST /api/recurring/trigger, pause, resume ----

    public static async Task Trigger_CreatesAnOccurrenceAtOnce_DecidedByTheOverlapPolicy_AndLeavesNextRunAtAsync(OperateApi api)
    {
        await api.Manager.AddAsync("runtime-trigger", "0 * * * *", new SendWelcomeEmail("trigger@example.com"), ct: Ct);
        var before = await StoredAsync(api, "runtime-trigger");

        var first = (await api.ActAsync("recurring/trigger", Body(("name", "runtime-trigger")))).GetProperty("occurrence");
        var second = (await api.ActAsync("recurring/trigger", Body(("name", "runtime-trigger")))).GetProperty("occurrence");

        var occurrences = await api.Store.AllOccurrencesAsync("runtime-trigger", Ct);
        occurrences.Should().HaveCount(2, "each trigger created one occurrence at once");
        foreach (var json in new[] { first, second })
        {
            json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["id", "state", "scheduledFor", "jobId", "skipReason"]);
            var occurrence = occurrences.Single(o => o.Id == json.GetProperty("id").GetInt64());
            json.GetProperty("state").GetString().Should().Be(Camel(occurrence.State.ToString()));
            Time(json.GetProperty("scheduledFor")).Should().Be(occurrence.ScheduledFor);
            Text(json.GetProperty("jobId")).Should().Be(occurrence.JobId?.Value);
        }

        first.GetProperty("state").GetString().Should().Be("started");
        var job = (await api.Store.GetJobAsync(new JobId(first.GetProperty("jobId").GetString()!), Ct))!;
        (job.Name, job.State, (string?)job.Payload).Should().Be((WelcomeJob, JobState.Enqueued, before.Payload), "the stored payload");
        (second.GetProperty("state").GetString(), Text(second.GetProperty("skipReason")), Text(second.GetProperty("jobId")))
            .Should().Be(("skipped", "overlap", null), "Skip, the default overlap policy, decides it as it would a scheduled one");
        (await StoredAsync(api, "runtime-trigger")).NextRunAt.Should().Be(before.NextRunAt, "a trigger leaves the schedule alone");
    }

    public static async Task Pause_MarksItPaused_SkipsItsWaitingOccurrences_AndNoneComesOnSchedule_ThenResumeAsync(OperateApi api)
    {
        var queued = new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 1 };
        await api.Manager.AddAsync("runtime-pause", "0 * * * *", new SendWelcomeEmail("pause@example.com"), queued, Ct);
        await api.Manager.AddAsync("runtime-control", "0 * * * *", new SendWelcomeEmail("control@example.com"), ct: Ct);
        var started = (await api.ActAsync("recurring/trigger", Body(("name", "runtime-pause")))).GetProperty("occurrence");
        var waiting = (await api.ActAsync("recurring/trigger", Body(("name", "runtime-pause")))).GetProperty("occurrence");
        (started.GetProperty("state").GetString(), waiting.GetProperty("state").GetString()).Should().Be(("started", "waiting"));

        (await api.ChangedAsync("recurring/pause", Body(("name", "runtime-pause")))).Should().BeTrue();
        (await api.ChangedAsync("recurring/pause", Body(("name", "runtime-pause")))).Should().BeFalse("it is already paused");

        (await StoredAsync(api, "runtime-pause")).State.Should().Be(RecurringJobState.Paused);
        (await api.RecurringAsync("runtime-pause")).GetProperty("state").GetString().Should().Be("paused");
        var occurrences = await api.Store.AllOccurrencesAsync("runtime-pause", Ct);
        var skipped = occurrences.Single(o => o.Id == waiting.GetProperty("id").GetInt64());
        (skipped.State, skipped.SkipReason).Should().Be((RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Paused));
        occurrences.Single(o => o.Id == started.GetProperty("id").GetInt64()).State.Should().Be(RecurringOccurrenceState.Started);

        // Both due by the store's clock: the scheduler creates the active job's occurrence and none of the paused one's.
        await MakeDueAsync(api, "runtime-pause");
        await MakeDueAsync(api, "runtime-control");
        var madeDue = (await StoredAsync(api, "runtime-control")).NextRunAt!.Value;
        var worker = await api.StartWorkerAsync(claims: false);
        await UntilAsync(
            async () => (await StoredAsync(api, "runtime-control")).NextRunAt > madeDue, "the scheduler triggers the active job", worker);
        await worker.RunTriggersAsync();

        // The next run made due is off the hour, so an hour can fall due after it before the trigger reads the store's
        // clock: each instant on time gets its occurrence, and the overlap policy Skip starts only the first.
        var nextRun = (await StoredAsync(api, "runtime-control")).NextRunAt!.Value;
        var hours = Enumerable.Range(1, 2).Select(h => new DateTimeOffset(madeDue.UtcTicks - (madeDue.UtcTicks % TimeSpan.TicksPerHour), TimeSpan.Zero).AddHours(h))
            .Where(h => h < nextRun);
        var control = (await api.Store.AllOccurrencesAsync("runtime-control", Ct)).OrderBy(o => o.ScheduledFor).ToList();
        control.Select(o => o.ScheduledFor).Should().Equal([madeDue, .. hours], "every instant from the next run made due to the new next run was on time");
        control.Select(o => (o.State, o.SkipReason)).Should().Equal(
            [(RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
             .. control.Skip(1).Select(_ => (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap))],
            "the first started and the overlap policy Skip skipped the rest, its job being unfinished");

        (await api.Store.AllOccurrencesAsync("runtime-pause", Ct)).Should().HaveCount(2, "no occurrence comes on schedule while it is paused");

        (await api.ChangedAsync("recurring/resume", Body(("name", "runtime-pause")))).Should().BeTrue();
        (await api.ChangedAsync("recurring/resume", Body(("name", "runtime-pause")))).Should().BeFalse("it is already active");
        var resumed = await StoredAsync(api, "runtime-pause");
        resumed.State.Should().Be(RecurringJobState.Active);
        (await api.RecurringAsync("runtime-pause")).GetProperty("state").GetString().Should().Be("active");
    }

    // ---- POST /api/recurring/edit ----

    public static async Task Edit_OfARuntimeJob_StoresTheNewSchedule_RunningFromNow_AndKeepsPayloadAndPoliciesAsync(OperateApi api)
    {
        var options = new RecurringJobOptions
        {
            OverlapPolicy = OverlapPolicy.Queue,
            MaxQueuedOccurrences = 3,
            MisfirePolicy = MisfirePolicy.RunAll,
            MaxRunAllOccurrences = 4,
        };
        await api.Manager.AddAsync("runtime-edit", "0 * * * *", new SendWelcomeEmail("keep@example.com"), options, Ct);
        var before = await StoredAsync(api, "runtime-edit");

        var now = await api.Store.GetUtcNowAsync(Ct);
        (await api.ChangedAsync("recurring/edit", Body(("name", "runtime-edit"), ("schedule", "0 8 * * *"), ("timeMode", "utc")))).Should().BeTrue();

        var utc = await StoredAsync(api, "runtime-edit");
        utc.Should().BeEquivalentTo(
            before with { Schedule = "0 8 * * *", NextRunAt = NextDaily(now, TimeZoneInfo.Utc, new TimeSpan(8, 0, 0)) },
            o => o.Excluding(j => j.Version),
            "only the schedule changed, and nextRunAt runs from now (REQ-227); payload and policies are kept");
        utc.Version.Should().NotBe(before.Version);

        now = await api.Store.GetUtcNowAsync(Ct);
        (await api.ChangedAsync("recurring/edit", Body(("name", "runtime-edit"), ("schedule", "30 9 * * *"), ("timeMode", "local"), ("timeZone", "Asia/Kolkata"))))
            .Should().BeTrue();

        var kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var local = await StoredAsync(api, "runtime-edit");
        local.Should().BeEquivalentTo(
            before with { Schedule = "30 9 * * *", TimeMode = TimeMode.Local, TimeZone = "Asia/Kolkata", NextRunAt = NextDaily(now, kolkata, new TimeSpan(9, 30, 0)) },
            o => o.Excluding(j => j.Version));
        var shown = await api.RecurringAsync("runtime-edit");
        (shown.GetProperty("schedule").GetString(), shown.GetProperty("timeMode").GetString(), shown.GetProperty("timeZone").GetString())
            .Should().Be(("30 9 * * *", "local", "Asia/Kolkata"));

        (await api.ChangedAsync("recurring/edit", Body(("name", "runtime-edit"), ("schedule", "30 9 * * *"), ("timeMode", "local"), ("timeZone", "Asia/Kolkata"))))
            .Should().BeFalse("sending the stored schedule again changes nothing");
        (await StoredAsync(api, "runtime-edit")).Should().Be(local, "not even the version moves");
    }

    public static async Task Edit_OfACodeJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInCodeWhenNot_StoringNothingAsync(OperateApi api)
    {
        var overridable = await AddStoredAsync(api, Code("code-overridable", "0 3 * * *", At(2026, 12, 1, 3), allowOverride: true));
        await AddStoredAsync(api, Code("code-fixed", "0 3 * * *", At(2026, 12, 1, 3)));
        await AddStoredAsync(api, Code("config-job", "0 3 * * *", At(2026, 12, 1, 3)) with { Origin = RecurringJobOrigin.Configuration });

        (await api.ChangedAsync("recurring/edit", Body(("name", "code-overridable"), ("schedule", "0 4 * * *"), ("timeMode", "utc")))).Should().BeTrue();

        var edited = await StoredAsync(api, "code-overridable");
        edited.Should().BeEquivalentTo(overridable with { Schedule = "0 4 * * *" }, o => o.Excluding(j => j.Version).Excluding(j => j.NextRunAt),
            "its origin, hash, AllowRuntimeOverride, payload and policies belong to the code and are kept");

        var snapshot = await StoreSnapshot.TakeAsync(api.Store);
        var defined = await api.RefusedAsync(
            "recurring/edit", Body(("name", "code-fixed"), ("schedule", "0 4 * * *"), ("timeMode", "utc")), HttpStatusCode.Conflict);
        defined.Should().Contain("defined in code", "the page shows why (REQ-211)");
        var configured = await api.RefusedAsync(
            "recurring/edit", Body(("name", "config-job"), ("schedule", "0 4 * * *"), ("timeMode", "utc")), HttpStatusCode.Conflict);
        configured.Should().Contain("defined in configuration");
        await snapshot.ShouldBeUnchangedAsync(api.Store, "a rejected edit stores nothing");
    }

    public static async Task Edit_OfAConfigurationJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInConfigurationWhenNot_StoringNothingAsync(OperateApi api)
    {
        var overridable = await AddStoredAsync(api, Configured("config-overridable", allowOverride: true));
        await AddStoredAsync(api, Configured("config-fixed", allowOverride: false));

        (await api.ChangedAsync("recurring/edit", Body(("name", "config-overridable"), ("schedule", "0 4 * * *"), ("timeMode", "utc")))).Should().BeTrue();

        var edited = await StoredAsync(api, "config-overridable");
        edited.Should().BeEquivalentTo(overridable with { Schedule = "0 4 * * *" }, o => o.Excluding(j => j.Version).Excluding(j => j.NextRunAt),
            "its origin, hash, AllowRuntimeOverride, payload and policies belong to its entry and are kept, so the edit lasts until the entry changes");

        var snapshot = await StoreSnapshot.TakeAsync(api.Store);
        var refused = await api.RefusedAsync(
            "recurring/edit", Body(("name", "config-fixed"), ("schedule", "0 4 * * *"), ("timeMode", "utc")), HttpStatusCode.Conflict);
        refused.Should().Contain("defined in configuration and not marked AllowRuntimeOverride", "the page shows why (REQ-211, INV-209)");
        await snapshot.ShouldBeUnchangedAsync(api.Store, "a rejected edit stores nothing");
    }

    public static async Task PauseResumeAndTrigger_OfAConfigurationJobNotMarkedAllowRuntimeOverride_AreAllowedAsync(OperateApi api)
    {
        await AddStoredAsync(api, Configured("config-fixed", allowOverride: false));

        (await api.ChangedAsync("recurring/pause", Body(("name", "config-fixed")))).Should().BeTrue();
        (await StoredAsync(api, "config-fixed")).State.Should().Be(RecurringJobState.Paused);
        (await api.ChangedAsync("recurring/resume", Body(("name", "config-fixed")))).Should().BeTrue();
        (await StoredAsync(api, "config-fixed")).State.Should().Be(RecurringJobState.Active);
        (await api.ActAsync("recurring/trigger", Body(("name", "config-fixed")))).GetProperty("occurrence").ValueKind.Should().Be(JsonValueKind.Object);

        (await api.Store.AllOccurrencesAsync("config-fixed", Ct)).Should().ContainSingle("trigger now is allowed (REQ-211's notes)");
        (await StoredAsync(api, "config-fixed")).Origin.Should().Be(RecurringJobOrigin.Configuration);
    }

    public static async Task TheList_ShowsAConfigurationJobAsEditable_OnlyWhenMarkedAllowRuntimeOverrideAndNotOrphanedAsync(OperateApi api)
    {
        await AddStoredAsync(api, Configured("config-overridable", allowOverride: true));
        await AddStoredAsync(api, Configured("config-fixed", allowOverride: false));
        await AddStoredAsync(api, Configured("config-orphaned", allowOverride: true) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });

        var listed = await api.RecurringListAsync();

        listed.Select(j => j.Job.GetProperty("origin").GetString()).Should().AllBe("configuration");
        Editable(listed, "config-overridable").Should().BeTrue("a configuration job marked AllowRuntimeOverride can be edited, as a code job can");
        Editable(listed, "config-fixed").Should().BeFalse();
        Editable(listed, "config-orphaned").Should().BeFalse("an orphaned job cannot");
    }

    /// <summary>A configuration-defined job of the welcome job, Active, as a node with its entry stores it.</summary>
    public static RecurringJobRecord Configured(string name, bool allowOverride) =>
        Code(name, "0 3 * * *", At(2026, 12, 1, 3), allowOverride) with { Origin = RecurringJobOrigin.Configuration, DefinitionHash = "configuration:entry-1" };

    /// <summary>A schedule, time mode and zone an edit cannot use, and what the answer must say is wrong.</summary>
    public static readonly (string Schedule, string TimeMode, string? TimeZone, string Problem)[] InvalidSchedules =
    [
        ("0 3 * *", "utc", null, "4 fields"),
        ("every hour", "utc", null, "every hour"),
        ("0 3 * * *", "local", null, "IANA time zone"),
        ("0 3 * * *", "local", "Mars/Olympus_Mons", "Mars/Olympus_Mons"),
    ];

    public static async Task Edit_WithAnInvalidScheduleOrZone_Is400SayingWhatIsWrong_AndStoresNothingAsync(OperateApi api)
    {
        await api.Manager.AddAsync("runtime-edit", "0 * * * *", new SendWelcomeEmail("keep@example.com"), ct: Ct);
        var snapshot = await StoreSnapshot.TakeAsync(api.Store);

        foreach (var (schedule, mode, zone, problem) in InvalidSchedules)
        {
            var detail = await api.RefusedAsync(
                "recurring/edit", Body(("name", "runtime-edit"), ("schedule", schedule), ("timeMode", mode), ("timeZone", zone)), HttpStatusCode.BadRequest);

            detail.Should().Contain(problem, "the error says what is wrong with {0} {1} {2} (REQ-209)", schedule, mode, zone);
        }

        await snapshot.ShouldBeUnchangedAsync(api.Store, "a refused edit stores nothing");
    }

    public static async Task EachRecurringAction_ForANameNotStored_Is404WithoutQuotingIt_AndChangesNothingAsync(OperateApi api)
    {
        await api.Manager.AddAsync("runtime-other", "0 * * * *", new SendWelcomeEmail("other@example.com"), ct: Ct);
        var snapshot = await StoreSnapshot.TakeAsync(api.Store);
        var name = ("name", "never-stored-job");

        foreach (var (action, body) in new[]
        {
            ("recurring/trigger", Body(name)),
            ("recurring/pause", Body(name)),
            ("recurring/resume", Body(name)),
            ("recurring/edit", Body(name, ("schedule", "0 4 * * *"), ("timeMode", "utc"))),
        })
        {
            var detail = await api.RefusedAsync(action, body, HttpStatusCode.NotFound);

            detail.Should().Be(UnknownRecurringJob, action);
        }

        await snapshot.ShouldBeUnchangedAsync(api.Store, "nothing is added for a name that is not stored");
    }

    // ---- Dead letters ----

    public static async Task TheDeadLettersList_ListsExactlyTheDeadLetteredJobsAsync(OperateApi api)
    {
        var deadLettered = new List<string>();
        foreach (var state in Enum.GetValues<JobState>())
        {
            var id = await api.Jobs.CreateAsync(state);
            if (state == JobState.DeadLettered)
            {
                deadLettered.Add(id.Value);
                deadLettered.Add((await DeadLetterAsync(api, "report", "mail")).Value);
            }
        }

        var listed = await api.ReadAsync("jobs?state=deadLettered&limit=100");

        listed.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("id").GetString()).Should().BeEquivalentTo(deadLettered);
        listed.GetProperty("jobs").EnumerateArray().Should().OnlyContain(j => j.GetProperty("state").GetString() == "deadLettered");
    }

    /// <summary>A bulk requeue's criteria, by what they select from the dead letters <c>a</c> to <c>d</c> of the check.</summary>
    public static readonly string[] Selectors = ["name", "queue", "tag", "from", "before", "range", "name and queue"];

    public static async Task BulkRequeue_RequeuesExactlyTheMatchingDeadLetters_AtAttemptZeroWithTheRequestCleared_AndCountsThemAsync(
        OperateApi api, string selector)
    {
        var a = await DeadLetterAsync(api, "report", "mail");
        var b = await DeadLetterAsync(api, "report", "default");
        await api.TickAsync();
        var c = await DeadLetterAsync(api, "invoice", "mail");
        var d = await DeadLetterAsync(api, "invoice", "default");
        await api.Store.AddAsync(a, IJobIndex.TagIndex, _tag, Ct);
        await api.Store.AddAsync(c, IJobIndex.TagIndex, _tag, Ct);

        // Jobs in other states that every criterion matches but their state.
        var others = new List<JobId>();
        foreach (var state in new[] { JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.Cancelled })
        {
            var id = await api.Jobs.CreateAsync(state, name: "report", queue: "mail");
            await api.Store.AddAsync(id, IJobIndex.TagIndex, _tag, Ct);
            others.Add(id);
        }

        var cAt = await DeadLetteredAtAsync(api, c);
        var dAt = await DeadLetteredAtAsync(api, d);
        (await DeadLetteredAtAsync(api, b)).Should().BeBefore(cAt, "the setup dead-letters a and b before c and d");
        var (body, matching) = selector switch
        {
            "name" => (Body(("name", "report")), new[] { a, b }),
            "queue" => (Body(("queue", "mail")), [a, c]),
            "tag" => (Body(("tag", _tag)), [a, c]),
            "from" => (Body(("deadLetteredFrom", Iso(cAt))), [c, d]),
            "before" => (Body(("deadLetteredBefore", Iso(cAt))), [a, b]),
            "range" => (Body(("deadLetteredFrom", Iso(cAt)), ("deadLetteredBefore", Iso(dAt + TimeSpan.FromMicroseconds(1)))), [c, d]),
            "name and queue" => (Body(("name", "invoice"), ("queue", "mail")), [c]),
            _ => throw new ArgumentOutOfRangeException(nameof(selector), selector, null),
        };
        var unmatched = new[] { a, b, c, d }.Except(matching).Concat(others).ToList();
        var untouched = new List<JobInfo?>();
        foreach (var id in unmatched)
        {
            untouched.Add(await api.Store.GetJobAsync(id, Ct));
        }

        var result = await api.ActAsync("dead-letters/requeue", body);

        result.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["requeued", "skippedStateChanged", "skippedKeyHeld", "more", "next"]);
        Counts(result).Should().Be((matching.Length, 0, 0, false), selector);
        foreach (var id in matching)
        {
            var job = (await api.Store.GetJobAsync(id, Ct))!;
            (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false), "{0} matches {1}", id, selector);
        }

        for (var i = 0; i < unmatched.Count; i++)
        {
            (await api.Store.GetJobAsync(unmatched[i], Ct)).Should().BeEquivalentTo(untouched[i], "{0} does not match {1}", unmatched[i], selector);
        }

        Counts(await api.ActAsync("dead-letters/requeue", body)).Should().Be((0, 0, 0, false), "a second run finds no dead letter left to requeue");
    }

    public static async Task BulkRequeue_SkipsADeadLetterWhoseUniqueKeyAnotherActiveJobHolds_NeverEnqueuingItAsync(OperateApi api)
    {
        var held = await DeadLetterAsync(api, "report", "default", uniqueKey: "order-42");
        var free = await DeadLetterAsync(api, "report", "default");
        var holder = (await api.Store.CreateJobAsync(new NewJob("report", "{}", "default", uniqueKey: "order-42"), _node, Ct)).JobId;

        var result = await api.ActAsync("dead-letters/requeue", Body(("name", "report")));

        Counts(result).Should().Be((1, 0, 1, false));
        (await api.Store.GetJobAsync(held, Ct))!.State.Should().Be(JobState.DeadLettered, "its key is held, so it is never enqueued (INV-100, INV-129)");
        (await api.Store.GetJobAsync(free, Ct))!.State.Should().Be(JobState.Enqueued);
        (await api.Store.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Enqueued, "the holder is untouched");
    }

    public static async Task BulkRequeue_WithNoCriterion_Is400_AndChangesNothingAsync(OperateApi api)
    {
        await DeadLetterAsync(api, "report", "default");
        var snapshot = await StoreSnapshot.TakeAsync(api.Store);

        foreach (var body in new[] { "{}", Body(("name", null), ("queue", null), ("tag", null), ("deadLetteredFrom", null), ("deadLetteredBefore", null)) })
        {
            (await api.RefusedAsync("dead-letters/requeue", body, HttpStatusCode.BadRequest)).Should().Contain("at least one", body);
        }

        await snapshot.ShouldBeUnchangedAsync(api.Store, "a bulk requeue with no criterion requeues nothing");
    }

    // ---- Queues ----

    public static async Task EachQueue_ShowsItsEnqueuedJobsAsItsDepth_AndAPausedQueueWithNoJobsIsListedAsync(OperateApi api)
    {
        for (var n = 0; n < 3; n++)
        {
            await api.Jobs.CreateAsync(JobState.Enqueued, queue: "alpha");
        }

        foreach (var state in new[] { JobState.Scheduled, JobState.Failed, JobState.Processing, JobState.Succeeded, JobState.DeadLettered })
        {
            await api.Jobs.CreateAsync(state, queue: "alpha");
        }

        await api.Jobs.CreateAsync(JobState.Enqueued, queue: "beta");
        await api.Jobs.CreateAsync(JobState.Scheduled, queue: "gamma");
        (await api.Store.SetQueueConcurrencyLimitAsync("beta", 2, Ct)).Should().BeTrue();
        (await api.ChangedAsync("queues/pause", Body(("queue", "delta")))).Should().BeTrue();

        var list = await api.ReadAsync("queues");
        var queues = await api.QueuesAsync();

        list.GetProperty("maintenanceOn").GetBoolean().Should().BeFalse();
        queues.Select(q => q.Name).Should().Equal(["alpha", "beta", "delta"], "every queue with an enqueued job or a setting, by name");
        queues.Select(q => (q.Queue.GetProperty("depth").GetInt64(), q.Queue.GetProperty("paused").GetBoolean(), Number(q.Queue.GetProperty("concurrencyLimit"))))
            .Should().Equal([(3L, false, null), (1L, false, 2), (0L, true, null)], "a queue whose only waiting jobs are n Enqueued jobs shows n");
        var depths = await api.Store.GetQueueDepthsAsync(Ct);
        queues.Where(q => depths.ContainsKey(q.Name)).Should().OnlyContain(q => q.Queue.GetProperty("depth").GetInt64() == depths[q.Name], "the queue-depth gauge's number");

        // Read from the store on every request, so a page that reads again sees the change at once (REQ-315).
        var claimed = (await api.Store.ClaimJobByIdAsync((await api.Jobs.CreateAsync(JobState.Enqueued, queue: "beta")), "checks-node", _lease, Ct)).Claimed;
        claimed.Should().NotBeNull();
        await api.Jobs.CreateAsync(JobState.Enqueued, queue: "alpha");
        (await api.QueuesAsync()).Select(q => q.Queue.GetProperty("depth").GetInt64()).Should().Equal([4L, 1L, 0L], "one more enqueued, one claimed");
    }

    public static async Task QueuePause_StopsItsClaimsWhileAWorkerRuns_AndResume_LetsThemBeClaimedAgainAsync(OperateApi api)
    {
        (await api.ChangedAsync("queues/pause", Body(("queue", "work")))).Should().BeTrue();
        (await api.ChangedAsync("queues/pause", Body(("queue", "work")))).Should().BeFalse("it is already paused");
        (await api.QueuesAsync()).Single(q => q.Name == "work").Queue.GetProperty("paused").GetBoolean().Should().BeTrue("the page shows it paused");
        var held = await api.Jobs.CreateAsync(name: nameof(PlainJob), queue: "work");
        var control = await api.Jobs.CreateAsync(name: nameof(PlainJob), queue: "other");

        var worker = await api.StartWorkerAsync(claims: true, queues: ["work", "other"]);
        await UntilAsync(async () => (await api.Store.GetJobAsync(control, Ct))!.State == JobState.Succeeded, "the worker runs the job of the active queue", worker);
        var claims = worker.Store.ClaimCalls;
        await UntilAsync(() => Task.FromResult(worker.Store.ClaimCalls >= claims + 3), "the worker claims three more times", worker);

        (await api.Store.GetJobAsync(held, Ct))!.State.Should().Be(JobState.Enqueued, "no job is claimed from a paused queue (INV-113)");

        (await api.ChangedAsync("queues/resume", Body(("queue", "work")))).Should().BeTrue();
        (await api.ChangedAsync("queues/resume", Body(("queue", "work")))).Should().BeFalse("it is already active");
        // The running worker may claim and finish the held job before this read, and a queue with no
        // jobs and no setting is not listed, so "work" may be absent; the wait below proves the resume.
        (await api.QueuesAsync()).Where(q => q.Name == "work")
            .Should().AllSatisfy(q => q.Queue.GetProperty("paused").GetBoolean().Should().BeFalse("the page shows it active"));
        await UntilAsync(async () => (await api.Store.GetJobAsync(held, Ct))!.State == JobState.Succeeded, "the resumed queue's job is claimed and run", worker);
    }

    // ---- Permission ----

    public static async Task EveryAction_ForAViewer_AndOnAReadOnlyDashboard_Is403_AndChangesNothingAsync(OperateApi api)
    {
        var bodies = await SeedEveryActionAsync(api);
        var snapshot = await StoreSnapshot.TakeAsync(api.Store, (IJobIndex.TagIndex, _tag));

        foreach (var (action, body) in bodies)
        {
            await api.RefusedAsync(action, body, HttpStatusCode.Forbidden, OperateApi.Viewer);
            await snapshot.ShouldBeUnchangedAsync(api.Store, $"a viewer's {action} changes nothing (INV-301)", (IJobIndex.TagIndex, _tag));
            (await api.RefusedAsync(action, body, HttpStatusCode.Forbidden, OperateApi.Operator, OperateApi.ReadOnlyPath)).Should().Contain("read-only");
            await snapshot.ShouldBeUnchangedAsync(api.Store, $"a read-only dashboard's {action} changes nothing (INV-302)", (IJobIndex.TagIndex, _tag));
        }

        // The same bodies are served for the operator, so the refusals above are the permission's, not the bodies'.
        foreach (var (action, body) in bodies)
        {
            (await api.PostAsync(action, body)).Status.Should().Be(HttpStatusCode.OK, action);
        }
    }

    /// <summary>
    /// Stores what every action acts on, a recurring job, a dead letter and a queue, and gives each action a body it
    /// performs with for an operator.
    /// </summary>
    public static async Task<IReadOnlyList<(string Action, string Body)>> SeedEveryActionAsync(OperateApi api)
    {
        await api.Manager.AddAsync("guarded", "0 * * * *", new SendWelcomeEmail("guarded@example.com"), ct: Ct);
        var letter = await DeadLetterAsync(api, "report", "default");
        await api.Store.AddAsync(letter, IJobIndex.TagIndex, _tag, Ct);
        await api.Jobs.CreateAsync(queue: "guarded-queue");
        return
        [
            ("recurring/trigger", Body(("name", "guarded"))),
            ("recurring/pause", Body(("name", "guarded"))),
            ("recurring/resume", Body(("name", "guarded"))),
            ("recurring/edit", Body(("name", "guarded"), ("schedule", "0 4 * * *"), ("timeMode", "utc"))),
            ("dead-letters/requeue", Body(("tag", _tag))),
            ("queues/pause", Body(("queue", "guarded-queue"))),
            ("queues/resume", Body(("queue", "guarded-queue"))),
        ];
    }

    // ---- Helpers ----

    /// <summary>A JSON object of the properties, a null value written as null.</summary>
    public static string Body(params (string Name, string? Value)[] properties) =>
        JsonSerializer.Serialize(properties.ToDictionary(p => p.Name, p => p.Value));

    /// <summary>A job dead-lettered at its only attempt, with a cancellation request recorded during that run.</summary>
    public static Task<JobId> DeadLetterAsync(OperateApi api, string name, string queue, string? uniqueKey = null) =>
        DeadLetterAsync(api.Store, name, queue, uniqueKey);

    /// <inheritdoc cref="DeadLetterAsync(OperateApi, string, string, string?)"/>
    public static async Task<JobId> DeadLetterAsync(IJobStore store, string name, string queue, string? uniqueKey = null, string payload = "{}")
    {
        var id = (await store.CreateJobAsync(new NewJob(name, payload, queue, maxAttempts: 1, uniqueKey: uniqueKey), _node, Ct)).JobId;
        var claimed = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
        claimed.Should().NotBeNull("the job is enqueued");
        (await store.CancelJobAsync(id, _node, Ct))!.Job.CancellationRequested.Should().BeTrue();
        (await store.EndRunAsync(id, claimed.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.DeadLettered, 1, true));
        return id;
    }

    /// <summary>When the job was dead-lettered, by the store's clock.</summary>
    public static async Task<DateTimeOffset> DeadLetteredAtAsync(OperateApi api, JobId id) =>
        (await api.Store.GetJobHistoryAsync(id, Ct))!.Last(t => t.To == JobState.DeadLettered).At;

    public static async Task<RecurringJobRecord> StoredAsync(OperateApi api, string name) =>
        (await api.Store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == name);

    /// <summary>Stores the job directly, as a node whose code or configuration declares it would.</summary>
    public static async Task<RecurringJobRecord> AddStoredAsync(OperateApi api, RecurringJobRecord job)
    {
        (await api.Store.AddRecurringJobAsync(job, Ct)).Should().BeTrue("the store has no {0} yet", job.Name);
        return await StoredAsync(api, job.Name);
    }

    /// <summary>A code-defined job of the welcome job, Active, next due at <paramref name="nextRunAt"/>.</summary>
    public static RecurringJobRecord Code(string name, string schedule, DateTimeOffset? nextRunAt, bool allowOverride = false) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Code,
        JobName = WelcomeJob,
        Schedule = schedule,
        Payload = "{\"Email\":\"code@example.com\"}",
        DefinitionHash = "code-hash-1",
        AllowRuntimeOverride = allowOverride,
        OverlapPolicy = OverlapPolicy.Queue,
        MaxQueuedOccurrences = 2,
        NextRunAt = nextRunAt,
    };

    public static RecurringJobRecord Runtime(string name, string schedule, DateTimeOffset nextRunAt) =>
        Code(name, schedule, nextRunAt) with { Origin = RecurringJobOrigin.Runtime, DefinitionHash = null };

    /// <summary>Makes the job due by the store's clock, as if its next run had passed unseen.</summary>
    public static async Task MakeDueAsync(OperateApi api, string name)
    {
        var read = await StoredAsync(api, name);
        var now = await api.Store.GetUtcNowAsync(Ct);
        (await api.Store.ReplaceRecurringAsync(read, read with { NextRunAt = now - TimeSpan.FromSeconds(1) }, Ct)).Should().BeTrue("nothing else writes {0}", name);
    }

    /// <summary>Moves the worker's clock on a poll at a time until <paramref name="condition"/> holds.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, string what, JobNode worker)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            worker.Clock.Advance(worker.PollInterval);
            await Task.Delay(5, Ct);
        }
    }

    public static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    /// <summary>The first <paramref name="timeOfDay"/> in the zone after <paramref name="now"/>, in a zone with no change near it.</summary>
    public static DateTimeOffset NextDaily(DateTimeOffset now, TimeZoneInfo zone, TimeSpan timeOfDay)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var candidate = new DateTimeOffset(local.Date + timeOfDay, local.Offset);
        return (candidate > now ? candidate : candidate.AddDays(1)).ToUniversalTime();
    }

    /// <summary>A time as the API takes it: ISO 8601 with its offset.</summary>
    public static string Iso(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    private static (int, int, int, bool) Counts(JsonElement result) => (
        result.GetProperty("requeued").GetInt32(),
        result.GetProperty("skippedStateChanged").GetInt32(),
        result.GetProperty("skippedKeyHeld").GetInt32(),
        result.GetProperty("more").GetBoolean());

    private static NewOccurrence Occurrence(string name) =>
        new(name, new NewJob(WelcomeJob, "{\"Email\":\"o@example.com\"}", "default", maxAttempts: 1), OverlapPolicy.Skip);

    private static bool Editable(List<(string Name, JsonElement Job)> listed, string name) =>
        listed.Single(j => j.Name == name).Job.GetProperty("editable").GetBoolean();

    private static List<DateTimeOffset> NextRuns(JsonElement job) =>
        [.. job.GetProperty("nextRuns").EnumerateArray().Select(r => DateTimeOffset.Parse(r.GetString()!, CultureInfo.InvariantCulture))];

    private static List<string> Shown(List<DateTimeOffset> runs) =>
        [.. runs.Select(r => r.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture))];

    private static DateTimeOffset? Time(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture);

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetString();

    private static int? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetInt32();

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
