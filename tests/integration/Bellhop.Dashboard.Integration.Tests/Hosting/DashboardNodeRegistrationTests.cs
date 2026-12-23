using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Launches;
using Bellhop.Dashboard.Security;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Hosting;

/// <summary>
/// A dashboard node in each of its four registrations (the dashboard only, with the client, with the worker, with both)
/// over one in-memory store, shared with a separate worker host: launching in every mode stores the same jobs and
/// recurring job, which the worker host runs, and every other operate action is performed through the store, while
/// permission and ReadOnly() still apply. A node with the worker claims from a queue no job is in, so the separate
/// worker host is the one that runs what is launched.
/// </summary>
public sealed class DashboardNodeRegistrationTests
{
    private const string _dashboardOnly = "the dashboard only";
    private const string _withClient = "with the client";
    private const string _withWorker = "with the worker";
    private const string _withBoth = "with the client and the worker";
    private const string _recurringName = "daily-report";
    private const string _keyBody = """{"name":"ops-bot","scope":"operate"}""";

    private static readonly Principal _operator = OperateApi.Operator;

    /// <summary>When the scheduled launch is due: an hour after the node's start, 09:00 UTC.</summary>
    private static readonly DateTimeOffset _due = new(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);

    /// <summary>When the recurring launch, daily at noon UTC, next runs.</summary>
    private static readonly DateTimeOffset _noon = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Registrations => [_dashboardOnly, _withClient, _withWorker, _withBoth];

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "INV-309")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-208")]
    public async Task OnEachRegistrationOfTheDashboardNode_EveryModeIsStoredAlike_AndAWorkerHostOnTheStoreRunsWhatWasLaunched(string registration)
    {
        await using var app = await StartAsync(registration);
        ShouldBeRegistered(app, registration);
        (await ReadAsync(app, "/api/launch")).GetProperty("jobTypes").EnumerateArray().Select(t => t.GetProperty("name").GetString())
            .Should().Contain(SendReport.Name, "the page offers the job type");

        var now = await LaunchAsync(app, Body(LaunchRequest.Now, Report("now@example.com", "Run now", 1)));
        var scheduled = await LaunchAsync(app, Body(LaunchRequest.Schedule, Report("later@example.com", "Scheduled", 2)));
        var recurring = await LaunchAsync(app, Body(LaunchRequest.Recurring, Report("daily@example.com", "Every day", 3)));

        var runNow = new JobId(now.GetProperty("jobId").GetString()!);
        var later = new JobId(scheduled.GetProperty("jobId").GetString()!);
        recurring.GetProperty("recurringJobName").GetString().Should().Be(_recurringName);
        var enqueued = (await app.Memory.GetJobAsync(runNow, Ct))!;
        (enqueued.Name, enqueued.State, enqueued.Parameters[JobParameters.LaunchedByKey]).Should().Be((SendReport.Name, JobState.Enqueued, "\"olga\""));
        var waiting = (await app.Memory.GetJobAsync(later, Ct))!;
        (waiting.State, waiting.ScheduledAt, waiting.Parameters[JobParameters.LaunchedByKey]).Should().Be((JobState.Scheduled, _due, "\"olga\""));
        var added = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (added.Name, added.Origin, added.State, added.JobName, added.NextRunAt)
            .Should().Be((_recurringName, RecurringJobOrigin.Runtime, RecurringJobState.Active, SendReport.Name, (DateTimeOffset?)_noon));
        (await ReadAsync(app, "/api/launches")).GetProperty("launches").EnumerateArray()
            .Select(l => (l.GetProperty("kind").GetString(), l.GetProperty("launchedBy").GetString()))
            .Should().Equal(("recurring", "olga"), ("schedule", "olga"), ("now", "olga"));

        // Started only now, so the launches above were seen as stored before anything ran them.
        var runs = new LaunchRuns();
        await using var worker = await JobNode.StartAsync(
            app.Memory,
            worker: true,
            configure: b =>
            {
                b.Services.AddSingleton(runs);
                b.AddJob<SendReport, SendReportHandler>();
            },
            clock: OverviewApp.Start);

        await SucceededAsync(app, worker, runNow);
        app.Clock.Advance(_due - app.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        await worker.RunPromotionAsync();
        await SucceededAsync(app, worker, later);
        app.Clock.Advance(_noon - app.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        await worker.RunTriggersAsync();
        var occurrence = (await app.Memory.AllOccurrencesAsync(_recurringName, Ct)).Should().ContainSingle().Subject.JobId!;
        await SucceededAsync(app, worker, occurrence);

        runs.Runs.Should().Equal(
            [
                new LaunchRun(runNow, new SendReport("now@example.com", "Run now", 1), "olga"),
                new LaunchRun(later, new SendReport("later@example.com", "Scheduled", 2), "olga"),
                new LaunchRun(occurrence, new SendReport("daily@example.com", "Every day", 3), null),
            ],
            "the worker host runs each launched job with the payload entered; an occurrence carries no launcher");
        app.App.App.Services.GetRequiredService<LaunchRuns>().Runs.Should().BeEmpty("the dashboard node runs nothing itself");
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "INV-309")]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-230")]
    public async Task OnEachRegistrationOfTheDashboardNode_ThePreviewMakeRecurringTheEditAndTheHistory_WorkThroughTheStore_AndShowWhatAWorkerHostRan(
        string registration)
    {
        await using var app = await StartAsync(registration);
        ShouldBeRegistered(app, registration);

        var launchPreview = Runs(await ReadAsync(app, "/api/recurring/preview?schedule=0%2012%20*%20*%20*&timeMode=utc"));
        await LaunchAsync(app, Body(LaunchRequest.Recurring, Report("daily@example.com", "Every day", 3)));
        var launched = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        var editPreview = Runs(await ReadAsync(
            app, $"/api/recurring/preview?schedule=30%2014%20*%20*%20*&timeMode=local&timeZone=Europe%2FBerlin&name={_recurringName}"));
        var (edited, answer) = await PostAsync(
            app, TestApp.Path + "/api/recurring/edit", $$"""{"name":"{{_recurringName}}","schedule":"30 14 * * *","timeMode":"local","timeZone":"Europe/Berlin"}""", _operator);

        launchPreview.Should().Equal(Enumerable.Range(0, 5).Select(d => _noon.AddDays(d)), "Make recurring's schedule runs daily at noon UTC from today");
        launched.NextRunAt.Should().Be(launchPreview[0], "Make recurring stored the first previewed run");
        editPreview.Select(r => r.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)).Should().Equal(
            "2026-11-10T14:30:00+01:00", "2026-11-11T14:30:00+01:00", "2026-11-12T14:30:00+01:00", "2026-11-13T14:30:00+01:00", "2026-11-14T14:30:00+01:00");
        edited.Should().Be(HttpStatusCode.OK, answer);
        JsonDocument.Parse(answer).RootElement.GetProperty("changed").GetBoolean().Should().BeTrue();
        var stored = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (stored.Schedule, stored.TimeZone, stored.NextRunAt).Should().Be(("30 14 * * *", "Europe/Berlin", (DateTimeOffset?)editPreview[0]), "the edit stored the first previewed run");

        var runs = new LaunchRuns();
        await using var worker = await JobNode.StartAsync(
            app.Memory,
            worker: true,
            configure: b =>
            {
                b.Services.AddSingleton(runs);
                b.AddJob<SendReport, SendReportHandler>();
            },
            clock: OverviewApp.Start);
        var ran = new List<JobId>();
        foreach (var due in editPreview.Take(2))
        {
            app.Clock.Advance(due - app.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            await worker.RunTriggersAsync();
            var occurrence = (await app.Memory.AllOccurrencesAsync(_recurringName, Ct)).Should().ContainSingle(o => o.ScheduledFor == due).Subject;
            await SucceededAsync(app, worker, occurrence.JobId!);
            ran.Add(occurrence.JobId!);
        }

        var history = (await ReadAsync(app, "/api/recurring/history?name=" + _recurringName)).GetProperty("occurrences").EnumerateArray().ToList();

        runs.Runs.Select(r => r.Id).Should().Equal(ran, "the worker host ran each occurrence's job");
        history.Select(o => o.GetProperty("jobId").GetString()).Should().Equal(ran.Select(j => j.Value).Reverse(), "the history lists them newest first");
        history.Select(o => o.GetProperty("scheduledFor").GetDateTimeOffset()).Should().Equal(editPreview.Take(2).Reverse(), "they ran at the previewed instants");
        foreach (var occurrence in history)
        {
            var id = new JobId(occurrence.GetProperty("jobId").GetString()!);
            var transitions = (await app.Memory.GetJobHistoryAsync(id, Ct))!;
            var started = transitions.Last(t => t.To == JobState.Processing).At;
            var ended = transitions.Last(t => t.From == JobState.Processing).At;
            (occurrence.GetProperty("outcome").GetString(), occurrence.GetProperty("jobState").GetString()).Should().Be(("succeeded", "succeeded"));
            occurrence.GetProperty("durationSeconds").GetDouble().Should().Be((ended - started).TotalSeconds, "the run time the store recorded for {0}", id);
        }

        app.App.App.Services.GetRequiredService<LaunchRuns>().Runs.Should().BeEmpty("the dashboard node runs nothing itself");
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "INV-309")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task OnEachRegistrationOfTheDashboardNode_EveryOtherOperateAction_IsPerformedThroughTheStore_AndOnlyWithOperateOnADashboardThatIsNotReadOnly(
        string registration)
    {
        await using var app = await StartAsync(registration);
        await using var readOnly = await StartAsync(registration, shared: app, readOnly: true);
        ShouldBeRegistered(app, registration);
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var before = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var (path, body) in bodies.Append(new(TestApp.Path + DashboardAccessTests.KeyCreate, _keyBody)))
        {
            (await PostAsync(app, path, body, OperateApi.Viewer)).Status.Should().Be(HttpStatusCode.Forbidden, "a viewer may not {0}", path);
            (await PostAsync(readOnly, path, body, _operator)).Status.Should().Be(HttpStatusCode.Forbidden, "a read-only dashboard refuses {0}", path);
        }

        await before.ShouldBeUnchangedAsync(app.Memory, "a refused action changes nothing");
        ResetRecordingStore.Of(app.App).AcknowledgeCalls.Should().Be(0);

        foreach (var (path, body) in bodies)
        {
            var (status, answer) = await PostAsync(app, path, body, _operator);

            status.Should().Be(DashboardAccessTests.Performed(path), "{0} answered {1}", path, answer);
        }

        var (created, key) = await PostAsync(app, TestApp.Path + DashboardAccessTests.KeyCreate, _keyBody, _operator);
        created.Should().Be(HttpStatusCode.OK, key);

        var sample = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle(j => j.Name == "sample-recurring").Subject;
        (sample.Schedule, sample.State).Should().Be(("0 4 * * *", RecurringJobState.Active), "it was paused, resumed and edited");
        (await app.Memory.AllOccurrencesAsync("sample-recurring", Ct)).Should().ContainSingle("it was triggered");
        var letter = (await app.Memory.QueryJobsAsync(new JobQuery(names: ["sample-letter"]), new JobIndexPage(10), Ct)).Should().ContainSingle().Subject;
        letter.State.Should().Be(JobState.Enqueued, "the dead letter was requeued");
        (await app.Memory.GetProcessingControlsAsync(Ct)).Queues.Should().NotContain(q => q.Name == "sample-queue" && q.IsPaused, "the queue was paused and resumed");
        (await app.Memory.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().ContainSingle(d => d.Rule == "sample-rule" && d.IsTest, "a test delivery was requested");
        (await ResetRecordingStore.Of(app.App).ReadResetAsync(Ct))!.Acknowledged.Should().BeTrue("the reset was acknowledged");
        var keys = (await app.Memory.AllApiKeysAsync(Ct)).ToDictionary(k => k.Name, k => k.State);
        keys.Should().BeEquivalentTo(new Dictionary<string, ApiKeyState> { ["sample-key"] = ApiKeyState.Revoked, ["ops-bot"] = ApiKeyState.Active });
        var launchers = new List<string>();
        foreach (var job in await app.Memory.QueryJobsAsync(new JobQuery(state: JobState.Enqueued), new JobIndexPage(10), Ct))
        {
            if ((await app.Memory.GetJobAsync(job.Id, Ct))!.Parameters.TryGetValue(JobParameters.LaunchedByKey, out var by))
            {
                launchers.Add(by);
            }
        }

        launchers.Should().Equal(["\"olga\""], "the sample launch was made, and only it carries a launcher");
        using (var access = new HttpRequestMessage(HttpMethod.Get, TestApp.Path + "/api/access"))
        {
            access.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, JsonDocument.Parse(key).RootElement.GetProperty("key").GetString());
            using var response = await app.App.Client.SendAsync(access, Ct);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("\"principal\":\"apikey:ops-bot\"", "the key created authenticates at once");
        }
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "INV-309")]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task OnEachRegistrationOfTheDashboardNode_TheBulkActionsByTag_AndTheLimitChanges_AreOfferedAndPerformed_OnlyWithOperateOnADashboardThatIsNotReadOnly(
        string registration)
    {
        await using var app = await StartAsync(registration);
        await using var readOnly = await StartAsync(registration, shared: app, readOnly: true);
        ShouldBeRegistered(app, registration);
        var letter = await TaggedJobs.InStateAsync(app.Memory, JobState.DeadLettered, ["requeue-me"]);
        var waiting = await TaggedJobs.InStateAsync(app.Memory, JobState.Enqueued, ["cancel-me"]);
        var done = await TaggedJobs.InStateAsync(app.Memory, JobState.Succeeded, ["delete-me"]);
        var running = await TaggedJobs.InStateAsync(app.Memory, JobState.Processing, ["requeue-me", "cancel-me", "delete-me"]);
        var actions = new (string Path, string Body, string Answer)[]
        {
            ("/api/tags/requeue", """{"tag":"requeue-me"}""", """{"changed":1,"skipped":1,"skippedKeyHeld":0,"more":false,"next":null}"""),
            ("/api/tags/cancel", """{"tag":"cancel-me"}""", """{"changed":2,"skipped":0,"skippedKeyHeld":0,"more":false,"next":null}"""),
            ("/api/tags/delete", """{"tag":"delete-me"}""", """{"changed":1,"skipped":1,"skippedKeyHeld":0,"more":false,"next":null}"""),
            ("/api/throttles/max", """{"key":"tenant:7","max":3}""", """{"changed":true}"""),
            ("/api/throttles/rate", """{"key":"mail","limit":100,"window":"00:01:00","kind":"sliding"}""", """{"changed":true}"""),
        };
        var tagged = new[] { ("tag", "requeue-me"), ("tag", "cancel-me"), ("tag", "delete-me") };
        var before = await StoreSnapshot.TakeAsync(app.Memory, tagged);
        (await ReadAsync(app, "/api/tags")).GetProperty("tags").GetArrayLength().Should().Be(3, "the tags page is offered");
        (await ReadAsync(app, "/api/throttles")).GetProperty("keys").GetArrayLength().Should().Be(0, "the throttles page is offered");

        foreach (var (path, body, _) in actions)
        {
            (await PostAsync(app, TestApp.Path + path, body, OperateApi.Viewer)).Status.Should().Be(HttpStatusCode.Forbidden, "a viewer may not {0}", path);
            (await PostAsync(readOnly, TestApp.Path + path, body, _operator)).Status.Should().Be(HttpStatusCode.Forbidden, "a read-only dashboard refuses {0}", path);
        }

        await before.ShouldBeUnchangedAsync(app.Memory, "a refused action changes nothing", tagged);

        foreach (var (path, body, expected) in actions)
        {
            var (status, answer) = await PostAsync(app, TestApp.Path + path, body, _operator);

            (status, answer).Should().Be((HttpStatusCode.OK, expected), path);
        }

        (await app.Memory.GetJobAsync(letter, Ct))!.State.Should().Be(JobState.Enqueued, "the dead letter was requeued");
        (await app.Memory.GetJobAsync(waiting, Ct))!.State.Should().Be(JobState.Cancelled);
        (await app.Memory.GetJobAsync(done, Ct)).Should().BeNull("the succeeded job was deleted");
        var held = (await app.Memory.GetJobAsync(running, Ct))!;
        (held.State, held.CancellationRequested).Should().Be((JobState.Processing, true), "the running job had its cancellation recorded, and was neither requeued nor deleted");
        (await app.Memory.GetThrottlesAsync(Ct)).OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (t.Key, t.ConcurrencyKeyMax, t.RateLimit)).Should().Equal(
            ("mail", null, new RateLimit(100, TimeSpan.FromMinutes(1), RateLimitWindow.Sliding)),
            ("tenant:7", 3, null));
        app.App.Logged("DashboardActionPerformed").Should().HaveCount(actions.Length);
    }

    // ---- Helpers ----

    /// <summary>
    /// A dashboard node of <paramref name="registration"/> behind the view and operate policies, accepting API keys, and
    /// read-only when asked, with the report and welcome jobs registered and a store that records resets; on the clock
    /// and store of <paramref name="shared"/> when given.
    /// </summary>
    private static Task<OverviewApp> StartAsync(string registration, OverviewApp? shared = null, bool readOnly = false) =>
        OverviewApp.StartAsync(
            b =>
            {
                b.Services.AddSingleton<LaunchRuns>();
                b.AddJob<SendReport, SendReportHandler>().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>();
                if (registration is _withClient or _withBoth)
                {
                    b.AddClient();
                }

                if (registration is _withWorker or _withBoth)
                {
                    b.AddWorker(o => o.Queues = [JobNode.NoClaimsQueue]);
                }
            },
            protect: d =>
            {
                var guarded = d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireApiKey();
                return readOnly ? guarded.ReadOnly() : guarded;
            },
            environment: "Production",
            shared: shared,
            wrapStore: store => new ResetRecordingStore(store));

    private static void ShouldBeRegistered(OverviewApp app, string registration)
    {
        var services = app.App.App.Services;
        var client = registration is not _dashboardOnly;
        (services.GetService<IJobClient>() is not null).Should().Be(client, "{0} registers the client: {1}", registration, client);
        (services.GetService<IQueueManager>() is not null).Should().Be(client);
        (services.GetService<IRecurringJobManager>() is not null).Should().Be(client);
    }

    private static string Report(string email, string title, int copies) =>
        new JsonObject { ["Email"] = email, ["Title"] = title, ["Copies"] = copies }.ToJsonString();

    private static string Body(string mode, string payload)
    {
        var body = new JsonObject { ["jobName"] = SendReport.Name, ["payload"] = JsonNode.Parse(payload), ["mode"] = mode };
        switch (mode)
        {
            case LaunchRequest.Schedule:
                body["date"] = "2026-11-10";
                body["time"] = "10:00";
                body["timeZone"] = "UTC";
                break;
            case LaunchRequest.Recurring:
                body["name"] = _recurringName;
                body["schedule"] = "0 12 * * *";
                body["timeMode"] = "utc";
                break;
        }

        return body.ToJsonString();
    }

    private static async Task<JsonElement> LaunchAsync(OverviewApp app, string body)
    {
        var (status, answer) = await PostAsync(app, TestApp.Path + "/api/launch", body, _operator);
        status.Should().Be(HttpStatusCode.OK, answer);
        using var document = JsonDocument.Parse(answer);
        return document.RootElement.Clone();
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(OverviewApp app, string path, string body, Principal principal)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        principal.Apply(request);
        using var response = await app.App.Client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonElement> ReadAsync(OverviewApp app, string relative)
    {
        using var response = await app.App.GetAsync(TestApp.Path + relative, OperateApi.Viewer);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await Json.ReadAsync(response);
    }

    /// <summary>A schedule preview's runs, each in the offset it was written in.</summary>
    private static List<DateTimeOffset> Runs(JsonElement preview) =>
        [.. preview.GetProperty("occurrences").EnumerateArray().Select(o => o.GetDateTimeOffset())];

    /// <summary>Runs the worker's clock on until the job has succeeded, in real time at most 30 s.</summary>
    private static async Task SucceededAsync(OverviewApp app, JobNode worker, JobId id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((await app.Memory.GetJobAsync(id, Ct))!.State != JobState.Succeeded)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The worker host did not run job {id} within 30 s; it is {(await app.Memory.GetJobAsync(id, Ct))!.State}.");
            }

            worker.Clock.Advance(worker.PollInterval);
            await Task.Delay(2, Ct);
        }
    }
}
