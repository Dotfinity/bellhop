using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Resilience;

/// <summary>
/// Six nodes, three of each app, started at the same moment against an empty database: one migrates the schema under
/// the store's migration lock while the others wait and read the version again; the recurring job their code declares
/// is stored once, with no failed start; and each of its due instants gets one occurrence, however many nodes trigger.
/// </summary>
public sealed class SimultaneousStartTests(DemoApps apps)
{
    private const int _eachApp = 3;

    [Fact]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "INV-200")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "NFR-57")]
    [Trait("Req", "INV-103")]
    public async Task NodesStartedAtTheSameMomentOnAnEmptyDatabase_MigrateOnce_StoreTheRecurringJobOnce_AndGiveEachInstantOneOccurrence()
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, "simultaneous-start");
        await apps.GetAsync(DemoApps.Worker);
        await apps.GetAsync(DemoApps.Console);

        // Started back to back, before any is waited for.
        var starting = new List<Task<NodeProcess>>();
        for (var i = 0; i < _eachApp; i++)
        {
            starting.Add(cluster.StartNodeAsync(DemoApps.Worker, $"worker-{i}", ready: false));
            starting.Add(cluster.StartNodeAsync(DemoApps.Console, $"console-{i}", ready: false));
        }

        var nodes = await Task.WhenAll(starting);
        foreach (var node in nodes)
        {
            await node.WaitReadyAsync(web: false);
            await node.WaitForEventAsync(1004, "logs that its node runs", TimeSpan.FromSeconds(90));
        }

        var logs = nodes.SelectMany(n => n.Logs.Where(l => l.IsBellhop).Select(l => (Node: n.Name, Line: l))).ToList();
        logs.Should().NotContain(l => l.Line.EventId == 1002, "no node fails to start");
        logs.Should().NotContain(l => l.Line.Level == "Error" || l.Line.Level == "Critical");
        // One node logs SchemaMigrated; every other one logs SchemaFoundMigrated, with the version it then runs on.
        var migrated = logs.Where(l => l.Line.EventId == 1008).Should().ContainSingle("one node migrates the schema").Subject.Node;
        var found = logs.Where(l => l.Line.EventId == 1029).ToList();
        found.Select(l => l.Node).Should().OnlyHaveUniqueItems().And.HaveCount(nodes.Length - 1).And.NotContain(migrated);
        var reached = logs.Single(l => l.Node == migrated && l.Line.EventId == 1008).Line.State["ToVersion"];
        found.Select(l => l.Line.State["SchemaVersion"]).Should().AllBe(reached, "the others find the version the migrating node reached");
        // Each migration commits on its own, so a node that read the version mid-migration reads one in between.
        found.Should().OnlyContain(l => int.Parse(l.Line.State["ReadVersion"], CultureInfo.InvariantCulture) < int.Parse(reached, CultureInfo.InvariantCulture));
        var waited = logs.Where(l => l.Line.EventId == 4000).Select(l => l.Node).ToList();
        waited.Should().NotContain(migrated, "the node that migrates holds the lock");
        // Six processes started back to back reach the lock within the first one's migration: every run so far has seen
        // five wait. A machine that starts them slower than one migration takes would fail here.
        waited.Should().NotBeEmpty("nodes that start while the lock is held wait for it");
        await File.WriteAllLinesAsync(
            Path.Combine(cluster.Records, "migration.txt"),
            [$"migrated: {migrated}", $"waited for the lock, then read the version again: {string.Join(", ", waited)}"],
            AcceptanceRun.Ct);

        logs.Where(l => l.Line.EventId == 2100).Should().ContainSingle("one node stores the recurring job from the code");
        logs.Should().NotContain(l => l.Line.EventId == 2101 || l.Line.EventId == 2107, "the others find it stored as their code declares it, and none fails");
        (await cluster.Rows.RecurringAsync()).Should().ContainSingle(r => r.Name == "acceptance-tick");
        await Poll.UntilAsync(cluster.Rows.NodesAsync, rows => rows.Count == nodes.Length, "every node has sent a heartbeat");

        await Poll.UntilAsync(
            () => cluster.Rows.OccurrencesAsync("acceptance-tick"),
            rows => rows.Select(o => o.ScheduledFor).Distinct().Count() >= 6,
            "six instants of the two-second recurring job have fallen due",
            TimeSpan.FromSeconds(60));

        // Jobs first, then occurrences: a tick between the two reads adds an occurrence, never an unexplained job.
        var tickJobs = (await cluster.Rows.JobsAsync()).Where(j => j.Name == "acceptance-tick").Select(j => j.Id).ToList();
        var occurrences = await cluster.Rows.OccurrencesAsync("acceptance-tick");
        occurrences.GroupBy(o => o.ScheduledFor).Should().AllSatisfy(instant => instant.Should().ContainSingle("{0} gets one occurrence", instant.Key));
        foreach (var occurrence in occurrences.Where(o => o.JobId is not null))
        {
            await cluster.Rows.UntilStateAsync(occurrence.JobId!, JobState.Succeeded);
        }

        var started = occurrences.Where(o => o.JobId is not null).Select(o => o.JobId!).ToList();
        started.Should().OnlyHaveUniqueItems("an occurrence starts one job");
        tickJobs.Should().BeSubsetOf(started, "each job of the recurring job is one occurrence's");
        foreach (var job in tickJobs)
        {
            (await cluster.Rows.TransitionsAsync(job)).Count(t => t.Reason == JobTransitionReason.Claimed)
                .Should().Be(1, "six nodes polling one queue start job {0} once", job);
        }
        cluster.ShouldNotHaveLeakedSecrets();
    }
}
