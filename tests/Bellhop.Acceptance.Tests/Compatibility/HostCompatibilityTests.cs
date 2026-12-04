using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Compatibility;

/// <summary>
/// Worker services and console hosts, demonstrated: a Generic Host worker service and a console app, each on Bellhop and Bellhop.PostgreSql as
/// packed and nothing of ASP.NET Core, run every M1 feature but the dashboard on PostgreSQL. Lease recovery, the other
/// feature, is <see cref="Resilience.NodeKilledMidJobTests"/>, between the two apps.
/// </summary>
public sealed class HostCompatibilityTests(DemoApps apps)
{
    public static TheoryData<string> Hosts => [DemoApps.Worker, DemoApps.Console];

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Theory]
    [MemberData(nameof(Hosts))]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "TECH-9")]
    [Trait("Req", "TECH-124")]
    public async Task TheApp_ResolvesNoAspNetCorePackage_AndHasNoAspNetCoreFrameworkReference(string app)
    {
        AcceptanceRun.RequireEnabled();
        var built = await apps.GetAsync(app);
        var records = AcceptanceRun.RecordsDirectory($"host-dependencies-{app}");
        var listed = await built.ListPackagesAsync();
        var frameworks = await built.FrameworkReferencesAsync();
        await File.WriteAllTextAsync(Path.Combine(records, "packages.txt"), listed, Ct);
        await File.WriteAllTextAsync(Path.Combine(records, "framework-references.txt"), string.Join(Environment.NewLine, frameworks), Ct);

        var dependencies = built.Dependencies();
        dependencies.Packages.Should().NotContain(p => p.Id.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase), "nothing in the graph is ASP.NET Core");
        dependencies.Packages.Select(p => p.Id).Should().Contain(["Bellhop", "Bellhop.PostgreSql"]);
        dependencies.Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal)).Should().AllSatisfy(p => p.Version.Should().Be(apps.Version));
        dependencies.FrameworkReferences.Should().OnlyContain(r => r == "Microsoft.NETCore.App", "no package brings a framework reference to ASP.NET Core");
        frameworks.Should().Equal(["Microsoft.NETCore.App"], "the project references only the base framework, as {0}'s template does", app);
        listed.Should().NotContain("AspNetCore");
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "TECH-11")]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "TECH-98")]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "TECH-124")]
    public async Task TheApp_RunsEnqueuedScheduledRecurringRetriedAndDeadLetteredJobs_WithTracesMetricsAndItsHealthCheck(string app)
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, $"host-features-{app}");
        var node = await cluster.StartNodeAsync(app, app.ToLowerInvariant());
        await node.WaitForEventAsync(1004, "logs that its node runs");
        await Poll.UntilAsync(() => node.AskAsync("health"), answer => answer.StartsWith("health Healthy", StringComparison.Ordinal), "the health check reports Healthy");

        var ping = await node.CreateAsync("enqueue ping ping-1");
        var scheduled = await node.CreateAsync("schedule-in 3 scheduled-1");
        var failsOnce = await node.CreateAsync("enqueue fails-once retried-1");
        var poison = await node.CreateAsync("enqueue always-fails poison-1");

        await cluster.Rows.UntilStateAsync(ping, JobState.Succeeded);

        var delayed = await cluster.Rows.UntilStateAsync(scheduled, JobState.Succeeded);
        var delayedHistory = await cluster.Rows.TransitionsAsync(scheduled);
        delayedHistory[0].To.Should().Be(JobState.Scheduled);
        delayedHistory.Single(t => t.Reason == JobTransitionReason.Claimed).At.Should().BeOnOrAfter(delayed.ScheduledAt!.Value, "it runs at its time by the store's clock");
        (delayed.ScheduledAt!.Value - delayed.CreatedAt).Should().BeCloseTo(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));

        var retried = await cluster.Rows.UntilStateAsync(failsOnce, JobState.Succeeded);
        retried.Attempt.Should().Be(2, "the first attempt failed and the retry succeeded");
        (await cluster.Rows.TransitionsAsync(failsOnce)).Select(t => t.Reason).Should().ContainInOrder(JobTransitionReason.Claimed, JobTransitionReason.Failed, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);

        var deadLettered = await cluster.Rows.UntilStateAsync(poison, JobState.DeadLettered);
        deadLettered.Attempt.Should().Be(2, "its two attempts both failed");
        (await cluster.Rows.TransitionsAsync(poison))[^1].Reason.Should().Be(JobTransitionReason.AttemptsExhausted);

        var ticks = await Poll.UntilAsync(
            () => cluster.Rows.OccurrencesAsync("acceptance-tick"),
            rows => rows.Count(o => o.JobId is not null) >= 2,
            "the code-defined recurring job has started two occurrences");
        foreach (var tick in ticks.Where(o => o.JobId is not null).Take(2))
        {
            await cluster.Rows.UntilStateAsync(tick.JobId!, JobState.Succeeded);
        }

        // The queue-depth gauge reports nothing at its first collection, which starts its first read of the store.
        var telemetry = await Poll.UntilAsync(
            () => node.AskAsync("telemetry"),
            answer => answer.Contains("\"bellhop.queue.depth\"", StringComparison.Ordinal),
            "a collection reports the queue depths",
            TimeSpan.FromSeconds(15));
        using (var counts = JsonDocument.Parse(telemetry["telemetry ".Length..]))
        {
            var spans = counts.RootElement.GetProperty("spans");
            var measurements = counts.RootElement.GetProperty("measurements");
            foreach (var span in new[] { "enqueue default", "schedule default", "process default" })
            {
                spans.TryGetProperty(span, out var count).Should().BeTrue("the node ends \"{0}\" spans: {1}", span, telemetry);
                count.GetInt32().Should().BePositive();
            }

            foreach (var instrument in new[]
            {
                "bellhop.jobs.enqueued", "bellhop.jobs.started", "bellhop.jobs.succeeded", "bellhop.jobs.failed", "bellhop.jobs.retried",
                "bellhop.jobs.dead_lettered", "bellhop.jobs.execution.duration", "bellhop.jobs.scheduling_lag", "bellhop.queue.depth", "bellhop.workers.active",
            })
            {
                measurements.TryGetProperty(instrument, out var count).Should().BeTrue("the node records {0}: {1}", instrument, telemetry);
                count.GetInt32().Should().BePositive();
            }
        }

        (await node.AskAsync("health")).Should().StartWith("health Healthy", "one dead letter and two failed attempts are within the health thresholds");
        (await node.StopAsync()).Should().Be(0, "the host stops cleanly");
        node.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 1027, "the node logs that it stopped");
        node.Logs.Where(l => l.IsBellhop && l.Level is "Error" or "Critical").Should().ContainSingle("the dead letter is the one error")
            .Which.Should().Match<LogLine>(l => l.EventId == 2071 && l.State["JobId"] == poison);
        await File.WriteAllTextAsync(Path.Combine(cluster.Records, "telemetry.json"), telemetry["telemetry ".Length..], Ct);
        cluster.ShouldNotHaveLeakedSecrets();
    }
}
