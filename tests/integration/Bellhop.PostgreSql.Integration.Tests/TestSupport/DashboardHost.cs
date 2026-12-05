using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A web application on PostgreSQL in an in-process test server, with the dashboard open at <see cref="Path"/> as in
/// Development unless it is left unmapped. Everything it logs and every response is scanned for the canary secrets,
/// and the requests it is serving are counted, so a test can tell when the server has seen a stream closed.
/// </summary>
internal sealed class DashboardHost : IAsyncDisposable
{
    public const string Path = "/jobs";

    private int _inFlight;
    private HttpClient? _client;

    private DashboardHost(WebApplication app) => App = app;

    public WebApplication App { get; }

    /// <summary>A client of the test server, once the host has started.</summary>
    public HttpClient Client => _client ??= App.GetTestServer().CreateClient();

    /// <summary>The requests the server has not finished yet.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="map">
    /// Maps the dashboard in place of the open one at <see cref="Path"/>; the test authentication scheme and its
    /// policies (<see cref="TestAuth"/>) are then added, with the authentication and authorization middleware.
    /// </param>
    public static async Task<DashboardHost> StartAsync(
        string connectionString,
        bool mapped = true,
        Action<BellhopBuilder>? bellhop = null,
        TimeSpan? pollInterval = null,
        Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        if (pollInterval is { } interval)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = interval.ToString("c", CultureInfo.InvariantCulture) });
        }

        builder.Logging.AddProvider(new SecretScanningLoggerProvider());
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddRouting();
        if (map is not null)
        {
            TestAuth.Add(builder.Services);
        }

        builder.Services.AddBellhop(b =>
        {
            b.UsePostgres(connectionString);
            bellhop?.Invoke(b);
        });

        var app = builder.Build();
        var host = new DashboardHost(app);
        app.Use(host.CountAsync);
        app.UseRouting();
        if (map is not null)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            map(app);
        }
        else if (mapped)
        {
            app.MapBellhopDashboard(Path);
        }

        await app.StartAsync(Ct);
        return host;
    }

    public async Task<JsonElement> OverviewAsync()
    {
        using var response = await Client.GetAsync(Path + "/api/overview", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        SecretScan.Scan(body, "The dashboard's overview on PostgreSQL");
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    public async Task<EventStream> OpenStreamAsync()
    {
        var response = await Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, Path + "/api/events"), HttpCompletionOption.ResponseHeadersRead, Ct);
        return await EventStream.FromAsync(response, Path + "/api/events");
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await App.DisposeAsync();
    }

    private async Task CountAsync(HttpContext context, RequestDelegate next)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            await next(context);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
