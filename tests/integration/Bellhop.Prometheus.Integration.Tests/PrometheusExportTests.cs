using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry.Metrics;

namespace Bellhop.Prometheus.Tests;

/// <summary>
/// Bellhop's metrics reach Prometheus through the standard OpenTelemetry Prometheus exporter: an application that adds
/// the OpenTelemetry SDK with the meter "Bellhop" and the exporter, and nothing from Bellhop but the core, serves every
/// instrument in its scrape output. A web host on the test server, over the in-memory store, with a fake clock.
/// </summary>
public sealed class PrometheusExportTests
{
    private static readonly DateTimeOffset _start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-99")]
    [Trait("Req", "TECH-98")]
    [Trait("Req", "NFR-55")]
    public async Task TheStandardPrometheusExporter_ServesEveryBellhopInstrument_AfterJobsHaveRun()
    {
        var clock = new FakeTimeProvider(_start);
        var store = new InMemoryJobStore(clock);

        // A job a crashed node had claimed, so this node recovers it once its lease has expired: an interruption.
        var crashed = (await store.CreateJobAsync(new NewJob("Succeeds", "{}", "default"), null, "client", Ct)).JobId;
        await store.ClaimJobAsync(new JobClaim("crashed-node", ["default"], ["Succeeds"], TimeSpan.FromSeconds(30)), Ct);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(bellhop => bellhop
            .UseStore(store)
            .AddJob<Succeeds, SucceedsHandler>()
            .AddJob<Fails, FailsHandler>()
            .AddWorker());
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddMeter("Bellhop")
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = 0));
        await using var app = builder.Build();
        app.MapPrometheusScrapingEndpoint();
        await app.StartAsync(Ct);
        var client = app.Services.GetRequiredService<IJobClient>();

        var succeeds = (await client.EnqueueAsync(new Succeeds(), ct: Ct)).JobId;
        await client.EnqueueAsync(new Succeeds(), new EnqueueOptions { Queue = "unclaimed" }, Ct);
        var fails = (await client.EnqueueAsync(new Fails(), new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await RunUntilAsync(
            clock,
            () => State(store, succeeds) == JobState.Succeeded && State(store, fails) == JobState.DeadLettered && State(store, crashed) == JobState.Succeeded);

        using var http = app.GetTestClient();
        await http.GetStringAsync(new Uri("/metrics", UriKind.Relative), Ct);
        var scrape = await http.GetStringAsync(new Uri("/metrics", UriKind.Relative), Ct);

        scrape.Should().ContainAll(
            "bellhop_jobs_enqueued_total{",
            "bellhop_jobs_started_total{",
            "bellhop_jobs_succeeded_total{",
            "bellhop_jobs_failed_total{",
            "bellhop_jobs_retried_total{",
            "bellhop_jobs_dead_lettered_total{",
            "bellhop_jobs_interrupted_total{",
            "bellhop_jobs_execution_duration_seconds_bucket{",
            "bellhop_jobs_scheduling_lag_seconds_bucket{",
            "bellhop_queue_depth{",
            "bellhop_workers_active");
        scrape.Should().Contain("messaging_destination_name=\"default\"").And.Contain("bellhop_job_name=\"Fails\"");
        scrape.Should().MatchRegex("bellhop_queue_depth\\{[^}]*messaging_destination_name=\"unclaimed\"[^}]*\\} 1( |\\n|$)", "the depth is read from the store");
        await app.StopAsync(Ct);
    }

    private static JobState? State(InMemoryJobStore store, JobId id) =>
        store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()?.State;

    /// <summary>Moves the clock on a second at a time, in real time, until the condition holds.</summary>
    private static async Task RunUntilAsync(FakeTimeProvider clock, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The jobs did not reach their end states.");
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2, Ct);
        }
    }
}

public sealed record Succeeds : IJob;

public sealed record Fails : IJob;

public sealed class SucceedsHandler : IJobHandler<Succeeds>
{
    public Task HandleAsync(Succeeds job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

public sealed class FailsHandler : IJobHandler<Fails>
{
    public Task HandleAsync(Fails job, JobContext ctx, CancellationToken ct) => throw new InvalidOperationException("it fails");
}
