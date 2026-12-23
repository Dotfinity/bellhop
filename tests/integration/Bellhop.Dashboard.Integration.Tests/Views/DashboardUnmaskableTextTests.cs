using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>
/// A job whose payload may hold [Sensitive] values that cannot be told apart, because the payload is not JSON or the
/// serializer gives no metadata for its type, has every other text of its detail replaced by the notice: the parameters'
/// values, the failures' message and stack trace, the progress message and the log lines' message, property values and
/// exception. Null and empty texts stay as they are, and so does everything else the detail shows. A job of a type with
/// nothing marked, holding the same texts, shows them as stored. In-memory store, one dashboard node.
/// </summary>
public sealed class DashboardUnmaskableTextTests
{
    private const string _key = "unm-key-7c3a\"<k>&";
    private const string _password = "unm-pw-91fe04";
    private const long _account = 61728394051;

    private const string _unreadablePayload = "(not shown: a payload with [Sensitive] members that could not be read to mask them)";
    private const string _unmaskable = "(not shown: this job's payload has [Sensitive] members that could not be read, so this text cannot be masked)";

    private static readonly string[] _freeTextSections = ["parameters", "attempts", "progress", "log"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AccountText => _account.ToString(CultureInfo.InvariantCulture);

    private static string[] Secrets => [_key, _password, AccountText, JsonEncodedText.Encode(_key).ToString()];

    private static string JsonPayload => JsonSerializer.Serialize(new SensitiveJob("stored", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password)));

    private static string TextPayload => $"ApiKey={_key};Password={_password};Account={AccountText}";

    public static TheoryData<string, string, bool> UnmaskableJobs => new()
    {
        { "a payload that is not JSON, of a type with [Sensitive] members", TextPayload, false },
        { "a JSON payload of a type the serializer's context leaves out, so its members are unknown", JsonPayload, true },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "NFR-41")]
    [MemberData(nameof(UnmaskableJobs))]
    public async Task AJobWhoseSensitiveValuesCannotBeToldApart_ShowsTheNoticeInPlaceOfEachFreeText_AndKeepsNullsEmptiesAndTheRestOfTheDetail(
        string what, string payload, bool contextWithoutTheType)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store, contextWithoutTheType);
        var sensitive = await StoreWithTextsAsync(store, SensitiveJob.StoredName, payload);
        var open = await StoreWithTextsAsync(store, nameof(OpenJob), payload);

        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(sensitive.Value)}");
        var body = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        SecretScan.Find(ResponseTexts.Of(body), Secrets).Should().BeEmpty("no text of the detail can quote a value: {0}", what);
        var detail = JsonNode.Parse(body)!;
        detail["payload"]!.GetValue<string>().Should().Be(_unreadablePayload, what);

        detail["parameters"]!.AsArray().Select(p => (Text(p!["key"]), Text(p!["value"]))).Should().Equal(
            [("note", _unmaskable)], "the key is kept");
        var failure = detail["attempts"]!.AsArray().Single()!["failure"]!;
        (Text(failure["exceptionType"]), Text(failure["message"]), Text(failure["stackTrace"])).Should().Be(
            ("System.InvalidOperationException", _unmaskable, _unmaskable), "the exception's type is kept");
        Text(detail["progress"]!["message"]).Should().Be(_unmaskable);
        var lines = detail["log"]!["lines"]!.AsArray();
        (Text(lines[0]!["message"]), Text(lines[0]!["exception"])).Should().Be((_unmaskable, null), "a line without an exception keeps its null");
        lines[0]!["properties"]!.AsArray().Select(p => (Text(p!["key"]), Text(p!["value"]))).Should().Equal(
            [("Key", _unmaskable), ("Account", _unmaskable), ("Note", null), ("Blank", "")], "property keys, nulls and empties are kept");
        (Text(lines[1]!["message"]), Text(lines[1]!["exception"])).Should().Be((_unmaskable, _unmaskable));

        await using (var stream = await app.OpenJobStreamAsync(sensitive))
        {
            var job = await stream.NextEventAsync("job");
            var log = await stream.NextEventAsync("log");
            SecretScan.Find(ResponseTexts.Of(job.GetRawText()) + ResponseTexts.Of(log.GetRawText()), Secrets)
                .Should().BeEmpty("no text of the job's stream can quote a value: {0}", what);
            using var shownDetail = JsonDocument.Parse(body);
            JobsApiChecks.ShouldBeTheDetailWithoutItsLog(job, shownDetail.RootElement);
            JobsApiChecks.ShouldBeTheLogFrom(log, shownDetail.RootElement, 0);
            log.GetProperty("lines")[0].GetProperty("message").GetString().Should().Be(_unmaskable, "the stream's lines carry the notice too");
        }

        var shown = await DetailAsync(app, open);
        foreach (var section in _freeTextSections)
        {
            detail[section]!.ToJsonString().Should().Be(
                Withheld(shown[section]!).ToJsonString(),
                "{0} is the open job's, with only its non-empty texts replaced: keys, levels, categories, times, attempts and fractions are kept",
                section);
        }
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-317")]
    [MemberData(nameof(UnmaskableJobs))]
    public async Task ABatchsName_OfAJobWhoseSensitiveValuesCannotBeToldApart_IsReplacedByTheNotice_InTheDetailAndTheStream(
        string what, string payload, bool contextWithoutTheType)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store, contextWithoutTheType);
        var name = $"export for {_key}";
        var id = (await store.CreateBatchAsync(new NewBatch(name, [new NewJob(SensitiveJob.StoredName, payload, "default")], []), "client", Ct)).Members[0].JobId;

        var detail = await DetailAsync(app, id);
        await using var stream = await app.OpenJobStreamAsync(id);
        var job = await stream.NextEventAsync("job");

        Text(detail["batch"]!["name"]).Should().Be(_unmaskable, "the name could quote a value that cannot be told apart: {0}", what);
        job.GetProperty("batch").GetProperty("name").GetString().Should().Be(_unmaskable, "the stream too: {0}", what);
        (Text(detail["batch"]!["id"]), Text(detail["batch"]!["state"])).Should().Be((Text(detail["batchId"]), "open"), "the rest of the batch is shown");
        SecretScan.Find(ResponseTexts.Of(detail.ToJsonString()) + ResponseTexts.Of(job.GetRawText()), Secrets).Should().BeEmpty(what);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-309")]
    [MemberData(nameof(UnmaskableJobs))]
    public async Task AJobTypeWithNoSensitiveMember_HoldingTheSameTexts_ShowsThemAsStored(string what, string payload, bool contextWithoutTheType)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await DashboardAsync(store, contextWithoutTheType);
        var open = await StoreWithTextsAsync(store, nameof(OpenJob), payload);

        var detail = await DetailAsync(app, open);

        Text(detail["payload"]).Should().Be(payload, "nothing is marked: {0}", what);
        detail["parameters"]!.AsArray().Select(p => (Text(p!["key"]), Text(p!["value"]))).Should().Equal([("note", $"for {_password}")]);
        var failure = detail["attempts"]!.AsArray().Single()!["failure"]!;
        (Text(failure["message"]), Text(failure["stackTrace"])).Should().Be(($"refused {_key}", $"   at Billing.Pay({AccountText}, \"{_password}\")"));
        Text(detail["progress"]!["message"]).Should().Be($"key {_key} sent");
        var lines = detail["log"]!["lines"]!.AsArray();
        (Text(lines[0]!["message"]), Text(lines[0]!["exception"])).Should().Be(($"charging {AccountText} with {_key}", null));
        lines[0]!["properties"]!.AsArray().Select(p => (Text(p!["key"]), Text(p!["value"]))).Should().Equal(
            [("Key", _key), ("Account", AccountText), ("Note", null), ("Blank", "")]);
        (Text(lines[1]!["message"]), Text(lines[1]!["exception"])).Should().Be(
            ($"the charge failed for {_password}", $"System.InvalidOperationException: {_key} expired"));
    }

    /// <summary>
    /// Stores a job under <paramref name="name"/> holding the values in a parameter, a progress message, two log lines and
    /// the failure it is dead-lettered with, and an empty property value, a null one and a null exception.
    /// </summary>
    private static async Task<JobId> StoreWithTextsAsync(InMemoryJobStore store, string name, string payload)
    {
        var parameters = new Dictionary<string, string> { ["note"] = $"for {_password}" };
        var id = (await store.CreateJobAsync(new NewJob(name, payload, "default", maxAttempts: 1, parameters: parameters), "client", Ct)).JobId;
        var lease = (await store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromMinutes(1), Ct)).Claimed!.LeaseToken;
        JobLogLine[] lines =
        [
            new()
            {
                At = JobNode.Start,
                Level = LogLevel.Information,
                Category = "Billing.Charge",
                Message = $"charging {AccountText} with {_key}",
                Properties = [new("Key", _key), new("Account", AccountText), new("Note", null), new("Blank", "")],
                Attempt = 1,
            },
            new()
            {
                At = JobNode.Start.AddSeconds(1),
                Level = LogLevel.Error,
                Category = "Billing.Charge",
                Message = $"the charge failed for {_password}",
                Exception = $"System.InvalidOperationException: {_key} expired",
                Attempt = 1,
            },
        ];
        (await store.AppendJobLogAsync(id, lease, new JobLogAppend { Lines = lines, Limit = 1024 * 1024 }, Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(id, lease, 0.25, $"key {_key} sent", Ct)).Should().BeTrue();
        var failure = new JobFailure("System.InvalidOperationException", $"refused {_key}", $"   at Billing.Pay({AccountText}, \"{_password}\")");
        (await store.EndRunAsync(id, lease, "node-a", RunOutcome.Failed(failure, null, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        return id;
    }

    /// <summary>A copy of a section of the open job's detail with each non-empty free text replaced by the notice.</summary>
    private static JsonNode Withheld(JsonNode section)
    {
        var copy = section.DeepClone();
        foreach (var text in FreeTexts(copy))
        {
            if (text.Parent is JsonObject owner && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length > 0)
            {
                owner[text.GetPropertyName()] = _unmaskable;
            }
        }

        return copy;
    }

    private static List<JsonNode> FreeTexts(JsonNode section)
    {
        var found = new List<JsonNode>();
        Collect(section, found);
        return found;

        static void Collect(JsonNode? node, List<JsonNode> into)
        {
            switch (node)
            {
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Collect(item, into);
                    }

                    break;
                case JsonObject obj:
                    foreach (var (name, value) in obj)
                    {
                        var isText = name is "message" or "stackTrace" or "exception"
                            || (name == "value" && obj.ContainsKey("key"));
                        if (isText && value is not null)
                        {
                            into.Add(value);
                        }
                        else
                        {
                            Collect(value, into);
                        }
                    }

                    break;
            }
        }
    }

    private static async Task<TestApp> DashboardAsync(InMemoryJobStore store, bool contextWithoutTheType)
    {
        var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b =>
            {
                b.UseStore(store).AddClient().AddSensitiveJobs(new SensitiveScript());
                if (contextWithoutTheType)
                {
                    b.Services.AddSingleton<IJobSerializer>(new SystemTextJsonJobSerializer(OpenJobContext.Default));
                }
            },
            recordingStore: false);
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonNode> DetailAsync(TestApp app, JobId id)
    {
        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    private static string? Text(JsonNode? value) => value is null ? null : value.GetValue<string>();
}
