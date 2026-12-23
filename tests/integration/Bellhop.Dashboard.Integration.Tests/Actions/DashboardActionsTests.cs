using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Actions;

/// <summary>
/// What every operate action of the recurring, dead letters and queues pages passes before and after it acts, over the
/// in-memory store: the request must come from the dashboard's own site with a JSON body of at most 16 KiB and of
/// exactly the action's properties; a node with neither the client nor the worker still acts; a node that is not
/// running, a store that fails and a host that stops answer 503 without the store's error; and every action is audited
/// without a payload.
/// </summary>
public sealed class DashboardActionsTests
{
    private const string _failed = "The action failed; it may or may not have been made. See the server's log.";

    /// <summary>Recognisable in a payload, so a test can show it reaches no log entry.</summary>
    private const string _payloadCanary = "payload-canary-7f3";

    /// <summary>Recognisable in a value a request sends, so a test can show no answer quotes it.</summary>
    private const string _sent = "Qx7sent";

    /// <summary>A header a theory case leaves out.</summary>
    private const string _absent = "(absent)";

    private static readonly string _path = TestApp.Path;
    private static readonly Principal _operator = OperateApi.Operator;

    // The audit log quotes the principal, as it does the target; after Operator, which it reads.
    private static readonly string _audited = $"\"{_operator.Name}\"";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The guard: another site, and the body's media type ----

    public static TheoryData<string> RefusedSites => ["cross-site", "same-site", "same-origin, cross-site"];

    [Theory]
    [MemberData(nameof(RefusedSites))]
    [Trait("Req", "INV-301")]
    public async Task AnActionSentFromAnotherSite_Is403_AndChangesNothing_ButAReadIsServed(string site)
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var (path, body) in bodies)
        {
            var (status, detail) = await PostAsync(app, path, JsonBody(body), _operator, ("Sec-Fetch-Site", site));

            (status, detail).Should().Be((HttpStatusCode.Forbidden, "The dashboard refuses operate actions sent from another site."), path);
        }

        await snapshot.ShouldBeUnchangedAsync(app.Memory, "an action from another site changes nothing");
        using var read = new HttpRequestMessage(HttpMethod.Get, _path + "/api/recurring");
        _operator.Apply(read);
        read.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
        (await app.App.Client.SendAsync(read, Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "a read changes nothing, so any site may make it");
    }

    public static TheoryData<string> AllowedSites => ["same-origin", "none", _absent];

    [Theory]
    [MemberData(nameof(AllowedSites))]
    [Trait("Req", "INV-301")]
    public async Task AnActionFromTheDashboardsOwnPage_ATypedAddress_OrAScriptWithoutTheHeader_IsPerformed(string site)
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);

        foreach (var (path, body) in bodies)
        {
            var (status, text) = site == _absent
                ? await PostAsync(app, path, JsonBody(body), _operator)
                : await PostAsync(app, path, JsonBody(body), _operator, ("Sec-Fetch-Site", site));

            status.Should().Be(DashboardAccessTests.Performed(path), "{0} answered {1}", path, text);
        }
    }

    [Fact]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    public async Task AViewerSendingFromAnotherSite_IsRefusedForItsPermission_First()
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);

        foreach (var (path, body) in bodies)
        {
            var (status, detail) = await PostAsync(app, path, JsonBody(body), OperateApi.Viewer, ("Sec-Fetch-Site", "cross-site"));

            status.Should().Be(HttpStatusCode.Forbidden, path);
            detail.Should().Be("This request has view permission; this needs operate.", path);
        }
    }

    public static TheoryData<string> RefusedMediaTypes => [_absent, "text/plain", "application/x-www-form-urlencoded", "multipart/form-data", "application/jsonp", "text/json"];

    [Theory]
    [MemberData(nameof(RefusedMediaTypes))]
    [Trait("Req", "INV-301")]
    public async Task AnActionWithoutAJsonContentType_Is415_AndChangesNothing(string mediaType)
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var (path, body) in bodies)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            if (mediaType != _absent)
            {
                content.Headers.TryAddWithoutValidation("Content-Type", mediaType);
            }

            var (status, detail) = await PostAsync(app, path, content, _operator);

            status.Should().Be(HttpStatusCode.UnsupportedMediaType, path);
            detail.Should().Contain("application/json", path);
        }

        await snapshot.ShouldBeUnchangedAsync(app.Memory, "a body that is not JSON changes nothing");
    }

    [Theory]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("Application/JSON")]
    [Trait("Req", "INV-301")]
    public async Task AJsonContentType_WithParametersOrInAnyCase_IsTaken(string mediaType)
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);

        foreach (var (path, body) in bodies)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", mediaType);

            (await PostAsync(app, path, content, _operator)).Status.Should().Be(DashboardAccessTests.Performed(path), path);
        }
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [Trait("Req", "INV-301")]
    public void AnOperateEndpoint_CannotBeMappedOnGetOrHead(string method)
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        _ = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path));

        var map = () => dashboard!.Dashboard.Endpoints.Map(method, "/api/state-change", DashboardPermission.Operate, _ => Task.CompletedTask);

        map.Should().Throw<ArgumentException>().WithMessage("An operate endpoint changes state, so it is never mapped on GET or HEAD.*");
        dashboard!.Dashboard.Endpoints.Map(method, "/api/a-read", DashboardPermission.View, _ => Task.CompletedTask);
        dashboard.Dashboard.Endpoints.Map(HttpMethods.Post, "/api/state-change", DashboardPermission.Operate, _ => Task.CompletedTask);
    }

    // ---- The body ----

    [Fact]
    [Trait("Req", "INV-301")]
    public async Task ABodyLargerThan16KiB_Is413_WithOrWithoutItsLength_AndOneOf16KiB_IsRead()
    {
        await using var app = await StartAsync();

        // A launch takes its payload, so its limit is the payload hard limit plus 16 KiB (DashboardLaunchTests).
        var bodies = (await DashboardAccessTests.SampleBodiesAsync(app.App)).Where(b => !b.Key.EndsWith(DashboardAccessTests.Launch, StringComparison.Ordinal)).ToList();
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        foreach (var (path, body) in bodies)
        {
            var tooLarge = Padded(body, (16 * 1024) + 1);
            (await PostAsync(app, path, JsonBody(tooLarge), _operator)).Should().Be(
                (HttpStatusCode.RequestEntityTooLarge, "The body is larger than 16 KiB, the most an action takes."), path);
            (await PostAsync(app, path, Chunked(tooLarge), _operator)).Status.Should().Be(HttpStatusCode.RequestEntityTooLarge, "{0}, sent without its length", path);
        }

        await snapshot.ShouldBeUnchangedAsync(app.Memory, "a body too large is not read, so nothing changes");
        foreach (var (path, body) in bodies)
        {
            (await PostAsync(app, path, JsonBody(Padded(body, 16 * 1024)), _operator)).Status.Should().Be(DashboardAccessTests.Performed(path), path);
            (await PostAsync(app, path, Chunked(Padded(body, 16 * 1024)), _operator)).Status.Should().Be(DashboardAccessTests.Performed(path), path);
        }
    }

    /// <summary>A body an action refuses, the action, and what the answer names; the sent value is <see cref="_sent"/>.</summary>
    public static TheoryData<string, string, string, string> RefusedBodies => new()
    {
        { "an array", "recurring/pause", $"[\"{_sent}\"]", "name" },
        { "a string", "queues/pause", $"\"{_sent}\"", "queue" },
        { "null", "recurring/trigger", "null", "name" },
        { "no JSON", "recurring/pause", $"{{name: {_sent}}}", "name" },
        { "two values", "queues/resume", $"{{\"queue\":\"q\"}} {{\"queue\":\"{_sent}\"}}", "queue" },
        { "an empty body", "recurring/resume", "", "name" },
        { "an unknown property", "recurring/pause", $"{{\"name\":\"n\",\"{_sent}\":\"x\"}}", "takes only name" },
        { "a property twice", "queues/pause", $"{{\"queue\":\"q\",\"queue\":\"{_sent}\"}}", "queue more than once" },
        { "a number", "recurring/trigger", "{\"name\":7317}", "name is not a string" },
        { "a boolean", "dead-letters/requeue", "{\"queue\":true}", "queue is not a string" },
        { "an object", "recurring/edit", $"{{\"name\":\"n\",\"schedule\":{{\"x\":\"{_sent}\"}},\"timeMode\":\"utc\"}}", "schedule is not a string" },
        { "an array value", "dead-letters/requeue", $"{{\"tag\":[\"{_sent}\"]}}", "tag is not a string" },
        { "no name", "recurring/trigger", "{}", "no name" },
        { "no queue", "queues/resume", "{\"queue\":null}", "no queue" },
        { "no schedule", "recurring/edit", "{\"name\":\"n\",\"timeMode\":\"utc\"}", "no schedule" },
        { "no time mode", "recurring/edit", "{\"name\":\"n\",\"schedule\":\"0 4 * * *\"}", "no timeMode" },
        { "another time mode", "recurring/edit", $"{{\"name\":\"n\",\"schedule\":\"0 4 * * *\",\"timeMode\":\"{_sent}\"}}", "timeMode is not utc or local" },
        { "an empty name", "recurring/pause", "{\"name\":\"\"}", "name" },
        { "a blank name", "recurring/pause", "{\"name\":\"   \"}", "name" },
        { "a name with a control character", "recurring/trigger", $"{{\"name\":\"{_sent}\\u0001\"}}", "name" },
        { "a name too long", "recurring/resume", $"{{\"name\":\"{string.Concat(Enumerable.Repeat(_sent, 30))}\"}}", "name" },
        { "a lone surrogate", "recurring/pause", $"{{\"name\":\"{_sent}\\ud800\"}}", "name" },
        { "a queue too long", "queues/pause", $"{{\"queue\":\"{string.Concat(Enumerable.Repeat(_sent, 30))}\"}}", "queue" },
        { "a job name with a control character", "dead-letters/requeue", $"{{\"name\":\"{_sent}\\n\"}}", "name" },
        { "an empty tag", "dead-letters/requeue", "{\"tag\":\"\"}", "tag" },
        { "a tag too long", "dead-letters/requeue", $"{{\"tag\":\"{string.Concat(Enumerable.Repeat(_sent, 40))}\"}}", "tag" },
        { "a time that is not a time", "dead-letters/requeue", $"{{\"deadLetteredFrom\":\"{_sent}\"}}", "deadLetteredFrom" },
        { "a time without its offset", "dead-letters/requeue", "{\"deadLetteredBefore\":\"2031-07-04T09:50:00\"}", "deadLetteredBefore" },
        { "a date only", "dead-letters/requeue", "{\"deadLetteredFrom\":\"2031-07-04\"}", "deadLetteredFrom" },
        { "a reversed range", "dead-letters/requeue", "{\"deadLetteredFrom\":\"2031-07-04T10:00:00Z\",\"deadLetteredBefore\":\"2031-07-04T09:00:00Z\"}", "deadLetteredBefore" },
        { "an empty range", "dead-letters/requeue", "{\"deadLetteredFrom\":\"2031-07-04T10:00:00Z\",\"deadLetteredBefore\":\"2031-07-04T11:00:00+01:00\"}", "deadLetteredBefore" },
        { "a schedule with a control character", "recurring/edit", $"{{\"name\":\"n\",\"schedule\":\"0 4 * * *\\u0007{_sent}\",\"timeMode\":\"utc\"}}", "schedule" },
        { "a zone with a control character", "recurring/edit", $"{{\"name\":\"n\",\"schedule\":\"0 4 * * *\",\"timeMode\":\"local\",\"timeZone\":\"{_sent}\\u001b\"}}", "timeZone" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    [Trait("Req", "INV-301")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    public async Task ABodyTheActionCannotUse_Is400NamingWhatIsWrong_WithoutQuotingIt_AndChangesNothing(
        string refused, string action, string body, string names)
    {
        await using var app = await StartAsync();
        await DashboardAccessTests.SampleBodiesAsync(app.App);
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (status, detail) = await PostAsync(app, $"{_path}/api/{action}", JsonBody(body), _operator);

        status.Should().Be(HttpStatusCode.BadRequest, refused);
        detail.Should().Contain(names, refused);
        detail.Should().NotContain(_sent, "the answer never quotes what was sent ({0})", refused);
        detail.Should().NotContain("2031-07-04", "the answer never quotes what was sent ({0})", refused);
        detail.Should().NotMatchRegex(@"[\u0000-\u001f]", "no control character reaches the page ({0})", refused);
        await snapshot.ShouldBeUnchangedAsync(app.Memory, $"{refused} changes nothing");
    }

    // ---- A node without the client or the worker, a node that is not running, a store that fails, a host that stops ----

    [Fact]
    [Trait("Req", "INV-309")]
    public async Task OnANodeWithNeitherTheClientNorTheWorker_EveryActionIsPerformedThroughTheStore_AndTheReadsAnswer200()
    {
        // The recurring job's type is registered, as a trigger needs it, but neither AddClient nor AddWorker is called.
        await using var app = await StartAsync(b => b.AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>());
        app.App.App.Services.GetService<IJobClient>().Should().BeNull("the node registers no client");
        app.App.App.Services.GetService<IQueueManager>().Should().BeNull();
        app.App.App.Services.GetService<IRecurringJobManager>().Should().BeNull();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var letter = (await app.Memory.QueryJobsAsync(new JobQuery(state: JobState.DeadLettered), new JobIndexPage(10), Ct)).Should().ContainSingle().Subject.Id;

        foreach (var (path, body) in bodies)
        {
            (await PostAsync(app, path, JsonBody(body), _operator)).Status.Should().Be(DashboardAccessTests.Performed(path), path);
        }

        (await app.Memory.GetJobAsync(letter, Ct))!.State.Should().Be(JobState.Enqueued, "the dead letter was requeued");
        var recurring = (await app.Memory.GetRecurringJobsAsync(Ct)).Should().ContainSingle(j => j.Name == "sample-recurring").Subject;
        (recurring.Schedule, recurring.State).Should().Be(("0 4 * * *", RecurringJobState.Active), "it was paused, resumed and its schedule edited");
        (await app.Memory.AllOccurrencesAsync("sample-recurring", Ct)).Should().ContainSingle("the trigger created an occurrence");
        (await app.Memory.GetProcessingControlsAsync(Ct)).Queues.Should().NotContain(q => q.Name == "sample-queue" && q.IsPaused, "it was paused and resumed");
        foreach (var read in new[] { "recurring", "queues", "jobs?state=deadLettered" })
        {
            (await GetAsync(app, read)).Status.Should().Be(HttpStatusCode.OK, read);
        }

        app.App.Logged("DashboardActionPerformed").Should().HaveCount(bodies.Count);
        app.App.Logged("DashboardActionRejected").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    public async Task WhileTheNodeIsNotRunning_EveryActionAndRead_Is503()
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var reads = app.Store.RecurringReads;
        app.App.App.Services.GetRequiredService<NodeStore>().StartFailed();

        foreach (var (path, body) in bodies)
        {
            (await PostAsync(app, path, JsonBody(body), _operator)).Should().Be((HttpStatusCode.ServiceUnavailable, "The Bellhop node is not running."), path);
        }

        foreach (var read in new[] { "recurring", "queues" })
        {
            (await GetAsync(app, read)).Should().Be((HttpStatusCode.ServiceUnavailable, "The Bellhop node is not running."), read);
        }

        app.Store.RecurringReads.Should().Be(reads, "nothing reached the store");
    }

    /// <summary>Each action with the store failure that makes it fail part-way.</summary>
    public static TheoryData<string> StoreFailures =>
        ["recurring/trigger", "recurring/pause", "recurring/resume", "recurring/edit", "dead-letters/requeue", "queues/pause", "queues/resume", "store/reset/acknowledge"];

    [Theory]
    [MemberData(nameof(StoreFailures))]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    public async Task AStoreFailureDuringAnAction_Is503WithTheFixedText_AndTheExceptionGoesOnlyToTheLog(string action)
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        switch (action)
        {
            case "dead-letters/requeue":
                app.Store.DeadLetterQueryFailure = failure;
                break;
            case "queues/pause" or "queues/resume":
                app.Store.ControlFailure = failure;
                break;
            case "store/reset/acknowledge":
                ResetRecordingStore.Of(app.App).Failure = failure;
                break;
            default:
                app.Store.RecurringReadFailure = failure;
                break;
        }

        var (status, detail) = await PostAsync(app, $"{_path}/api/{action}", JsonBody(bodies[$"{_path}/api/{action}"]), _operator);

        (status, detail).Should().Be((HttpStatusCode.ServiceUnavailable, _failed));
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Level, failed.Exception).Should().Be((3014, LogLevel.Warning, (Exception?)failure));
        failed.Value("Principal").Should().Be(_audited, "the principal is quoted in the audit log, as the target is");
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    public async Task ABulkRequeueThatTheStoreRefusesPartWay_Is503MayOrMayNotHaveBeenMade_NotANothingChangedRefusal()
    {
        await using var app = await StartAsync();
        var first = await OperateApiChecks.DeadLetterAsync(app.Memory, "part-way", "default");
        var second = await OperateApiChecks.DeadLetterAsync(app.Memory, "part-way", "default");
        var refusal = new NotSupportedException("This store cannot requeue that job.");
        var requeues = 0;
        app.Store.BeforeRequeue = _ =>
        {
            if (Interlocked.Increment(ref requeues) == 2)
            {
                app.Store.RequeueFailure = refusal;
            }
        };

        var (status, detail) = await PostAsync(app, $"{_path}/api/dead-letters/requeue", JsonBody(OperateApiChecks.Body(("name", "part-way"))), _operator);

        (status, detail).Should().Be((HttpStatusCode.ServiceUnavailable, _failed), "one job was requeued before the store refused the next");
        var states = new[] { (await app.Memory.GetJobAsync(first, Ct))!.State, (await app.Memory.GetJobAsync(second, Ct))!.State };
        states.Should().BeEquivalentTo([JobState.Enqueued, JobState.DeadLettered]);
        app.App.Logged("DashboardActionFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(refusal);
        app.App.Logged("DashboardActionRejected").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    public async Task AnActionUnderwayWhenTheHostStartsStopping_Is503TheHostIsStopping()
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Store.HoldClock = hold.Task;
        try
        {
            // A new schedule runs from now, so the edit reads the store's clock, where it waits.
            var held = app.Store.HeldClockReads;
            var edit = PostAsync(app, $"{_path}/api/recurring/edit", JsonBody(bodies[$"{_path}/api/recurring/edit"]), _operator);
            await Eventually.Async(() => app.Store.HeldClockReads > held, "the edit waits for the store's clock");

            app.App.App.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

            // Bounded, so an action the stopping host does not end fails the test instead of hanging it.
            (await edit.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().Be((HttpStatusCode.ServiceUnavailable, "The host is stopping."));
        }
        finally
        {
            hold.TrySetResult();
        }

        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
        app.App.Logged("DashboardActionFailed").Should().ContainSingle("it may or may not have been made, so it is logged as failed")
            .Which.Exception.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    public async Task TriggeringAJobWhoseTypeThisNodeDoesNotRegister_Is409_AndCreatesNothing()
    {
        await using var app = await StartAsync();
        (await app.Memory.AddRecurringJobAsync(
            OperateApiChecks.Runtime("other-type", "0 * * * *", OverviewApp.Start.AddHours(1)) with { JobName = "not-registered-here" }, Ct)).Should().BeTrue();
        var snapshot = await StoreSnapshot.TakeAsync(app.Memory);

        var (status, detail) = await PostAsync(app, $"{_path}/api/recurring/trigger", JsonBody(OperateApiChecks.Body(("name", "other-type"))), _operator);

        (status, detail).Should().Be((HttpStatusCode.Conflict, DashboardRecurring.JobTypeNotRegistered));
        await snapshot.ShouldBeUnchangedAsync(app.Memory, "no occurrence is created");
    }

    // ---- The audit log ----

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "INV-301")]
    public async Task EveryAction_IsAuditedWithItsPrincipalActionAndTarget_AndNoLogEntryCarriesAPayload()
    {
        await using var app = await StartAsync();
        var payload = $"{{\"Email\":\"{_payloadCanary}@example.com\"}}";
        (await app.Memory.AddRecurringJobAsync(
            OperateApiChecks.Runtime("audited", "0 * * * *", OverviewApp.Start.AddHours(1)) with { Payload = payload }, Ct)).Should().BeTrue();
        (await app.Memory.AddRecurringJobAsync(OperateApiChecks.Code("audited-code", "0 3 * * *", OverviewApp.Start.AddDays(1)) with { Payload = payload }, Ct))
            .Should().BeTrue();
        await OperateApiChecks.DeadLetterAsync(app.Memory, "audited-letter", "default", payload: payload);
        ResetRecordingStore.Of(app.App).Record(DashboardAccessTests.SampleResetAt);
        var performed = new (string Action, string Body, string Audited, string Target)[]
        {
            ("recurring/trigger", OperateApiChecks.Body(("name", "audited")), "trigger recurring job", "recurring job \"audited\""),
            ("recurring/pause", OperateApiChecks.Body(("name", "audited")), "pause recurring job", "recurring job \"audited\""),
            ("recurring/resume", OperateApiChecks.Body(("name", "audited")), "resume recurring job", "recurring job \"audited\""),
            ("recurring/edit", OperateApiChecks.Body(("name", "audited"), ("schedule", "0 4 * * *"), ("timeMode", "utc")), "edit recurring job schedule", "recurring job \"audited\""),
            ("dead-letters/requeue", OperateApiChecks.Body(("name", "audited-letter"), ("deadLetteredFrom", "2026-11-10T08:00:00Z")),
                "requeue dead-lettered jobs", "the dead-lettered jobs with name \"audited-letter\", dead-lettered from 2026-11-10T08:00:00.0000000+00:00"),
            ("queues/pause", OperateApiChecks.Body(("queue", "audited-queue")), "pause queue", "queue \"audited-queue\""),
            ("queues/resume", OperateApiChecks.Body(("queue", "audited-queue")), "resume queue", "queue \"audited-queue\""),
            ("store/reset/acknowledge", OperateApiChecks.Body(("resetAt", DashboardAccessTests.SampleResetAtText)), "acknowledge store reset",
                "2026-11-10T08:30:00.1234560+00:00"),
        };

        foreach (var (action, body, _, _) in performed)
        {
            (await PostAsync(app, $"{_path}/api/{action}", JsonBody(body), _operator)).Status.Should().Be(HttpStatusCode.OK, action);
        }

        (await PostAsync(app, $"{_path}/api/recurring/edit", JsonBody(OperateApiChecks.Body(("name", "audited-code"), ("schedule", "0 4 * * *"), ("timeMode", "utc"))), _operator))
            .Status.Should().Be(HttpStatusCode.Conflict);
        (await PostAsync(app, $"{_path}/api/recurring/pause", JsonBody(OperateApiChecks.Body(("name", "not-stored"))), _operator)).Status.Should().Be(HttpStatusCode.NotFound);
        app.Store.ControlFailure = new InvalidOperationException("The store failed.");
        (await PostAsync(app, $"{_path}/api/queues/pause", JsonBody(OperateApiChecks.Body(("queue", "audited-queue"))), _operator)).Status
            .Should().Be(HttpStatusCode.ServiceUnavailable);

        var done = app.App.Logged("DashboardActionPerformed");
        done.Select(e => (e.EventId.Id, e.Level)).Should().AllBeEquivalentTo((3012, LogLevel.Information));
        done.Select(e => (e.Value("Principal"), e.Value("Action"), e.Value("Target")))
            .Should().Equal(performed.Select(p => ((object?)_audited, (object?)p.Audited, (object?)p.Target)));
        done.Select(e => e.Value("Result")).Should().Equal(
            "occurrence 1 Started", "paused", "resumed", "schedule edited",
            "requeued 1, skipped 0 whose state changed and 0 whose unique key is held", "paused", "resumed", "acknowledged");
        app.App.Logged("DashboardActionRejected").Select(e => (e.EventId.Id, e.Level, e.Value("Principal"), e.Value("Action"), e.Value("Target"), e.Value("Rejection")))
            .Should().Equal(
                (3013, LogLevel.Information, (object?)_audited, (object?)"edit recurring job schedule", (object?)"recurring job \"audited-code\"", (object?)"DefinedInCode"),
                (3013, LogLevel.Information, _audited, "pause recurring job", "recurring job \"not-stored\"", "NotFound"));
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Value("Principal"), failed.Value("Action"), failed.Value("Target"))
            .Should().Be((3014, (object?)_audited, (object?)"pause queue", (object?)"queue \"audited-queue\""));

        app.App.Logs.Entries.Should().NotBeEmpty().And.AllSatisfy(e =>
        {
            e.Message.Should().NotContain(_payloadCanary, "no log entry carries a payload ({0})", e.EventId.Name);
            (e.State ?? new Dictionary<string, object?>()).Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))
                .Should().NotContain(v => v != null && v.Contains(_payloadCanary, StringComparison.Ordinal), e.EventId.Name);
        });
    }

    // ---- The OpenAPI document ----

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task EachStatusAnActionAnswers_IsDocumentedForIt_AndEachRefusalIsAProblem()
    {
        await using var app = await StartAsync();
        var bodies = await DashboardAccessTests.SampleBodiesAsync(app.App);
        (await app.Memory.AddRecurringJobAsync(OperateApiChecks.Code("defined-in-code", "0 3 * * *", OverviewApp.Start.AddDays(1)), Ct)).Should().BeTrue();
        (await app.Memory.AddRecurringJobAsync(
            OperateApiChecks.Runtime("other-type", "0 * * * *", OverviewApp.Start.AddHours(1)) with { JobName = "not-registered-here" }, Ct)).Should().BeTrue();
        var document = await Json.ReadAsync(await app.App.GetAsync(_path + "/api/openapi.json", OperateApi.Viewer));
        var problem = document.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        var required = problem.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToList();
        var properties = problem.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        var answered = new List<(string Path, HttpStatusCode Status)>();

        foreach (var (path, body) in bodies)
        {
            await ShouldBeDocumentedAsync(path, JsonBody(body), _operator, DashboardAccessTests.Performed(path));
            await ShouldBeDocumentedAsync(path, JsonBody("[]"), _operator, HttpStatusCode.BadRequest);
            await ShouldBeDocumentedAsync(path, JsonBody(body), Principal.Anonymous, HttpStatusCode.Unauthorized);
            await ShouldBeDocumentedAsync(path, JsonBody(body), OperateApi.Viewer, HttpStatusCode.Forbidden);
            await ShouldBeDocumentedAsync(path, JsonBody(Padded(body, TooLarge(path))), _operator, HttpStatusCode.RequestEntityTooLarge);
            await ShouldBeDocumentedAsync(path, new StringContent(body, Encoding.UTF8, "text/plain"), _operator, HttpStatusCode.UnsupportedMediaType);
            if (path.Contains("/recurring/", StringComparison.Ordinal))
            {
                var unknown = JsonSerializer.Deserialize<Dictionary<string, string?>>(body)!;
                unknown["name"] = "not-stored";
                await ShouldBeDocumentedAsync(path, JsonBody(JsonSerializer.Serialize(unknown)), _operator, HttpStatusCode.NotFound);
            }
        }

        await ShouldBeDocumentedAsync(
            $"{_path}/api/recurring/edit",
            JsonBody(OperateApiChecks.Body(("name", "defined-in-code"), ("schedule", "0 4 * * *"), ("timeMode", "utc"))),
            _operator,
            HttpStatusCode.Conflict);
        await ShouldBeDocumentedAsync($"{_path}/api/recurring/trigger", JsonBody(OperateApiChecks.Body(("name", "other-type"))), _operator, HttpStatusCode.Conflict);
        app.Store.RecurringReadFailure = new InvalidOperationException("The store is down.");
        app.Store.DeadLetterQueryFailure = new InvalidOperationException("The store is down.");
        app.Store.ControlFailure = new InvalidOperationException("The store is down.");
        app.Store.CreateFailure = new InvalidOperationException("The store is down.");
        app.Store.IndexQueryFailure = new InvalidOperationException("The store is down.");
        ResetRecordingStore.Of(app.App).Failure = new InvalidOperationException("The store is down.");
        // None of these failures reaches a notification test or a key's revocation, which read and write nothing else.
        foreach (var (path, body) in bodies.Where(b => !b.Key.EndsWith(DashboardAccessTests.NotificationTest, StringComparison.Ordinal)
            && !b.Key.EndsWith(DashboardAccessTests.KeyRevoke, StringComparison.Ordinal)))
        {
            await ShouldBeDocumentedAsync(path, JsonBody(body), _operator, HttpStatusCode.ServiceUnavailable);
        }

        answered.Select(a => a.Status).Distinct().Should().HaveCount(10, "every status the actions answer is in the run");

        async Task ShouldBeDocumentedAsync(string path, HttpContent content, Principal principal, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            principal.Apply(request);
            using var response = await app.App.Client.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(status, "{0} answered {1}", path, text);
            answered.Add((path, status));
            var responses = document.GetProperty("paths").GetProperty(path[(_path + "/api").Length..]).GetProperty("post").GetProperty("responses");
            responses.TryGetProperty(((int)status).ToString(CultureInfo.InvariantCulture), out _)
                .Should().BeTrue("{0} documents the {1} it answers", path, (int)status);
            if (status is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.Unauthorized)
            {
                return;
            }

            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json", path);
            using var body = JsonDocument.Parse(text);
            body.RootElement.EnumerateObject().Select(p => p.Name).Should().Contain(required, path).And.BeSubsetOf(properties, path);
        }
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-310")]
    public async Task ATriggerWhoseOccurrenceThisDashboardHasNoNameFor_Answers500_AsTheDocumentSays()
    {
        // Registered before AddBellhop, so the dashboard acts through it, as through any replaced manager.
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(_path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            b => b.AddClient(),
            (s, _) => s.AddSingleton<IRecurringJobManager>(new NewerOccurrenceManager()),
            recordingStore: false);
        await app.StartAsync();
        var document = await Json.ReadAsync(await app.GetAsync(_path + "/api/openapi.json", OperateApi.Viewer));

        var (status, detail) = await PostAsync(app, $"{_path}/api/recurring/trigger", JsonBody(OperateApiChecks.Body(("name", "any"))), _operator);

        (status, detail).Should().Be((HttpStatusCode.InternalServerError, "The dashboard could not show what the store returned; see the server's log."));
        document.GetProperty("paths").GetProperty("/recurring/trigger").GetProperty("post").GetProperty("responses").TryGetProperty("500", out _)
            .Should().BeTrue("the trigger answers 500 for an occurrence state or skip reason from a newer version, so it documents it");
    }

    /// <summary>A manager whose trigger answers with an occurrence state no version of Bellhop has, as a newer one could.</summary>
    private sealed class NewerOccurrenceManager : IRecurringJobManager
    {
        public Task<RecurringOccurrence> TriggerAsync(string name, object? job = null, CancellationToken ct = default) =>
            Task.FromResult(new RecurringOccurrence
            {
                Id = 1,
                RecurringJobName = name,
                State = (RecurringOccurrenceState)99,
                ScheduledFor = OverviewApp.Start,
            });

        public Task AddAsync<TJob>(string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => throw new NotSupportedException();

        public Task<bool> AddOrUpdateAsync<TJob>(string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => throw new NotSupportedException();

        public Task<bool> RemoveAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> PauseAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> ResumeAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RecurringJobRecord>> ListAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ---- Helpers ----

    /// <summary>An app protected by a view and an operate policy, on a fake clock and an observed in-memory store.</summary>
    private static Task<OverviewApp> StartAsync(Action<BellhopBuilder>? bellhop = null) => OverviewApp.StartAsync(
        bellhop ?? DashboardAccessTests.SampleJobs,
        protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
        environment: "Production",
        wrapStore: store => new ResetRecordingStore(store));

    private static StringContent JsonBody(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>Sent without a Content-Length, as a chunked body.</summary>
    private static StreamContent Chunked(string body)
    {
        var content = new StreamContent(new UnseekableStream(Encoding.UTF8.GetBytes(body)));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        return content;
    }

    /// <summary>The JSON body with whitespace after it, so it is exactly <paramref name="bytes"/> long and still reads the same.</summary>
    private static string Padded(string body, int bytes) => body + new string(' ', bytes - Encoding.UTF8.GetByteCount(body));

    // A launch takes the default payload hard limit plus 16 KiB; every other action 16 KiB.
    private static int TooLarge(string path) =>
        (path.EndsWith(DashboardAccessTests.Launch, StringComparison.Ordinal) ? (1024 * 1024) + (16 * 1024) : 16 * 1024) + 1;

    private static Task<(HttpStatusCode Status, string Detail)> PostAsync(
        OverviewApp app, string path, HttpContent content, Principal principal, params (string Name, string? Value)[] headers) =>
        PostAsync(app.App, path, content, principal, headers);

    private static async Task<(HttpStatusCode Status, string Detail)> PostAsync(
        TestApp app, string path, HttpContent content, Principal principal, params (string Name, string? Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        principal.Apply(request);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await app.Client.SendAsync(request, Ct);
        return (response.StatusCode, await DetailAsync(response));
    }

    private static async Task<(HttpStatusCode Status, string Detail)> GetAsync(OverviewApp app, string relative)
    {
        using var response = await app.App.GetAsync($"{_path}/api/{relative}", OperateApi.Viewer);
        return (response.StatusCode, await DetailAsync(response));
    }

    /// <summary>A problem's detail, or the whole body of any other answer.</summary>
    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json")
        {
            return text;
        }

        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    /// <summary>A body whose length the client cannot know, so it is sent chunked.</summary>
    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
