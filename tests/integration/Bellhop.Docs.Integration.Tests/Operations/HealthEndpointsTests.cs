using System.Net;
using Bellhop.Docs.Snippets.Operations;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Operations;

/// <summary>
/// The production page's health endpoints: readiness reports the Bellhop check, and liveness runs no check, so a store
/// outage takes the node out of readiness and never fails liveness.
/// </summary>
public sealed class HealthEndpointsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-28")]
    public async Task WhileTheStoreCannotBeReached_ReadinessFails_AndLivenessPasses()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestWebHost.Start));

        // Nothing listens on port 1, so every connection is refused: the database is down.
        builder.Services.AddBellhop(b => b.UsePostgres("Host=127.0.0.1;Port=1;Database=app;Username=app;Timeout=1").AddWorker());
        await using var app = HealthEndpoints.Build(builder);
        await app.StartAsync(Ct);
        using var http = app.GetTestClient();

        (await GetAsync(http, "/health/ready")).Should().Be((HttpStatusCode.ServiceUnavailable, "Unhealthy"));
        (await GetAsync(http, "/health/live")).Should().Be((HttpStatusCode.OK, "Healthy"), "liveness runs no check, so the outage restarts nothing");
        await app.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public async Task WithTheStoreReachable_ReadinessPasses_AndReportsHealthyFromItsThirdPassingRun()
    {
        var host = TestWebHost.Create(bellhop: b => b.AddWorker());
        await using var app = HealthEndpoints.Build(host.Builder);
        await app.StartAsync(Ct);
        using var http = app.GetTestClient();

        var probes = new List<(HttpStatusCode, string)>();
        for (var i = 0; i < 3; i++)
        {
            probes.Add(await GetAsync(http, "/health/ready"));
        }

        // A node leaves Unhealthy through Degraded, which ASP.NET Core's health endpoint answers with 200.
        probes.Should().Equal((HttpStatusCode.OK, "Degraded"), (HttpStatusCode.OK, "Degraded"), (HttpStatusCode.OK, "Healthy"));
        await app.StopAsync(Ct);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient http, string path)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
