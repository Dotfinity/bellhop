using System.Net;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The dashboard never shows the value of a header an HTTP job marks sensitive: not on its page, not in the jobs list, the
/// dead letters or the job's detail, its payload or its kept response, whether the job ran here or was stored by anyone;
/// a payload it cannot read to mask is not shown. The values of unmarked headers still show. Every response is also
/// scanned for the value, which is one of the suite's canary secrets.
/// </summary>
public sealed class DashboardHttpJobTests
{
    private const string Canary = SecretScan.CanaryHeaderValue;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-405")]
    [Trait("Req", "NFR-41")]
    public async Task AJobRunRetriedAndDeadLettered_NeverShowsItsSensitiveHeaderValue_OnAnyPageOrApiResponse_ButShowsItsOtherHeaders()
    {
        var store = new InMemoryJobStore(TimeProvider.System);
        var transport = new RecordingHttpHandler
        {
            Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.ServiceUnavailable, "busy", ("X-Session", Canary), ("Set-Cookie", $"sid={Canary}")),
        };
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b =>
            {
                b.UseStore(store).AddWorker().AddHttpJobs().Configure(o =>
                {
                    o.DestinationAllowlist = ["api.example.com"];
                    o.PollInterval = TimeSpan.FromMilliseconds(100);
                });
                b.Services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
            },
            recordingStore: false);
        await app.StartAsync();
        var job = new HttpRequestJob
        {
            Url = new Uri("https://api.example.com/hooks"),
            Headers = new Dictionary<string, string> { ["X-Api-Key"] = Canary, ["X-Trace"] = "visible-trace" },
            SensitiveHeaders = ["X-Api-Key", "x-session"],
        };

        var id = (await app.App.Services.GetRequiredService<IJobClient>().EnqueueAsync(
            job, new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.Zero] }, Ct)).JobId;
        await Eventually.Async(() => store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()!.State == JobState.DeadLettered, "the job is dead-lettered");

        transport.Requests.Should().HaveCount(3).And.OnlyContain(r => r.Header("X-Api-Key") == Canary);
        var paths = DashboardAccessTests.Classify(app.DashboardEndpoints(), new Dictionary<string, string> { [DashboardJobs.IdParameter] = id.Value })
            .Where(e => e.Method == HttpMethod.Get && !e.Path.EndsWith("/api/events", StringComparison.Ordinal))
            .Select(e => e.Path)
            .Concat([
                $"{TestApp.Path}/api/jobs?state={JobStateText.ToText(JobState.DeadLettered)}",
                $"{TestApp.Path}/api/jobs?name={HttpRequestJob.JobName}",
            ])
            .ToList();
        paths.Should().Contain($"{TestApp.Path}/api/jobs/{id.Value}");
        foreach (var path in paths)
        {
            using var response = await app.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            body.Should().NotContain(Canary, path);
        }

        var detail = await DetailAsync(app, id);
        using var payload = JsonDocument.Parse(detail.GetProperty("payload").GetString()!);
        var headers = payload.RootElement.GetProperty("headers");
        (headers.GetProperty("X-Api-Key").GetString(), headers.GetProperty("X-Trace").GetString()).Should().Be(("***", "visible-trace"));
        var kept = detail.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("key").GetString() == HttpRequestJob.FailedResponseParameter);
        using var response503 = JsonDocument.Parse(kept.GetProperty("value").GetString()!);
        response503.RootElement.GetProperty("headers").GetProperty("X-Session").GetString().Should().Be("***");
        response503.RootElement.GetProperty("headers").GetProperty("Set-Cookie").GetString().Should().Be("***");
        app.Logs.Entries.Should().NotContain(e => e.Message.Contains(Canary, StringComparison.Ordinal), "nor does any log line");
    }

    public static TheoryData<string, bool> StoredPayloads => new()
    {
        { """{"url": "https://a.example/", "headers": {"X-Api-Key": "CANARY", "X-Trace": "shown"}, "sensitiveHeaders": ["X-Api-Key"]}""", true },
        { """{"URL": "https://a.example/", "Headers": {"x-api-key": "CANARY", "X-Trace": "shown"}, "SENSITIVEHEADERS": ["X-API-KEY"]}""", true },
        { """{"url": "https://a.example/", "headers": {"X-Trace": "shown"}, "headers": {"X-Api-Key": "CANARY"}, "sensitiveHeaders": ["X-Other"], "sensitiveHeaders": ["X-Api-Key"]}""", true },
        { """{"url": "https://a.example/", "headers": {"Authorization": "Bearer CANARY", "Cookie": "CANARY", "X-Trace": "shown"}}""", true },
        { """{"url": "https://a.example/", "headers": {"X-Api-Key": "CANARY", "X-Trace": "shown"}, "sensitiveHeaders": ["x-api-key"]}""", true },
        { "X-Api-Key: CANARY", false },
        { """["CANARY"]""", false },
        { """{"headers": "X-Api-Key: CANARY"}""", false },
        { """{"headers": {"X-Api-Key": "CANARY"}, "sensitiveHeaders": "X-Api-Key"}""", false },
        { """{"headers": {"X-Api-Key": "CANARY"}, "sensitiveHeaders": ["X-Api-Key"]""", false },
    };

    [Theory]
    [Trait("Req", "INV-405")]
    [MemberData(nameof(StoredPayloads))]
    public async Task APayloadStoredByAnyone_IsMaskedAtJsonLevel_OnANodeWithoutHttpJobs_OrNotShownWhenItCannotBeRead(string stored, bool readable)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), b => b.UseStore(store).AddClient(), recordingStore: false);
        await app.StartAsync();
        var id = (await ((IJobStore)store).CreateJobAsync(new NewJob(HttpRequestJob.JobName, stored.Replace("CANARY", Canary, StringComparison.Ordinal), "default"), "writer", Ct)).JobId;

        var payload = (await DetailAsync(app, id)).GetProperty("payload").GetString()!;
        using var list = await app.GetAsync($"{TestApp.Path}/api/jobs");

        payload.Should().NotContain(Canary);
        (await list.Content.ReadAsStringAsync(Ct)).Should().NotContain(Canary);
        if (readable)
        {
            payload.Should().Contain("***").And.Contain("shown", "the unmarked header's value still shows");
        }
        else
        {
            payload.Should().Be(HttpJobMasking.UnreadablePayload);
        }
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public async Task AnotherJobsPayload_IsShownAsStored()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), b => b.UseStore(store).AddClient(), recordingStore: false);
        await app.StartAsync();
        const string Stored = """{"headers": {"X-Api-Key": "plain"}, "sensitiveHeaders": ["X-Api-Key"]}""";
        var id = (await ((IJobStore)store).CreateJobAsync(new NewJob("PlainJob", Stored, "default"), "writer", Ct)).JobId;

        (await DetailAsync(app, id)).GetProperty("payload").GetString().Should().Be(Stored, "only an HTTP job's payload is read to mask it");
    }

    private static async Task<JsonElement> DetailAsync(TestApp app, JobId id)
    {
        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}
