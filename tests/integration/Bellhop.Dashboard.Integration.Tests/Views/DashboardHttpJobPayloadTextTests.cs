using System.Net;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>
/// An HTTP job's masked payload reads on the dashboard as written, a JSON body's quotes and letters outside ASCII
/// included, while the API response that carries it stays valid JSON that escapes markup for its own context.
/// </summary>
public sealed class DashboardHttpJobPayloadTextTests
{
    private const string _body = """{"name": "Zoë", "note": "<script>alert(1)</script>"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-405")]
    public async Task AJsonBody_IsShownAsWrittenInTheJobsDetail_AndTheApiResponseIsValidJson()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b => b.UseStore(store).AddClient().AddHttpJobs().Configure(o => o.DestinationAllowlist = ["api.example.com"]),
            recordingStore: false);
        await app.StartAsync();
        var job = new HttpRequestJob { Url = new Uri("https://api.example.com/orders"), Method = "POST", Body = _body, ContentType = "application/json" };
        var id = (await app.App.Services.GetRequiredService<IJobClient>().EnqueueAsync(job, ct: Ct)).JobId;

        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var detail = JsonDocument.Parse(text);
        var payload = detail.RootElement.GetProperty("payload").GetString()!;
        payload.Should().Contain(@"\""name\"": \""Zoë\""").And.Contain("<script>alert(1)</script>");
        using var shown = JsonDocument.Parse(payload);
        shown.RootElement.GetProperty("body").GetString().Should().Be(_body);
        text.Should().NotContain("<script>", "the API response escapes markup itself");
    }
}
