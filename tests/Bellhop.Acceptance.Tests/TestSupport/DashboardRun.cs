using System.Net;
using Bellhop.Dashboard.Tests.Browser;
using Bellhop.Jobs;
using Microsoft.Playwright;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// A run to watch on the dashboard: the getting-started web app, which runs jobs and maps the dashboard, and a worker
/// service on the same database, with a succeeded welcome email, a scheduled follow-up, a dead-lettered job, a job
/// waiting in <see cref="WaitingQueue"/>, which no worker serves, so the queues page lists it, and the two recurring jobs
/// the apps declare. The worker's two-second recurring job is paused once it has run, so the pages hold still while a
/// check walks them.
/// </summary>
internal sealed class DashboardRun : IAsyncDisposable
{
    public const string WaitingQueue = "reports";

    private DashboardRun(AcceptanceCluster cluster, NodeProcess web, NodeProcess worker, string welcome, string deadLettered)
    {
        Cluster = cluster;
        Web = web;
        Worker = worker;
        Welcome = welcome;
        DeadLettered = deadLettered;
    }

    public AcceptanceCluster Cluster { get; }

    public NodeProcess Web { get; }

    public NodeProcess Worker { get; }

    /// <summary>The welcome email's job id; it has succeeded.</summary>
    public string Welcome { get; }

    /// <summary>The id of a job that is dead-lettered.</summary>
    public string DeadLettered { get; }

    public Uri Dashboard => new(Web.BaseAddress, "jobs/");

    public static async Task<DashboardRun> StartAsync(DemoApps apps, string test)
    {
        var cluster = await AcceptanceCluster.StartAsync(apps, test);
        try
        {
            var web = await cluster.StartWebAsync();
            var worker = await cluster.StartNodeAsync(DemoApps.Worker, "worker");
            await worker.WaitForEventAsync(1004, "logs that its node runs");

            using var client = cluster.AdminClient(web);
            using var registered = await client.PostAsync(new Uri("acceptance/users", UriKind.Relative), content: null, AcceptanceRun.Ct);
            registered.StatusCode.Should().Be(HttpStatusCode.OK);
            var welcome = (await Poll.UntilAsync(
                cluster.Rows.JobsAsync,
                rows => rows.Any(j => j is { Name: "send-welcome-email", State: JobState.Succeeded }),
                "the welcome email has run")).Single(j => j.Name == "send-welcome-email").Id;

            await cluster.Rows.UntilStateAsync(await worker.CreateAsync("enqueue ping watched"), JobState.Succeeded);
            await worker.CreateAsync("schedule-in 3600 later");
            await worker.CreateAsync($"enqueue-to {WaitingQueue} waiting");
            var run = new DashboardRun(cluster, web, worker, welcome, await DeadLetterAsync(cluster, worker));
            await Poll.UntilAsync(
                () => cluster.Rows.OccurrencesAsync("acceptance-tick"),
                rows => rows.Any(o => o.JobId is not null),
                "the worker's recurring job has started an occurrence");
            (await worker.AskAsync("pause-recurring acceptance-tick")).Should().Be("paused true");
            return run;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc cref="AcceptanceCluster.NewBrowserContextAsync"/>
    public Task<IBrowserContext> NewContextAsync(BrowserFixture browser, BrowserNewContextOptions? options = null) =>
        Cluster.NewBrowserContextAsync(browser, options);

    /// <summary>Has the worker dead-letter one more job, and returns its id.</summary>
    public Task<string> DeadLetterAsync() => DeadLetterAsync(Cluster, Worker);

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    private static async Task<string> DeadLetterAsync(AcceptanceCluster cluster, NodeProcess worker)
    {
        var job = await worker.CreateAsync($"enqueue always-fails dead-{Guid.NewGuid():N}");
        await cluster.Rows.UntilStateAsync(job, JobState.DeadLettered);
        return job;
    }
}
