using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Http;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>
/// An HTTP job whose stored URL carries user information, which only a payload written straight into the store can, never
/// shows it on the dashboard: its detail shows the URL with the user information masked, and no page or API response
/// holds it.
/// </summary>
public sealed class DashboardHttpJobUserInfoTests
{
    private const string _secret = "sekret-d45h";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-405")]
    public async Task AStoredUrlsUserInformation_IsMaskedInTheJobsDetail_AndShownOnNoPageOrApiResponse()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), b => b.UseStore(store).AddClient(), recordingStore: false);
        await app.StartAsync();
        var stored = $$$"""{"url": "https://ops:{{{_secret}}}@api.example.com/hooks?id=7", "headers": {"X-Trace": "shown"}}""";
        var id = (await ((IJobStore)store).CreateJobAsync(new NewJob(HttpRequestJob.JobName, stored, "default"), "writer", Ct)).JobId;

        using var detail = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var body = await detail.Content.ReadAsStringAsync(Ct);

        detail.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        using var payload = JsonDocument.Parse(document.RootElement.GetProperty("payload").GetString()!);
        payload.RootElement.GetProperty("url").GetString().Should().Be("https://***@api.example.com/hooks?id=7");
        payload.RootElement.GetProperty("headers").GetProperty("X-Trace").GetString().Should().Be("shown");
        await DashboardAccessTests.StoreSampleRecurringJobAsync(store);
        var paths = DashboardAccessTests.Classify(app.DashboardEndpoints(), new Dictionary<string, string> { [DashboardJobs.IdParameter] = id.Value })
            .Where(e => e.Method == HttpMethod.Get)
            .Select(e => e.Path)
            .Append($"{TestApp.Path}/api/jobs?name={HttpRequestJob.JobName}")
            .ToList();
        paths.Should().Contain($"{TestApp.Path}/api/jobs/{id.Value}/events");
        foreach (var path in paths)
        {
            (await app.ShownAsync(path)).Should().NotContain(_secret, path);
        }
    }
}
