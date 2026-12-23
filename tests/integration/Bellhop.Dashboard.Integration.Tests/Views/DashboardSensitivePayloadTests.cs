using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>
/// The dashboard never shows a payload's [Sensitive] values: its job detail shows the mask in their place, and the
/// values appear in no page or JSON API response, nor in the detail's failure, parameters, progress or log. The type is
/// known from the dashboard node's registrations, by name or alias; a name it does not register is shown as stored, as
/// is the payload of a type with nothing marked. A payload it cannot read to mask is not shown. A worker node and the
/// dashboard's node share one in-memory store; every response is also scanned for the suite's canaries.
/// </summary>
public sealed class DashboardSensitivePayloadTests
{
    private const string _key = "dash-key-8e2f\"<k>&";
    private const string _password = "dash-pw-c41d07";
    private const long _account = 50413872299;

    private const string _unreadable = "(not shown: a payload with [Sensitive] members that could not be read to mask them)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Secrets => [_key, _password, _account.ToString(CultureInfo.InvariantCulture)];

    private static string StoredPayload => JsonSerializer.Serialize(new SensitiveJob("stored", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password)));

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "NFR-41")]
    public async Task AJobWithSensitiveMembers_RunAndDeadLettered_ShowsTheMaskInItsPayload_AndItsValuesOnNoPageOrApiResponse()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new SensitiveScript().On("dashboard", async (received, ctx, injected, _) =>
        {
            var job = (SensitiveJob)received;
            var refused = new InvalidOperationException($"the key {job.ApiKey} was refused for {job.Login.User}");
            var progress = $"sending with {job.Login.Password}";
            SensitiveLines.Payload(ctx.Logger, job);
            SensitiveLines.Text(injected, job.ApiKey);
            SensitiveLines.Number(ctx.Logger, job.AccountNumber);
            await ctx.ReportProgressAsync(0.5, progress);
            throw refused;
        });
        await using var app = await DashboardAsync(store);
        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSensitiveJobs(script));
        var enqueued = new SensitiveJob("dashboard", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password));

        var id = (await worker.Client.EnqueueAsync(enqueued, new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        await Eventually.Async(() => State(store, id) == JobState.DeadLettered, "the job is dead-lettered", () => worker.Clock.Advance(worker.PollInterval));

        script.Received["dashboard"].Should().Equal([enqueued], "the handler receives the payload as enqueued");
        await DashboardAccessTests.StoreSampleRecurringJobAsync(store);
        var paths = DashboardAccessTests.Classify(app.DashboardEndpoints(), new Dictionary<string, string> { [DashboardJobs.IdParameter] = id.Value })
            .Where(e => e.Method == HttpMethod.Get)
            .Select(e => e.Path)
            .Concat([
                $"{TestApp.Path}/api/jobs?state=deadLettered",
                $"{TestApp.Path}/api/jobs?name={SensitiveJob.StoredName}",
            ])
            .ToList();
        paths.Should().Contain([$"{TestApp.Path}/api/jobs/{id.Value}", $"{TestApp.Path}/api/jobs/{id.Value}/events"]);
        foreach (var path in paths)
        {
            SecretScan.Find(ResponseTexts.Of(await app.ShownAsync(path)), Secrets).Should().BeEmpty("GET {0} shows no [Sensitive] value", path);
        }

        await using (var stream = await app.OpenStreamAsync())
        {
            SecretScan.Find(ResponseTexts.Of((await stream.NextOverviewAsync()).GetRawText()), Secrets).Should().BeEmpty("nor does the live stream");
        }

        var detail = await DetailAsync(app, id);
        using (var payload = JsonDocument.Parse(detail.GetProperty("payload").GetString()!))
        {
            var root = payload.RootElement;
            (root.GetProperty("Label").GetString(), root.GetProperty("Name").GetString(), root.GetProperty("ApiKey").GetString(), root.GetProperty("AccountNumber").GetString())
                .Should().Be(("dashboard", "visible-name", "***", "***"));
            (root.GetProperty("Login").GetProperty("User").GetString(), root.GetProperty("Login").GetProperty("Password").GetString()).Should().Be(("visible-user", "***"));
        }

        var failure = detail.GetProperty("attempts").EnumerateArray().Single().GetProperty("failure");
        failure.GetProperty("message").GetString().Should().Be("the key *** was refused for visible-user");
        detail.GetProperty("progress").GetProperty("message").GetString().Should().Be("sending with ***");
        detail.GetProperty("log").GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("message").GetString()).Should().Equal(
            "running SensitiveJob { Label = dashboard, Name = visible-name, ApiKey = ***, AccountNumber = ***, Login = SensitiveLogin { User = visible-user, Password = *** } }",
            "value ***",
            "number ***");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    public async Task TheDetailsParametersFailureProgressAndLog_StoredHoldingTheValues_ShowTheMaskInTheirPlace_AndKeepTheRestOfTheirText()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store);
        var escapedKey = JsonEncodedText.Encode(_key).ToString();
        var parameters = new Dictionary<string, string>
        {
            ["note"] = $"\"for {_password}\"",
            ["copy"] = $"{{\"key\":\"{escapedKey}\",\"account\":{_account}}}",
        };
        var id = (await store.CreateJobAsync(new NewJob(SensitiveJob.StoredName, StoredPayload, "default", maxAttempts: 1, parameters: parameters), "client", Ct)).JobId;
        var lease = (await store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromMinutes(1), Ct)).Claimed!.LeaseToken;
        JobLogLine[] lines =
        [
            new()
            {
                At = JobNode.Start,
                Level = LogLevel.Information,
                Category = "Billing.Charge",
                Message = $"charging {_account} with {_key}",
                Properties = [new("Account", _account.ToString(CultureInfo.InvariantCulture)), new("Key", _key), new("Note", null)],
                Attempt = 1,
            },
            new()
            {
                At = JobNode.Start,
                Level = LogLevel.Error,
                Category = "Billing.Charge",
                Message = "the charge failed",
                Exception = $"System.InvalidOperationException: {_password} expired\n   at Billing.Charge({escapedKey})",
                Attempt = 1,
            },
        ];
        (await store.AppendJobLogAsync(id, lease, new JobLogAppend { Lines = lines, Limit = 1024 * 1024 }, Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(id, lease, 0.25, $"key {_key} sent", Ct)).Should().BeTrue();
        var failure = new JobFailure("System.InvalidOperationException", $"refused {_key} for visible-user", $"   at Billing.Pay({_account}, \"{_password}\")");
        (await store.EndRunAsync(id, lease, "node-a", RunOutcome.Failed(failure, null, JobTransitionReason.Failed), Ct)).Should().NotBeNull();

        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{id.Value}");
        var body = await response.Content.ReadAsStringAsync(Ct);

        SecretScan.Find(ResponseTexts.Of(body), [.. Secrets, escapedKey]).Should().BeEmpty("no text of the detail shows a [Sensitive] value");
        using var document = JsonDocument.Parse(body);
        var detail = document.RootElement;
        detail.GetProperty("parameters").EnumerateArray().Select(p => (p.GetProperty("key").GetString(), p.GetProperty("value").GetString())).Should().Equal(
            [("copy", "{\"key\":\"***\",\"account\":***}"), ("note", "\"for ***\"")], "a parameter's value is masked by the values' text, the key as the stored JSON escapes it too");
        var shownFailure = detail.GetProperty("attempts").EnumerateArray().Single().GetProperty("failure");
        (shownFailure.GetProperty("message").GetString(), shownFailure.GetProperty("stackTrace").GetString()).Should().Be(
            ("refused *** for visible-user", "   at Billing.Pay(***, \"***\")"));
        detail.GetProperty("progress").GetProperty("message").GetString().Should().Be("key *** sent");
        var shownLines = detail.GetProperty("log").GetProperty("lines").EnumerateArray().ToList();
        shownLines[0].GetProperty("message").GetString().Should().Be("charging *** with ***");
        shownLines[0].GetProperty("properties").EnumerateArray().Select(p => (p.GetProperty("key").GetString(), Text(p.GetProperty("value")))).Should().Equal(
            [("Account", "***"), ("Key", "***"), ("Note", null)], "property values are masked, keys and nulls kept");
        (shownLines[1].GetProperty("message").GetString(), shownLines[1].GetProperty("exception").GetString()).Should().Be(
            ("the charge failed", "System.InvalidOperationException: *** expired\n   at Billing.Charge(***)"));

        await using var stream = await app.OpenJobStreamAsync(id);
        var job = await stream.NextEventAsync("job");
        var log = await stream.NextEventAsync("log");
        SecretScan.Find(ResponseTexts.Of(job.GetRawText()) + ResponseTexts.Of(log.GetRawText()), [.. Secrets, escapedKey])
            .Should().BeEmpty("no text of the job's stream shows a [Sensitive] value");
        JobsApiChecks.ShouldBeTheDetailWithoutItsLog(job, detail);
        JobsApiChecks.ShouldBeTheLogFrom(log, detail, 0);
    }

    public static TheoryData<string, string, bool> StoredNames => new()
    {
        { "the type's name", SensitiveJob.StoredName, true },
        { "an alias of the type", SensitiveJob.Alias, true },
        { "a name this node does not register, so its type is unknown and the payload is shown as stored", "billing.unregistered-job", false },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [MemberData(nameof(StoredNames))]
    public async Task AStoredPayload_IsMaskedByTheTypeTheDashboardNodeRegistersForItsNameOrAlias_AndShownAsStoredUnderAnUnregisteredName(string what, string name, bool masked)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store);
        var stored = StoredPayload;
        var id = (await store.CreateJobAsync(new NewJob(name, stored, "default"), "client", Ct)).JobId;

        var payload = (await DetailAsync(app, id)).GetProperty("payload").GetString()!;

        if (masked)
        {
            SecretScan.Find(ResponseTexts.Of(payload), Secrets).Should().BeEmpty(what);
            payload.Should().Contain("\"ApiKey\":\"***\"", what).And.Contain("\"Password\":\"***\"").And.Contain("\"User\":\"visible-user\"");
        }
        else
        {
            payload.Should().Be(stored, what);
        }
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-317")]
    public async Task ABatchNamedAfterASensitiveValue_ShowsTheMaskInItsName_InTheDetailAndTheStream_WhileAnOpenJobsBatchShowsItsNameAsStored()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store);
        var name = $"export for {_key} and {_account}";
        var sensitive = (await store.CreateBatchAsync(new NewBatch(name, [new NewJob(SensitiveJob.StoredName, StoredPayload, "default")], []), "client", Ct)).Members[0].JobId;
        const string Open = """{"Label":"open","Name":"n","ApiKey":"open-key"}""";
        var open = (await store.CreateBatchAsync(new NewBatch("export for open-key", [new NewJob(nameof(OpenJob), Open, "default")], []), "client", Ct)).Members[0].JobId;

        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{sensitive.Value}");
        var body = await response.Content.ReadAsStringAsync(Ct);
        await using var stream = await app.OpenJobStreamAsync(sensitive);
        var job = await stream.NextEventAsync("job");

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        foreach (var (what, json) in new[] { ("detail", document.RootElement), ("stream's job event", job) })
        {
            json.GetProperty("batch").GetProperty("name").GetString().Should().Be("export for *** and ***", "the {0} masks the batch name by the job's values", what);
        }

        SecretScan.Find(ResponseTexts.Of(body) + ResponseTexts.Of(job.GetRawText()), [.. Secrets, JsonEncodedText.Encode(_key).ToString()])
            .Should().BeEmpty("no [Sensitive] value is shown in the batch's name");
        (await DetailAsync(app, open)).GetProperty("batch").GetProperty("name").GetString().Should().Be(
            "export for open-key", "a job of a type with nothing marked shows its batch's name as stored");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    public async Task AJobTypeWithNoSensitiveMember_ShowsItsPayloadExactlyAsStored()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store);
        const string Stored = "{ \"Label\" : \"open\",\"Name\":\"visible-name\", \"ApiKey\":\"open-key\",\"ApiKey\":\"again\" }";
        var id = (await store.CreateJobAsync(new NewJob(nameof(OpenJob), Stored, "default", parameters: new Dictionary<string, string> { ["note"] = "\"open-key\"" }), "client", Ct)).JobId;

        var detail = await DetailAsync(app, id);

        detail.GetProperty("payload").GetString().Should().Be(Stored, "nothing is marked, so the payload is shown byte for byte");
        detail.GetProperty("parameters").EnumerateArray().Single().GetProperty("value").GetString().Should().Be("\"open-key\"");
    }

    public static TheoryData<string, string, string> UnreadablePayloads => new()
    {
        { "a payload that is not JSON", SensitiveJob.StoredName, $"ApiKey={_key}" },
        { "a payload cut short", SensitiveJob.StoredName, $"{{\"ApiKey\":\"{_password}\"" },
        { "an alias's payload that is not JSON", SensitiveJob.Alias, $"key: {_password}" },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [MemberData(nameof(UnreadablePayloads))]
    public async Task AStoredPayloadThatIsNotValidJson_ForAMaskedType_ShowsTheNotice(string what, string name, string stored)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store);
        var id = (await store.CreateJobAsync(new NewJob(name, stored, "default"), "client", Ct)).JobId;
        var open = (await store.CreateJobAsync(new NewJob(nameof(OpenJob), stored, "default"), "client", Ct)).JobId;

        (await DetailAsync(app, id)).GetProperty("payload").GetString().Should().Be(_unreadable, what);
        (await DetailAsync(app, open)).GetProperty("payload").GetString().Should().Be(stored, "a type with nothing marked shows even a payload that is not JSON as stored");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    public async Task AJobTypeWhoseMetadataTheSerializerCannotGive_ShowsTheNotice_InsteadOfAPayloadThatMayHoldSensitiveValues()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store, b => b.Services.AddSingleton<IJobSerializer>(new SystemTextJsonJobSerializer(OpenJobContext.Default)));
        var sensitive = (await store.CreateJobAsync(new NewJob(SensitiveJob.StoredName, StoredPayload, "default"), "client", Ct)).JobId;
        const string Open = """{"Label":"open","Name":"n","ApiKey":"open-key"}""";
        var open = (await store.CreateJobAsync(new NewJob(nameof(OpenJob), Open, "default"), "client", Ct)).JobId;

        (await DetailAsync(app, sensitive)).GetProperty("payload").GetString().Should().Be(_unreadable, "the context does not include the type, so its members are unknown");
        (await DetailAsync(app, open)).GetProperty("payload").GetString().Should().Be(Open, "a type the context includes has nothing marked");
    }

    private static async Task<TestApp> DashboardAsync(InMemoryJobStore store, Action<BellhopBuilder>? configure = null)
    {
        var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b =>
            {
                b.UseStore(store).AddClient().AddSensitiveJobs(new SensitiveScript());
                configure?.Invoke(b);
            },
            recordingStore: false);
        await app.StartAsync();
        return app;
    }

    private static JobState State(InMemoryJobStore store, JobId id) => store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()!.State;

    private static async Task<JsonElement> DetailAsync(TestApp app, JobId id)
    {
        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetString();
}

[JsonSerializable(typeof(OpenJob))]
internal sealed partial class OpenJobContext : JsonSerializerContext;
