using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Samples.Jobs;
using Bellhop.Samples.WebApp;
using Bellhop.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Samples.Tests;

/// <summary>
/// The web app's order endpoint, served in memory by TestServer with the harness's client in place of the one on
/// PostgreSQL.
/// </summary>
public sealed class OrderEndpointsTests
{
    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task ARepeatedConfirmationRequest_ReturnsTheJobOfTheFirst_AndSendsOneConfirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        var notifier = new RecordingOrderNotifier();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>(),
            services => services.AddSingleton<IOrderNotifier>(notifier),
            ct: ct);
        await using var app = await StartWebAppAsync(harness.Client, ct);
        using var http = app.GetTestClient();
        var orderId = Guid.NewGuid();

        var first = await PostConfirmationAsync(http, orderId, ct);
        var retry = await PostConfirmationAsync(http, orderId, ct);
        await harness.RunPendingAsync(ct);

        first.GetProperty("wasDuplicate").GetBoolean().Should().BeFalse();
        retry.GetProperty("wasDuplicate").GetBoolean().Should().BeTrue();
        retry.GetProperty("jobId").GetString().Should().Be(first.GetProperty("jobId").GetString());
        notifier.Confirmations.Should().Equal(orderId);
    }

    private static async Task<WebApplication> StartWebAppAsync(IJobClient jobs, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(jobs);
        var app = builder.Build();
        app.MapOrderEndpoints();
        await app.StartAsync(ct);
        return app;
    }

    private static async Task<JsonElement> PostConfirmationAsync(HttpClient http, Guid orderId, CancellationToken ct)
    {
        using var response = await http.PostAsync(new Uri($"/orders/{orderId}/confirmation", UriKind.Relative), null, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }
}
