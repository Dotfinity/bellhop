using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Two dashboard nodes over one store launching jobs, as two nodes of a deployment share it: what either launches is
/// stored with its principal and listed on both, and a rejected launch on either is listed on neither. Shared by every
/// store's tests, so it uses only the dashboard's public surface: the nodes are open Development dashboards accepting
/// keys, whose anonymous requests operate, and that register neither the client nor the worker.
/// </summary>
internal static class LaunchNodeChecks
{
    private const string _path = "/jobs";
    private const string _keyHeader = "Bellhop-Api-Key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="store">The store; the second node opens it again (<see cref="ConformanceStore.OpenNodeAsync"/>).</param>
    public static async Task ALaunchOnEitherNode_IsStoredWithItsPrincipal_AndListedOnBoth_AndARejectedOneOnNeitherAsync(ConformanceStore store)
    {
        // In whole seconds, so no store's time resolution moves a launch's time.
        var start = await store.Store.GetUtcNowAsync(Ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(start.UtcTicks - (start.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero));
        await using var a = await StartAsync(store.Store, clock);
        await using var b = await StartAsync(await store.OpenNodeAsync(Ct), clock);
        var key = await CreateKeyAsync(a, "ci");
        var welcome = await OfferedAsync(a);
        (await OfferedAsync(b)).Should().Be(welcome);
        var day = clock.GetUtcNow().AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var launches = new (WebApplication Node, string? Key, string Mode, string LaunchedBy, JsonObject Extra)[]
        {
            (a, null, "now", "anonymous", []),
            (b, key, "schedule", "apikey:ci", new JsonObject { ["date"] = day, ["time"] = "09:00", ["timeZone"] = "Europe/Berlin" }),
            (b, null, "recurring", "anonymous", new JsonObject { ["name"] = "nightly-welcome", ["schedule"] = "0 3 * * *", ["timeMode"] = "utc" }),
            (a, key, "now", "apikey:ci", []),
        };
        var expected = new List<(string Kind, string? JobId, string? RecurringJobName, string LaunchedBy, DateTimeOffset LaunchedAt)>();

        foreach (var (node, apiKey, mode, launchedBy, extra) in launches)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            var body = new JsonObject { ["jobName"] = welcome, ["payload"] = new JsonObject { ["Email"] = "ana@example.com" }, ["mode"] = mode };
            foreach (var (name, value) in extra)
            {
                body[name] = value?.DeepClone();
            }

            var (status, text) = await SendAsync(node, HttpMethod.Post, "/api/launch", apiKey, body.ToJsonString());
            status.Should().Be(HttpStatusCode.OK, "launching with {0} as {1} answered {2}", mode, launchedBy, text);
            using var answer = JsonDocument.Parse(text);
            var jobId = answer.RootElement.GetProperty("jobId").GetString();
            var recurringName = answer.RootElement.GetProperty("recurringJobName").GetString();
            expected.Add((mode, jobId, recurringName, launchedBy, clock.GetUtcNow()));
            if (jobId is not null)
            {
                var job = (await store.Store.GetJobAsync(new JobId(jobId), Ct))!;
                job.State.Should().Be(mode == "now" ? JobState.Enqueued : JobState.Scheduled);
                job.Parameters[JobParameters.LaunchedByKey].Should().Be(JsonSerializer.Serialize(launchedBy), "the job carries who launched it");
            }
            else
            {
                (await store.Store.GetRecurringJobsAsync(Ct)).Should().ContainSingle(r => r.Name == recurringName)
                    .Which.Origin.Should().Be(RecurringJobOrigin.Runtime);
            }
        }

        expected.Reverse();
        (await ListAsync(a)).Should().Equal(expected, "A lists every launch, its own and B's, newest first");
        (await ListAsync(b)).Should().Equal(expected, "and so does B");

        var rejected = new JsonObject { ["jobName"] = "not-registered", ["payload"] = new JsonObject(), ["mode"] = "now" }.ToJsonString();
        (await SendAsync(a, HttpMethod.Post, "/api/launch", null, rejected)).Status.Should().Be(HttpStatusCode.BadRequest);
        (await SendAsync(b, HttpMethod.Post, "/api/launch", key, rejected)).Status.Should().Be(HttpStatusCode.BadRequest);
        (await ListAsync(a)).Should().Equal(expected, "a rejected launch is listed on neither node");
        (await ListAsync(b)).Should().Equal(expected);
    }

    private static async Task<WebApplication> StartAsync(IJobStore store, FakeTimeProvider clock)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        // Before AddBellhop, which only adds a clock when none is registered.
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b => b.UseStore(store).AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>());
        var app = builder.Build();
        app.UseRouting();
        app.MapBellhopDashboard(_path).RequireApiKey();
        await app.StartAsync(Ct);
        return app;
    }

    /// <summary>The one job type the node registers, as its launch page offers it.</summary>
    private static async Task<string> OfferedAsync(WebApplication node)
    {
        var (status, text) = await SendAsync(node, HttpMethod.Get, "/api/launch", null, null);
        status.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("jobTypes").EnumerateArray().Should().ContainSingle().Subject.GetProperty("name").GetString()!;
    }

    private static async Task<string> CreateKeyAsync(WebApplication node, string name)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = name, ["scope"] = "operate" });
        var (status, text) = await SendAsync(node, HttpMethod.Post, "/api/keys/create", null, body);
        status.Should().Be(HttpStatusCode.OK, "creating {0} answered {1}", name, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("key").GetString()!;
    }

    private static async Task<List<(string Kind, string? JobId, string? RecurringJobName, string LaunchedBy, DateTimeOffset LaunchedAt)>> ListAsync(WebApplication node)
    {
        var (status, text) = await SendAsync(node, HttpMethod.Get, "/api/launches", null, null);
        status.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return
        [
            .. document.RootElement.GetProperty("launches").EnumerateArray().Select(l => (
                l.GetProperty("kind").GetString()!,
                l.GetProperty("jobId").GetString(),
                l.GetProperty("recurringJobName").GetString(),
                l.GetProperty("launchedBy").GetString()!,
                l.GetProperty("launchedAt").GetDateTimeOffset())),
        ];
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(WebApplication node, HttpMethod method, string relative, string? key, string? body)
    {
        using var client = node.GetTestClient();
        using var request = new HttpRequestMessage(method, _path + relative);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(_keyHeader, key);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
