using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A web application with the dashboard on Kestrel at 127.0.0.1 on a free port, which a browser can reach, built the way
/// <see cref="TestApp"/> is: only the canary secrets as configuration, every log entry and every response body it sends
/// scanned for them. Its in-memory store runs on a <see cref="JumpingClock"/> the test drives, and every response
/// carries <see cref="ScriptPolicy"/>, so every page is tested under a strict Content-Security-Policy (NFR-42).
/// </summary>
internal sealed class BrowserHost : IAsyncDisposable
{
    /// <summary>Added to every response, besides the policy the page sets itself; the browser enforces both.</summary>
    public const string ScriptPolicy = "script-src 'self'";

    /// <summary>Short, so a change in the store reaches an open stream within a fraction of a second of real time.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private int _disposed;

    private BrowserHost(WebApplication app, JumpingClock clock, InMemoryJobStore store, ConcurrentQueue<string> findings, Uri address, string dashboardPath)
    {
        _app = app;
        Clock = clock;
        Store = store;
        Findings = findings;
        Address = address;
        DashboardPath = dashboardPath;
        _client = new HttpClient { BaseAddress = address };
    }

    public JumpingClock Clock { get; }

    public InMemoryJobStore Store { get; }

    /// <summary>Every canary secret found in what the host logged or sent, and in what a test scanned in the browser.</summary>
    public ConcurrentQueue<string> Findings { get; }

    /// <summary>The host's own address, such as http://127.0.0.1:51234/.</summary>
    public Uri Address { get; }

    /// <summary>Where the host maps the dashboard, such as /jobs.</summary>
    public string DashboardPath { get; }

    /// <summary>The dashboard's page, requested from the host directly.</summary>
    public Uri DashboardUrl => new(Address, DashboardPath + "/");

    /// <summary>
    /// Starts the host. <paramref name="front"/> adds what a set-up puts in front of the dashboard (forwarded headers, a
    /// path base); it runs first in the pipeline.
    /// </summary>
    public static async Task<BrowserHost> StartAsync(string dashboardPath = "/jobs", Action<WebApplication>? front = null)
    {
        var findings = new ConcurrentQueue<string>();
        var clock = new JumpingClock();
        var store = new InMemoryJobStore(clock);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bellhop:PollInterval"] = PollInterval.ToString("c", CultureInfo.InvariantCulture),
        });
        builder.Logging.AddProvider(new SecretScanningLoggerProvider(findings));
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddRouting();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b => b.UseStore(store).AddClient());

        var app = builder.Build();
        front?.Invoke(app);
        app.Use((context, next) => ServeAsync(context, next, findings));
        app.UseRouting();
        app.MapBellhopDashboard(dashboardPath);
        await app.StartAsync(TestContext.Current.CancellationToken);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new BrowserHost(app, clock, store, findings, new Uri(address.TrimEnd('/') + "/"), dashboardPath);
    }

    /// <summary>A job moved into <paramref name="state"/> through the store's operations.</summary>
    public Task<JobId> InStateAsync(JobState state) => MemoryJobs.InStateAsync(Store, state, Clock.Jump);

    /// <summary>A heartbeat of a node with the worker, recorded as its worker would.</summary>
    public Task HeartbeatAsync(string node = "worker-1") =>
        Store.RecordHeartbeatAsync(new NodeHeartbeat(node, ["PlainJob"]), TestContext.Current.CancellationToken);

    /// <summary>The overview the JSON API answers, read past the browser.</summary>
    public async Task<JsonElement> OverviewAsync()
    {
        var body = await _client.GetStringAsync(DashboardPath + "/api/overview", TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>Stops the host, which ends its streams, so every response has been scanned once this returns. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _client.Dispose();
        await _app.DisposeAsync();

        // The suite fails at its end on any finding, besides the test that asserts there is none.
        foreach (var finding in Findings)
        {
            SecretScan.Findings.Enqueue(finding);
        }
    }

    private static async Task ServeAsync(HttpContext context, RequestDelegate next, ConcurrentQueue<string> findings)
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.Append("Content-Security-Policy", ScriptPolicy);
            return Task.CompletedTask;
        });

        var body = new ScanningResponseBody(context.Response.Body, $"The response to {context.Request.Method} {context.Request.Path}", findings);
        context.Response.Body = body;
        try
        {
            await next(context);
        }
        finally
        {
            body.Scan();
        }
    }
}
