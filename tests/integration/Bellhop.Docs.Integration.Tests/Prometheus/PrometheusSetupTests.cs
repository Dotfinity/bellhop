using System.Diagnostics;
using Bellhop.Attributes;
using Bellhop.Docs.Snippets.Prometheus;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Jobs;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Prometheus;

/// <summary>
/// The Prometheus page's setup is two lines of application code, and those two lines, run as the page shows them on a
/// host that runs a job, serve Bellhop's metrics at /metrics.
/// </summary>
[Collection(typeof(MeterListeners))]
public sealed class PrometheusSetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-36")]
    [Trait("Req", "TECH-99")]
    public void TheCodeOnThePrometheusPage_IsAtMostTwoLines()
    {
        var code = DocSnippets.ReadBlocks(Repository.Read("docs/prometheus.md"))
            .Where(block => block.Language == "csharp")
            .SelectMany(block => block.Text.Split('\n'))
            .Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .ToList();

        code.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(2, "the page promises a two-line setup");
    }

    [Fact]
    [Trait("Req", "NFR-36")]
    [Trait("Req", "TECH-99")]
    public async Task ThePagesTwoLines_ServeBellhopsMetricsAtMetrics_OnceAJobHasRun()
    {
        var host = TestWebHost.Create(bellhop: b => b.AddJob<Pinged, PingedHandler>().AddWorker());
        await using var app = PrometheusSetup.Build(host.Builder);
        await app.StartAsync(Ct);
        var id = (await app.Services.GetRequiredService<IJobClient>().EnqueueAsync(new Pinged(), ct: Ct)).JobId;
        await host.RunUntilAsync(() => host.State(id) == JobState.Succeeded, "the job has succeeded");
        using var http = app.GetTestClient();

        // The exporter answers a scrape from a cache it refreshes at most every 300 ms, so a scrape can predate the run.
        var waited = Stopwatch.StartNew();
        string scrape;
        while (!Shows(scrape = await http.GetStringAsync(new Uri("/metrics", UriKind.Relative), Ct)))
        {
            waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), $"a scrape shows the succeeded job and the queue depth; the last, {scrape.Length} characters, was:\n{scrape}");
            await Task.Delay(50, Ct);
        }

        scrape.Should().Contain("bellhop_job_name=\"pinged\"");
        await app.StopAsync(Ct);
    }

    private static bool Shows(string scrape) =>
        scrape.Contains("bellhop_jobs_succeeded_total{", StringComparison.Ordinal) && scrape.Contains("bellhop_queue_depth", StringComparison.Ordinal);
}

[JobName("pinged")]
public sealed record Pinged : IJob;

public sealed class PingedHandler : IJobHandler<Pinged>
{
    public Task HandleAsync(Pinged job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
