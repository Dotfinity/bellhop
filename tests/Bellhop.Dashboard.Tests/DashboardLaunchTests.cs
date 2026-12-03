using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The launch page's JSON API over the in-memory store, on a node that registers neither the client nor the worker: the
/// job types it offers, Run now, Schedule for and Make recurring with the operator's principal stored, the refusals, and
/// the recent launches. The [Sensitive] value every valid form sends is the canary password, so an answer or log entry
/// that echoes it fails the run.
/// </summary>
public sealed class DashboardLaunchTests
{
    private static readonly Principal Operator = OperateApi.Operator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string LaunchFormName => LaunchForm.StoredName;

    /// <summary>A theory value for a member the payload leaves out.</summary>
    private const string Missing = "(missing)";

    // ---- What is offered ----

    [Fact]
    [Trait("Req", "INV-304")]
    [Trait("Req", "TECH-95")]
    public async Task TheLaunchPage_OffersEveryRegisteredJobType_ByName_WithTheSchemaOfItsPayload()
    {
        await using var app = await StartAsync();

        var (status, body) = await GetAsync(app, "/api/launch", OperateApi.Viewer);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var types = body.GetProperty("jobTypes").EnumerateArray().ToList();
        var registered = app.App.App.Services.GetRequiredService<JobRegistry>().Registrations.Select(r => r.Name).Order(StringComparer.Ordinal);
        types.Select(t => t.GetProperty("name").GetString()).Should().Equal(registered);
        types.Select(t => t.GetProperty("name").GetString()).Should().Contain([LaunchFormName, HttpRequestJob.JobName]);
        var form = types.Single(t => t.GetProperty("name").GetString() == LaunchFormName).GetProperty("schema");
        form.GetProperty("$schema").GetString().Should().Be(LaunchSchemas.Draft);
        form.GetProperty("properties").GetProperty("title").GetProperty("title").GetString().Should().Be("Report title");
        types.Should().OnlyContain(t => t.GetProperty("schema").ValueKind == JsonValueKind.Object, "the serializer's metadata describes every type");
    }

    [Fact]
    [Trait("Req", "INV-304")]
    [Trait("Req", "TECH-95")]
    public async Task AJobTypeTheSerializersContextLeavesOut_IsOfferedWithoutASchema()
    {
        await using var app = await StartAsync(serializer: new SystemTextJsonJobSerializer(LaunchPayloadContext.Default));

        var (_, body) = await GetAsync(app, "/api/launch", OperateApi.Viewer);

        var types = body.GetProperty("jobTypes").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("schema"));
        types[LaunchFormName].ValueKind.Should().Be(JsonValueKind.Object);
        types.Where(t => t.Key != LaunchFormName).Should().NotBeEmpty().And.OnlyContain(t => t.Value.ValueKind == JsonValueKind.Null);
    }

    // ---- The three modes ----

    [Fact]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "SCN-302")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "INV-309")]
    public async Task RunNow_EnqueuesOneJobWithThePayloadEntered_AndTheOperatorsName_AndListsTheLaunch()
    {
        await using var app = await StartAsync();

        var (status, answer) = await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson));

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        var job = (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().ContainSingle().Subject;
        (job.Name, job.State).Should().Be((LaunchFormName, JobState.Enqueued));
        var stored = (await app.Memory.GetJobAsync(job.Id, Ct))!;
        Read(stored.Payload).Should().BeEquivalentTo(Read(LaunchForm.ValidJson), "the job holds the values entered");
        stored.Parameters.Should().ContainKey(JobParameters.LaunchedByKey).WhoseValue.Should().Be("\"olga\"");
        Text(answer).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["kind"] = "now", ["jobName"] = LaunchFormName, ["jobId"] = job.Id.Value, ["recurringJobName"] = null, ["recorded"] = "True",
        });
        var launch = await ListedAsync(app);
        (launch.GetProperty("kind").GetString(), launch.GetProperty("jobId").GetString(), launch.GetProperty("launchedBy").GetString())
            .Should().Be(("now", job.Id.Value, "olga"));
        launch.GetProperty("id").GetInt64().Should().Be(answer.GetProperty("launchId").GetInt64());
        launch.GetProperty("launchedAt").GetDateTimeOffset().Should().Be(OverviewApp.Start);
        var performed = app.App.Logged("DashboardActionPerformed").Should().ContainSingle().Subject;
        performed.Value("Target").Should().Be($"job type \"{LaunchFormName}\"");
        performed.Value("Result").Should().Be($"job {job.Id} enqueued");
        NoLogQuotes(app, "Monthly sales", "olga@example.com");
    }

    [Fact]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-323")]
    public async Task ScheduleFor_SchedulesTheJobForTheInstant_TheSameWallClockInTwoZonesGivingOneInstant()
    {
        await using var app = await StartAsync();

        var berlin = await LaunchAsync(app, Scheduled(LaunchForm.ValidJson, "2026-12-24", "09:00", "Europe/Berlin"));
        var utc = await LaunchAsync(app, Scheduled(LaunchForm.ValidJson, "2026-12-24", "08:00:00", "UTC"));

        berlin.Status.Should().Be(HttpStatusCode.OK, berlin.Body.ToString());
        utc.Status.Should().Be(HttpStatusCode.OK, utc.Body.ToString());
        var due = new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);
        foreach (var answer in new[] { berlin.Body, utc.Body })
        {
            answer.GetProperty("kind").GetString().Should().Be("schedule");
            var stored = (await app.Memory.GetJobAsync(new JobId(answer.GetProperty("jobId").GetString()!), Ct))!;
            (stored.State, stored.ScheduledAt).Should().Be((JobState.Scheduled, due));
            stored.Parameters[JobParameters.LaunchedByKey].Should().Be("\"olga\"");
        }

        (await app.Memory.GetLaunchesAsync(10, Ct)).Select(l => l.Kind).Should().Equal(LaunchKind.Schedule, LaunchKind.Schedule);
    }

    [Fact]
    [Trait("Req", "REQ-321")]
    public async Task ScheduleFor_ATimeTheZoneSkips_RunsAtTheGapsEnd_AndOneNotInTheFuture_Is400CreatingNothing()
    {
        await using var app = await StartAsync();

        // Berlin's clocks go from 02:00 to 03:00 on 28 March 2027, so 02:30 does not happen there.
        var skipped = await LaunchAsync(app, Scheduled(LaunchForm.ValidJson, "2027-03-28", "02:30", "Europe/Berlin"));

        skipped.Status.Should().Be(HttpStatusCode.OK, skipped.Body.ToString());
        (await app.Memory.GetJobAsync(new JobId(skipped.Body.GetProperty("jobId").GetString()!), Ct))!.ScheduledAt
            .Should().Be(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero));
        var before = await StoreSnapshot.TakeAsync(app.Memory);
        foreach (var (date, time) in new[] { ("2026-11-10", "09:00"), ("2026-11-10", "08:59"), ("2025-01-01", "00:00") })
        {
            var (status, problem) = await LaunchAsync(app, Scheduled(LaunchForm.ValidJson, date, time, "UTC"));

            (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, LaunchRequest.NotInTheFuture), $"{date} {time}");
        }

        await before.ShouldBeUnchangedAsync(app.Memory, "a time not in the future creates nothing");
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().ContainSingle("only the launch that created a job is recorded");
    }

    [Fact]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-323")]
    public async Task MakeRecurring_AddsARuntimeRecurringJobWithThePayload_RunningFromNow_AndListsWhoLaunchedIt()
    {
        await using var app = await StartAsync();

        var (status, answer) = await LaunchAsync(app, Recurring(LaunchForm.ValidJson, "weekly-report", "0 9 * * 1", "local", "Europe/Berlin"));

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        Text(answer).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["kind"] = "recurring", ["jobName"] = LaunchFormName, ["jobId"] = null, ["recurringJobName"] = "weekly-report", ["recorded"] = "True",
        });
        var recurring = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (recurring.Name, recurring.Origin, recurring.State, recurring.JobName, recurring.Schedule, recurring.TimeMode, recurring.TimeZone)
            .Should().Be(("weekly-report", RecurringJobOrigin.Runtime, RecurringJobState.Active, LaunchFormName, "0 9 * * 1", TimeMode.Local, "Europe/Berlin"));
        Read(recurring.Payload!).Should().BeEquivalentTo(Read(LaunchForm.ValidJson));

        // Monday 16 November 2026, 09:00 in Berlin: the first Monday after now, the launch's Tuesday 10 November.
        recurring.NextRunAt.Should().Be(new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero));
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty("a recurring launch creates no job now");
        var launch = await ListedAsync(app);
        (launch.GetProperty("kind").GetString(), launch.GetProperty("recurringJobName").GetString(), launch.GetProperty("jobId").ValueKind, launch.GetProperty("launchedBy").GetString())
            .Should().Be(("recurring", "weekly-report", JsonValueKind.Null, "olga"));
    }

    [Fact]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-209")]
    public async Task MakeRecurring_WithATakenName_Is409_AndWithAnInvalidScheduleOrZone_Is400_StoringNothing()
    {
        await using var app = await StartAsync();
        (await LaunchAsync(app, Recurring(LaunchForm.ValidJson, "nightly", "0 3 * * *", "utc", null))).Status.Should().Be(HttpStatusCode.OK);
        var before = await StoreSnapshot.TakeAsync(app.Memory);

        var taken = await LaunchAsync(app, Recurring(LaunchForm.ValidJson, "nightly", "0 4 * * *", "utc", null));
        var schedule = await LaunchAsync(app, Recurring(LaunchForm.ValidJson, "other", "not a schedule", "utc", null));
        var zone = await LaunchAsync(app, Recurring(LaunchForm.ValidJson, "other", "0 4 * * *", "local", null));

        taken.Status.Should().Be(HttpStatusCode.Conflict);
        taken.Body.GetProperty("detail").GetString().Should().Contain("already stored");
        schedule.Status.Should().Be(HttpStatusCode.BadRequest);
        zone.Status.Should().Be(HttpStatusCode.BadRequest);
        zone.Body.GetProperty("detail").GetString().Should().Contain("IANA");
        await before.ShouldBeUnchangedAsync(app.Memory, "a refused recurring launch stores nothing");
        (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Schedule.Should().Be("0 3 * * *");
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().ContainSingle("only the launch that added a job is recorded");
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("NameTaken");
    }

    // ---- The payload's rules ----

    public static TheoryData<string> Modes => [LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring];

    [Theory]
    [MemberData(nameof(Modes))]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "SCN-305")]
    public async Task ValuesThatBreakThePayloadsRules_Are400WithTheErrorsAtTheirFields_AndNothingIsCreated(string mode)
    {
        await using var app = await StartAsync();
        var before = await StoreSnapshot.TakeAsync(app.Memory);
        var payload = Change(LaunchForm.ValidJson, form =>
        {
            form["title"] = "";
            form["recipient"]!["email"] = null;
            form["lines"]![1]!["quantity"] = 0;
            form["apiToken"] = "bad";
        });

        var (status, problem) = await LaunchAsync(app, ForMode(mode, payload));

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        problem.GetProperty("detail").GetString().Should().Be(DashboardLaunches.PayloadInvalid);
        problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().BeEquivalentTo("title", "recipient.email", "lines[1].quantity");
        problem.GetProperty("errors").GetProperty("title").EnumerateArray().Should().NotBeEmpty();
        await before.ShouldBeUnchangedAsync(app.Memory, "an invalid form creates nothing");
        (await app.Memory.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    public async Task APayloadThatCannotBeRead_IsRefusedAtTheFieldItFailedAt_AndOneThatIsNotAnObject_AtThePayload()
    {
        await using var app = await StartAsync();

        var unreadable = await LaunchAsync(app, Now(LaunchFormName, Change(LaunchForm.ValidJson, f => f["day"] = "the twelfth")));
        var array = await LaunchAsync(app, $$"""{"jobName":"{{LaunchFormName}}","payload":[1],"mode":"now"}""");
        var secretKey = await LaunchAsync(app, Now(LaunchFormName, Change(LaunchForm.ValidJson, f => f["extras"]![SecretScan.CanaryPassword] = 3)));

        unreadable.Status.Should().Be(HttpStatusCode.BadRequest);
        unreadable.Body.GetProperty("errors").GetProperty("day").EnumerateArray().Single().GetString().Should().Be(DashboardLaunches.FieldUnreadable);
        array.Body.GetProperty("errors").GetProperty("").EnumerateArray().Single().GetString().Should().Be(DashboardLaunches.PayloadNotAnObject);
        secretKey.Body.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(["extras"], "a dictionary's key is never echoed");
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "REQ-320")]
    public async Task ABodyALaunchCannotUse_OrAJobTypeNotRegistered_Is400WithoutQuotingIt_AndCreatesNothing()
    {
        await using var app = await StartAsync();
        var sent = "unregistered-" + SecretScan.CanaryHeaderValue;
        var bodies = new Dictionary<string, (string Body, string Names)>
        {
            ["an unknown job type"] = (Now(sent, "{}"), DashboardLaunches.UnknownJobType),
            ["another mode's property"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"now","date":"2027-01-01"}""", "date, which the mode now does not take"),
            ["an unknown property"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"now","{{sent}}":"x"}""", "takes only"),
            ["a property twice"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"now","mode":"now"}""", "mode more than once"),
            ["a mode that is not one"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"{{sent}}"}""", "mode is not now, schedule or recurring"),
            ["a number for a string"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"schedule","date":20270101}""", "date is not a string"),
            ["no jobName"] = ("""{"mode":"now"}""", "no jobName"),
            ["no date"] = ($$"""{"jobName":"{{LaunchFormName}}","mode":"schedule","time":"09:00","timeZone":"UTC"}""", "no date"),
            ["a zone that is not one"] = (Scheduled(LaunchForm.ValidJson, "2027-01-01", "09:00", "Mars/Olympus"), "IANA"),
        };

        foreach (var (refused, (body, names)) in bodies)
        {
            var (status, problem) = await LaunchAsync(app, body);

            status.Should().Be(HttpStatusCode.BadRequest, refused);
            problem.GetProperty("detail").GetString().Should().Contain(names, refused).And.NotContain(sent, refused);
        }

        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
    }

    // ---- HTTP jobs ----

    [Theory]
    [MemberData(nameof(Modes))]
    [Trait("Req", "INV-408")]
    public async Task AnHttpJobWithCredentials_IsRejectedPointingToNamedClients_AndNothingIsStored(string mode)
    {
        await using var app = await StartAsync();
        var before = await StoreSnapshot.TakeAsync(app.Memory);
        var withUser = JsonSerializer.Serialize(new { url = $"https://ops:{SecretScan.CanaryPassword}@reports.example/run" });
        var withHeader = JsonSerializer.Serialize(new { url = "https://reports.example/run", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + SecretScan.CanaryPassword } });

        foreach (var payload in new[] { withUser, withHeader })
        {
            var (status, problem) = await LaunchAsync(app, ForMode(mode, payload, HttpRequestJob.JobName));

            status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
            problem.GetProperty("detail").GetString().Should().StartWith("The HTTP job is not valid, so nothing was created.").And.Contain("named HttpClient registration");
        }

        await before.ShouldBeUnchangedAsync(app.Memory, "a refused HTTP job stores nothing");
        (await app.Memory.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        (await LaunchAsync(app, ForMode(mode, JsonSerializer.Serialize(new { url = "https://reports.example/run" }), HttpRequestJob.JobName)))
            .Status.Should().Be(HttpStatusCode.OK, "one without credentials is launched");
    }

    // ---- Who may launch, and who is named ----

    [Fact]
    [Trait("Req", "SCN-303")]
    [Trait("Req", "SCN-304")]
    [Trait("Req", "SCN-309")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task AViewer_AReadOnlyDashboard_AndAnAnonymousViewerOutsideDevelopment_CannotLaunch()
    {
        await using var viewed = await StartAsync();
        await using var readOnly = await StartAsync(d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).ReadOnly());
        await using var open = await StartAsync(d => d.AllowAnonymous());

        foreach (var (app, principal, detail) in new[]
        {
            (viewed, OperateApi.Viewer, "This request has view permission; this needs operate."),
            (readOnly, Operator, MappedDashboard.ReadOnlyRefusal),
            (open, Principal.Anonymous, "This request has view permission; this needs operate."),
        })
        {
            foreach (var mode in new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring })
            {
                var (status, problem) = await LaunchAsync(app, ForMode(mode, LaunchForm.ValidJson), principal);

                (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.Forbidden, detail), $"{principal} {mode}");
            }

            (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
            (await app.Memory.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
            (await app.Memory.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
            (await GetAsync(app, "/api/launch", principal)).Status.Should().Be(HttpStatusCode.OK, "the page itself is a read");
        }
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-323")]
    public async Task TheNameStored_IsTheUsersName_ApikeyAndTheKeysName_OrAnonymousOnAnOpenDevelopmentDashboard()
    {
        await using var app = await StartAsync();
        var (created, key) = await PostAsync(app, "/api/keys/create", ApiKeyApp.CreateBody("deploy-bot", "operate"), Operator);
        created.Should().Be(HttpStatusCode.OK, key.ToString());
        await using var development = await StartAsync(protect: d => d, environment: "Development");

        var byKey = await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson), principal: null, key: key.GetProperty("key").GetString());
        var anonymous = await LaunchAsync(development, Now(LaunchFormName, LaunchForm.ValidJson), Principal.Anonymous);

        foreach (var ((status, answer), store, name) in new[] { (byKey, app, "apikey:deploy-bot"), (anonymous, development, "anonymous") })
        {
            status.Should().Be(HttpStatusCode.OK, answer.ToString());
            var job = (await store.Memory.GetJobAsync(new JobId(answer.GetProperty("jobId").GetString()!), Ct))!;
            job.Parameters[JobParameters.LaunchedByKey].Should().Be(JsonSerializer.Serialize(name));
            (await ListedAsync(store)).GetProperty("launchedBy").GetString().Should().Be(name);
        }
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task ASerializerThatCannotWriteTheLaunchersName_RefusesTheLaunchWithAFixedText_CreatingNothing()
    {
        await using var app = await StartAsync(serializer: new SystemTextJsonJobSerializer(CountOnlyContext.Default), countJob: true);

        var (status, problem) = await LaunchAsync(app, Now(CountName(app), """{"count":3}"""));

        (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardLaunches.LauncherUnwritable));
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    public async Task ASerializerThatThrows_RefusesTheLaunchWithAFixedText_LoggingTheExceptionsTypeAtWarning_AndNoValue()
    {
        var failure = new FormatException("The title 'Monthly sales' for olga@example.com is not a report.");
        await using var app = await StartAsync(serializer: new ThrowingSerializer(LaunchMetadata.Serializer(LaunchMetadata.Reflection), failure));

        var (status, problem) = await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson));

        (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardLaunches.SerializerFailed));
        problem.ToString().Should().NotContain("Monthly sales");
        var warning = app.App.Logged("DashboardLaunchPayloadFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((3021, LogLevel.Warning));
        warning.Exception.Should().BeNull("the exception's message could quote the payload");
        warning.Value("JobName").Should().Be(LaunchFormName);
        warning.Value("ExceptionType").Should().Be(typeof(FormatException).FullName);
        var detail = app.App.Logged("DashboardLaunchPayloadFailedDetail").Should().ContainSingle().Subject;
        (detail.EventId.Id, detail.Level).Should().Be((3022, LogLevel.Debug));
        detail.Exception.Should().BeSameAs(failure);
        NoLogQuotes(app, "Monthly sales", "olga@example.com");
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    public async Task ARuleThatCannotBeChecked_RefusesTheLaunchWithAFixedText_AndLogsTheExceptionsType()
    {
        await using var app = await StartAsync(configure: b => b.AddJob<ExplodingRule, NoopHandler<ExplodingRule>>());

        var (status, problem) = await LaunchAsync(app, Now(ExplodingRule.StoredName, """{"name":"Quarterly"}"""));

        (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardLaunches.PayloadUncheckable));
        var warning = app.App.Logged("DashboardLaunchPayloadFailed").Should().ContainSingle().Subject;
        warning.Value("JobName").Should().Be(ExplodingRule.StoredName);
        warning.Exception.Should().BeNull();
        app.App.Logged("DashboardLaunchPayloadFailedDetail").Should().ContainSingle().Which.Exception.Should().NotBeNull();
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task ALaunchTheCoreRefusesAsNotValid_Is400WithAFixedText_AndTheRefusalIsLoggedWithTheCoresException()
    {
        var refusal = new ArgumentException("The enqueue middleware refused the job.");
        await using var app = await StartAsync(configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(new RefusingMiddleware(refusal)));

        var (status, problem) = await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson));

        (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardLaunches.NotValid));
        var rejected = app.App.Logged("DashboardActionRejected").Should().ContainSingle().Subject;
        rejected.Value("Rejection").Should().Be("NotValid");
        rejected.Exception.Should().BeSameAs(refusal, "the log says why the core refused the launch");
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
    }

    // ---- Recording, and the payload's size ----

    [Fact]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-323")]
    public async Task ALaunchTheStoreFailsToRecord_IsStillMade_Answers200NotRecorded_AndLogsAWarning()
    {
        await using var app = await StartAsync();
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        app.Store.LaunchFailure = failure;

        var (status, answer) = await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson));

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        (answer.GetProperty("recorded").GetBoolean(), answer.GetProperty("launchId").ValueKind).Should().Be((false, JsonValueKind.Null));
        var job = new JobId(answer.GetProperty("jobId").GetString()!);
        (await app.Memory.GetJobAsync(job, Ct)).Should().NotBeNull("the job was created before the record failed");
        var logged = app.App.Logged("DashboardLaunchNotRecorded").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Exception).Should().Be((3020, LogLevel.Warning, (Exception?)failure));
        (logged.Value("Principal"), logged.Value("Launched")).Should().Be(("\"olga\"", $"job {job}"));
        app.App.Logged("DashboardActionPerformed").Should().ContainSingle("the launch was made");
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-323")]
    public async Task AClientThatLeavesOnceTheJobIsCreated_LeavesTheLaunchRecorded_AndTheActionPerformed()
    {
        var launching = new TaskCompletionSource<HttpContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(pipeline: a => a.Use((HttpContext context, RequestDelegate next) =>
        {
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.Value!.EndsWith("/api/launch", StringComparison.Ordinal))
            {
                launching.TrySetResult(context);
            }

            return next(context);
        }));
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Store.HoldLaunchRecord = hold.Task;
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApp.Path + "/api/launch")
        {
            Content = new StringContent(Now(LaunchFormName, LaunchForm.ValidJson), Encoding.UTF8, "application/json"),
        };
        Operator.Apply(request);
        var sending = app.App.Client.SendAsync(request, Ct);
        await Eventually.Async(() => app.Store.HeldLaunchRecords == 1, "the job is created and its launch is being recorded");

        // As the server sees a browser closed once the job exists: the request is aborted while its launch is recorded.
        var context = await launching.Task;
        context.Abort();
        context.RequestAborted.IsCancellationRequested.Should().BeTrue();
        hold.SetResult();
        await Eventually.Async(
            () => app.App.Logged("DashboardActionPerformed").Count + app.App.Logged("DashboardActionFailed").Count > 0, "the launch ends");

        var job = (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().ContainSingle().Subject;
        (await app.Memory.GetLaunchesAsync(10, Ct)).Should().ContainSingle("the client's leaving does not cancel the record").Which.JobId.Should().Be(job.Id);
        app.App.Logged("DashboardActionFailed").Should().BeEmpty();
        app.App.Logged("DashboardActionPerformed").Should().ContainSingle().Which.Value("Result").Should().Be($"job {job.Id} enqueued");
        var send = async () =>
        {
            using var response = await sending;
        };
        await send.Should().ThrowAsync<Exception>("the server aborted the request");
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task ABodyPastTheHardLimitPlus16KiB_AndAPayloadStoredPastTheHardLimit_Are413_CreatingNothing()
    {
        const int limit = 4 * 1024;
        await using var app = await StartAsync(options: o => { o.PayloadSoftLimit = 1024; o.PayloadHardLimit = limit; });

        // Within the body's limit, but larger than the payload's once stored.
        var stored = await LaunchAsync(app, Now(LaunchFormName, LargeLines(limit)));
        var body = await LaunchAsync(app, Now(LaunchFormName, LargeLines(limit + (16 * 1024))));

        stored.Status.Should().Be(HttpStatusCode.RequestEntityTooLarge, stored.Body.ToString());
        stored.Body.GetProperty("detail").GetString().Should().Be(DashboardLaunches.PayloadTooLarge);
        body.Status.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        body.Body.GetProperty("detail").GetString().Should().Be(DashboardLaunches.TooLarge);
        (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("PayloadTooLarge");
    }

    [Fact]
    [Trait("Req", "REQ-323")]
    public async Task ALaunchOfAKindThisVersionDoesNotKnow_IsListedWithItsKindAsANumber()
    {
        await using var app = await StartAsync();
        (await LaunchAsync(app, Now(LaunchFormName, LaunchForm.ValidJson))).Status.Should().Be(HttpStatusCode.OK);
        app.Store.ChangeLaunches = launches =>
        [
            .. launches.Select(l => new LaunchInfo
            {
                Id = l.Id,
                Kind = (LaunchKind)7,
                JobName = l.JobName,
                JobId = l.JobId,
                RecurringJobName = l.RecurringJobName,
                LaunchedBy = l.LaunchedBy,
                LaunchedAt = l.LaunchedAt,
            }),
        ];

        var launch = await ListedAsync(app);

        (launch.GetProperty("kind").GetString(), launch.GetProperty("jobName").GetString(), launch.GetProperty("launchedBy").GetString())
            .Should().Be(("7", LaunchFormName, "olga"));
    }

    // ---- The scenarios, and launches by every kind of principal on two nodes ----

    [Fact]
    [Trait("Req", "SCN-302")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-323")]
    public async Task Olga_LaunchesSendReportWithRunNow_AndOneJobIsEnqueuedWithHerNameAndTheValues_ListedInRecentLaunches()
    {
        await using var app = await StartAsync();
        (await GetAsync(app, "/api/launch", Operator)).Body.GetProperty("jobTypes").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).Should().Contain(SendReport.Name, "SendReport is a registered job type");

        var (status, answer) = await LaunchAsync(app, ReportLaunch(LaunchRequest.Now, Report("olga@example.com", "Weekly sales", 2)));

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        var job = (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().ContainSingle("exactly one job is stored").Subject;
        (job.Id.Value, job.Name, job.State).Should().Be((answer.GetProperty("jobId").GetString()!, SendReport.Name, JobState.Enqueued));
        var stored = (await app.Memory.GetJobAsync(job.Id, Ct))!;
        ReadReport(stored.Payload).Should().Be(new SendReport("olga@example.com", "Weekly sales", 2), "the job holds the values Olga entered");
        stored.Parameters[JobParameters.LaunchedByKey].Should().Be("\"olga\"");
        (await ListAsync(app)).Should().Equal(new Listed(LaunchRequest.Now, SendReport.Name, job.Id.Value, null, "olga", OverviewApp.Start));
    }

    public static TheoryData<string, string> EmailsLeftEmpty
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var mode in new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring })
            {
                foreach (var email in new[] { Missing, "null", "\"\"", "\"   \"" })
                {
                    data.Add(mode, email);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EmailsLeftEmpty))]
    [Trait("Req", "SCN-305")]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "REQ-323")]
    public async Task SendReport_WithItsRequiredEmailLeftEmpty_Is400WithTheEmailsErrors_AndCreatesAndListsNothing(string mode, string email)
    {
        await using var app = await StartAsync();
        var before = await StoreSnapshot.TakeAsync(app.Memory);
        var payload = new JsonObject { ["title"] = "Weekly sales", ["copies"] = 2 };
        if (email != Missing)
        {
            payload["email"] = JsonNode.Parse(email);
        }

        var (status, problem) = await LaunchAsync(app, ReportLaunch(mode, payload.ToJsonString()));

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        problem.GetProperty("detail").GetString().Should().Be(DashboardLaunches.PayloadInvalid);
        problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(["email"], "only the email breaks a rule");
        problem.GetProperty("errors").GetProperty("email").EnumerateArray().Should().NotBeEmpty();
        await before.ShouldBeUnchangedAsync(app.Memory, "no job, recurring job or launch is created");
        (await ListAsync(app)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-300")]
    public async Task LaunchesByAUserAKeyAndAnAnonymousDevelopmentRequest_InEveryMode_AreListedOnBothNodes_WithThePrincipalWhatWasCreatedAndWhen()
    {
        await using var guarded = await StartAsync();
        await using var open = await StartAsync(protect: d => d, environment: "Development", shared: guarded);
        var key = await CreateKeyAsync(guarded, "deploy-bot", "operate");
        var launchers = new (string Name, OverviewApp Node, Principal? Principal, string? Key)[]
        {
            ("olga", guarded, Operator, null),
            ("apikey:deploy-bot", guarded, null, key),
            ("anonymous", open, Principal.Anonymous, null),
        };
        var expected = new List<Listed>();

        foreach (var (name, node, principal, apiKey) in launchers)
        {
            foreach (var mode in new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring })
            {
                // A minute apart, so each entry's time tells it from the others.
                guarded.Clock.Advance(TimeSpan.FromMinutes(1));
                var recurringName = $"report-{expected.Count + 1}";
                var (status, answer) = await LaunchAsync(node, ReportLaunch(mode, Report("ops@example.com", $"Report by {name}", 1), recurringName), principal, apiKey);

                status.Should().Be(HttpStatusCode.OK, "{0} launching with {1} answered {2}", name, mode, answer);
                var jobId = answer.GetProperty("jobId").GetString();
                expected.Add(new Listed(mode, SendReport.Name, jobId, mode == LaunchRequest.Recurring ? recurringName : null, name, guarded.Clock.GetUtcNow()));
                if (jobId is null)
                {
                    (await guarded.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle(r => r.Name == recurringName)
                        .Which.Origin.Should().Be(RecurringJobOrigin.Runtime);
                    continue;
                }

                var job = (await guarded.Memory.GetJobAsync(new JobId(jobId), Ct))!;
                job.State.Should().Be(mode == LaunchRequest.Now ? JobState.Enqueued : JobState.Scheduled);
                job.Parameters[JobParameters.LaunchedByKey].Should().Be(JsonSerializer.Serialize(name), "the job carries who launched it");
            }
        }

        expected.Reverse();
        (await ListAsync(guarded)).Should().Equal(expected, "the list shows every launch, newest first, with who made it, what it created and when");
        (await ListAsync(open)).Should().Equal(expected, "a launch made on either node is listed on the other");
    }

    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "INV-408")]
    [Trait("Req", "SCN-303")]
    [Trait("Req", "SCN-304")]
    [Trait("Req", "SCN-309")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task RefusedAndRejectedSubmissions_InEveryMode_StoreNothing_AndNoNodeListsThem()
    {
        await using var node = await StartAsync();
        await using var readOnly = await StartAsync(d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireApiKey().ReadOnly(), shared: node);
        await using var anonymous = await StartAsync(d => d.AllowAnonymous(), shared: node);
        var viewKey = await CreateKeyAsync(node, "view-bot", "view");
        var operateKey = await CreateKeyAsync(node, "operate-bot", "operate");
        (await LaunchAsync(node, ReportLaunch(LaunchRequest.Now, Report("ops@example.com", "Before", 1)))).Status.Should().Be(HttpStatusCode.OK);
        var listed = await ListAsync(node);
        var before = await StoreSnapshot.TakeAsync(node.Memory);
        var credentials = JsonSerializer.Serialize(new { url = $"https://ops:{SecretScan.CanaryPassword}@reports.example/run" });

        foreach (var mode in new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring })
        {
            var valid = ReportLaunch(mode, Report("ops@example.com", "Refused", 1));
            var attempts = new (string What, OverviewApp Node, string Body, Principal? Principal, string? Key, HttpStatusCode Status)[]
            {
                ("a viewer", node, valid, OperateApi.Viewer, null, HttpStatusCode.Forbidden),
                ("a view key", node, valid, null, viewKey, HttpStatusCode.Forbidden),
                ("an operator on a read-only dashboard", readOnly, valid, Operator, null, HttpStatusCode.Forbidden),
                ("an operate key on a read-only dashboard", readOnly, valid, null, operateKey, HttpStatusCode.Forbidden),
                ("an anonymous request outside Development", anonymous, valid, Principal.Anonymous, null, HttpStatusCode.Forbidden),
                ("an anonymous request to a guarded dashboard", node, valid, Principal.Anonymous, null, HttpStatusCode.Unauthorized),
                ("values that break the rules", node, ReportLaunch(mode, Report("not an email", "x", 11)), Operator, null, HttpStatusCode.BadRequest),
                ("an HTTP job with credentials", node, ForMode(mode, credentials, HttpRequestJob.JobName), Operator, null, HttpStatusCode.BadRequest),
                ("a job type not registered", node, ReportLaunch(mode, Report("ops@example.com", "Refused", 1), jobName: "NotRegistered"), Operator, null, HttpStatusCode.BadRequest),
            };

            foreach (var (what, target, body, principal, key, refusal) in attempts)
            {
                var (status, problem) = await LaunchAsync(target, body, principal, key);

                status.Should().Be(refusal, "{0} with {1} answered {2}", what, mode, problem);
            }
        }

        await before.ShouldBeUnchangedAsync(node.Memory, "no refused or rejected submission creates a job, a recurring job or a launch");
        (await ListAsync(node)).Should().Equal(listed, "no entry names anything for a refused or rejected submission");
        (await ListAsync(readOnly)).Should().Equal(listed);
    }

    public static TheoryData<string, string, string?> RecurringRefusals => new()
    {
        { "61 * * * *", "utc", null },
        { "* * *", "utc", null },
        { "@every 00:00:00", "utc", null },
        { "0 9 * * 1", "local", "Mars/Olympus" },
        { "0 9 * * 1", "local", "" },
        { "0 9 * * 1", "local", "W. Europe Standard Time" },
        { "0 9 * * 1", "sometimes", null },
    };

    [Theory]
    [MemberData(nameof(RecurringRefusals))]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-323")]
    public async Task MakeRecurring_WithAScheduleThatIsNotOne_OrLocalTimeWithoutAValidIanaZone_Is400SayingWhat_AndStoresNothing(
        string schedule, string timeMode, string? zone)
    {
        await using var app = await StartAsync();
        var before = await StoreSnapshot.TakeAsync(app.Memory);

        var (status, problem) = await LaunchAsync(app, Recurring(Report("ops@example.com", "Weekly", 1), "weekly-report", schedule, timeMode, zone, SendReport.Name));

        status.Should().Be(HttpStatusCode.BadRequest, problem.ToString());
        problem.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        problem.TryGetProperty("errors", out _).Should().BeFalse("the payload is valid; the schedule or zone is what is wrong");
        await before.ShouldBeUnchangedAsync(app.Memory, "a refused recurring launch stores nothing");
        (await ListAsync(app)).Should().BeEmpty();
    }

    public static TheoryData<string, string> OneWinterInstant => new()
    {
        { "UTC", "08:00" },
        { "Europe/Berlin", "09:00" },
        { "America/New_York", "03:00" },
        { "Asia/Tokyo", "17:00:00" },
        { "Asia/Kolkata", "13:30" },
        { "Australia/Sydney", "19:00" },
    };

    [Theory]
    [MemberData(nameof(OneWinterInstant))]
    [Trait("Req", "REQ-321")]
    public async Task ScheduleFor_OneInstantEnteredAsTheWallClockOfAnyZone_SchedulesTheJobForThatInstant(string zone, string time)
    {
        await using var app = await StartAsync();

        var (status, answer) = await LaunchAsync(app, Scheduled(Report("ops@example.com", "Winter", 1), "2027-01-15", time, zone, SendReport.Name));

        status.Should().Be(HttpStatusCode.OK, answer.ToString());
        var job = (await app.Memory.GetJobAsync(new JobId(answer.GetProperty("jobId").GetString()!), Ct))!;
        (job.State, job.ScheduledAt).Should().Be((JobState.Scheduled, new DateTimeOffset(2027, 1, 15, 8, 0, 0, TimeSpan.Zero)));
        job.Parameters[JobParameters.LaunchedByKey].Should().Be("\"olga\"");
    }

    // ---- Helpers ----

    /// <summary>
    /// A node with the conformance record, the welcome email, the scenarios' report and HTTP jobs registered, neither the
    /// client nor the worker, a serializer writing camel case unless one is given, and the dashboard behind the view and
    /// operate policies, accepting API keys, unless <paramref name="protect"/> maps it otherwise; on the clock and store of
    /// <paramref name="shared"/> when given, as a second node of the deployment; with what <paramref name="configure"/>
    /// adds to Bellhop, and <paramref name="pipeline"/>'s middleware in front of the dashboard.
    /// </summary>
    private static Task<OverviewApp> StartAsync(
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? protect = null,
        string environment = "Production",
        IJobSerializer? serializer = null,
        Action<BellhopOptions>? options = null,
        bool countJob = false,
        OverviewApp? shared = null,
        Action<BellhopBuilder>? configure = null,
        Action<WebApplication>? pipeline = null) =>
        OverviewApp.StartAsync(
            b =>
            {
                // Before AddBellhop registers its own, which it does only when none is.
                b.Services.AddSingleton(serializer ?? LaunchMetadata.Serializer(LaunchMetadata.Reflection));
                configure?.Invoke(b);
                if (countJob)
                {
                    b.AddJob<CountJob, NoopHandler<CountJob>>();
                    return;
                }

                b.AddJob<LaunchForm, NoopHandler<LaunchForm>>()
                    .AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()
                    .AddJob<SendReport, NoopHandler<SendReport>>()
                    .AddHttpJobs();
            },
            options,
            protect: protect ?? (d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireApiKey()),
            environment: environment,
            pipeline: pipeline,
            shared: shared);

    private static string CountName(OverviewApp app) =>
        app.App.App.Services.GetRequiredService<JobRegistry>().TryGet(typeof(CountJob), out var registration) ? registration.Name : throw new InvalidOperationException();

    private static Task<(HttpStatusCode Status, JsonElement Body)> LaunchAsync(
        OverviewApp app, string body, Principal? principal = null, string? key = null) =>
        PostAsync(app, "/api/launch", body, key is null ? principal ?? Operator : principal, key);

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(
        OverviewApp app, string relative, string body, Principal? principal, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApp.Path + relative)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        principal?.Apply(request);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
        }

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

    /// <summary>The newest launch the list shows, read as the viewer.</summary>
    private static async Task<JsonElement> ListedAsync(OverviewApp app)
    {
        var (status, body) = await GetAsync(app, "/api/launches", OperateApi.Viewer);
        status.Should().Be(HttpStatusCode.OK, body.ToString());
        return body.GetProperty("launches").EnumerateArray().First();
    }

    private static string Now(string jobName, string payload) =>
        new JsonObject { ["jobName"] = jobName, ["payload"] = JsonNode.Parse(payload), ["mode"] = "now" }.ToJsonString();

    private static string Scheduled(string payload, string date, string time, string zone, string? jobName = null) =>
        new JsonObject
        {
            ["jobName"] = jobName ?? LaunchFormName, ["payload"] = JsonNode.Parse(payload), ["mode"] = "schedule", ["date"] = date, ["time"] = time, ["timeZone"] = zone,
        }.ToJsonString();

    private static string Recurring(string payload, string name, string schedule, string timeMode, string? zone, string? jobName = null) =>
        new JsonObject
        {
            ["jobName"] = jobName ?? LaunchFormName,
            ["payload"] = JsonNode.Parse(payload),
            ["mode"] = "recurring",
            ["name"] = name,
            ["schedule"] = schedule,
            ["timeMode"] = timeMode,
            ["timeZone"] = zone,
        }.ToJsonString();

    /// <summary>A launch of <paramref name="payload"/> in <paramref name="mode"/>, for a time and schedule that are valid.</summary>
    private static string ForMode(string mode, string payload, string? jobName = null)
    {
        var body = JsonNode.Parse(mode switch
        {
            LaunchRequest.Now => Now(jobName ?? LaunchFormName, payload),
            LaunchRequest.Schedule => Scheduled(payload, "2027-01-04", "09:00", "Europe/Berlin"),
            _ => Recurring(payload, "launched-" + mode, "0 9 * * 1", "utc", null, jobName),
        })!.AsObject();
        body["jobName"] = jobName ?? LaunchFormName;
        return body.ToJsonString();
    }

    /// <summary>The valid form with lines whose labels together fill about <paramref name="bytes"/>.</summary>
    private static string LargeLines(int bytes) =>
        Change(LaunchForm.ValidJson, f =>
        {
            var lines = new JsonArray();
            for (var size = 0; size <= bytes; size += 40)
            {
                lines.Add(new JsonObject { ["label"] = "line-of-the-report", ["quantity"] = 1 });
            }

            f["lines"] = lines;
        });

    /// <summary>A launch of the scenarios' report in <paramref name="mode"/>, for a time and schedule that are valid.</summary>
    private static string ReportLaunch(string mode, string payload, string? recurringName = null, string jobName = SendReport.Name) => mode switch
    {
        LaunchRequest.Now => Now(jobName, payload),
        LaunchRequest.Schedule => Scheduled(payload, "2027-01-04", "09:00", "Europe/Berlin", jobName),
        _ => Recurring(payload, recurringName ?? "weekly-report", "0 9 * * 1", "utc", null, jobName),
    };

    private static string Report(string email, string title, int copies) =>
        new JsonObject { ["email"] = email, ["title"] = title, ["copies"] = copies }.ToJsonString();

    private static SendReport ReadReport(string json) => (SendReport)LaunchMetadata.Serializer(LaunchMetadata.Reflection).Deserialize(json, typeof(SendReport))!;

    /// <summary>Creates an API key as the operator and returns it.</summary>
    private static async Task<string> CreateKeyAsync(OverviewApp app, string name, string scope)
    {
        var (status, created) = await PostAsync(app, "/api/keys/create", ApiKeyApp.CreateBody(name, scope), Operator);
        status.Should().Be(HttpStatusCode.OK, created.ToString());
        return created.GetProperty("key").GetString()!;
    }

    /// <summary>Every launch the list shows, in its order, read as the viewer.</summary>
    private static async Task<List<Listed>> ListAsync(OverviewApp app)
    {
        var (status, body) = await GetAsync(app, "/api/launches", OperateApi.Viewer);
        status.Should().Be(HttpStatusCode.OK, body.ToString());
        return
        [
            .. body.GetProperty("launches").EnumerateArray().Select(l => new Listed(
                l.GetProperty("kind").GetString()!,
                l.GetProperty("jobName").GetString()!,
                l.GetProperty("jobId").GetString(),
                l.GetProperty("recurringJobName").GetString(),
                l.GetProperty("launchedBy").GetString()!,
                l.GetProperty("launchedAt").GetDateTimeOffset())),
        ];
    }

    /// <summary>A launch as the recent launches list shows it, without its id.</summary>
    private sealed record Listed(string Kind, string JobName, string? JobId, string? RecurringJobName, string LaunchedBy, DateTimeOffset LaunchedAt);

    private static string Change(string json, Action<JsonObject> change)
    {
        var form = JsonNode.Parse(json)!.AsObject();
        change(form);
        return form.ToJsonString();
    }

    private static LaunchForm Read(string json) => (LaunchForm)LaunchMetadata.Serializer(LaunchMetadata.Reflection).Deserialize(json, typeof(LaunchForm))!;

    private static Dictionary<string, string?> Text(JsonElement answer) =>
        answer.EnumerateObject().Where(p => p.Name != "launchId").ToDictionary(
            p => p.Name,
            p => p.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.True or JsonValueKind.False => p.Value.GetBoolean().ToString(),
                _ => p.Value.GetString(),
            });

    private static void NoLogQuotes(OverviewApp app, params string[] values) =>
        app.App.Logs.Entries.Should().NotContain(e => values.Any(v => e.Message.Contains(v, StringComparison.Ordinal)), "no log entry quotes a payload value");

    /// <summary>The node's serializer, but one that throws <paramref name="failure"/> when it reads a <see cref="LaunchForm"/>.</summary>
    private sealed class ThrowingSerializer(IJobSerializer inner, Exception failure) : IJobSerializer
    {
        public string Serialize(object job, Type jobType) => inner.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => jobType == typeof(LaunchForm) ? throw failure : inner.Deserialize(payload, jobType);
    }

    /// <summary>Enqueue middleware that refuses every job with <paramref name="refusal"/>.</summary>
    private sealed class RefusingMiddleware(Exception refusal) : IEnqueueMiddleware
    {
        public Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct) => Task.FromException(refusal);
    }
}
