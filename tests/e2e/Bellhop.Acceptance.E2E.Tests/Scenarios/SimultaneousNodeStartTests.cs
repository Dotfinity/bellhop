using System.Globalization;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's nodes started at the same instant on an empty store, per store: every worker declares the recurring job
/// scenario-tick (every 2 seconds) in code, one definition is stored, and each due instant gets one occurrence however many
/// workers trigger it.
/// </summary>
public sealed class SimultaneousNodeStartTests(DemoApps apps)
{
    private const string _recurring = "scenario-tick";
    private const int _instants = 6;

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "SCN-207")]
    [Trait("Req", "INV-200")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "INV-203")]
    public async Task NodesStartedAtTheSameInstant_StoreOneRecurringDefinition_AndOneOccurrencePerDueInstant(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-simultaneous-start", simultaneous: true);
        var record = cluster.Record;

        const string DefinitionStep = "One recurring definition";
        const string DefinitionExpected = "SCN-207, INV-200: nodes started at once on an empty store, each declaring scenario-tick, store it once, and none fails its start";
        const string OccurrenceStep = "One occurrence per due instant";
        const string OccurrenceExpected = "SCN-200, INV-203: each due instant of scenario-tick gets one occurrence and one job, though both workers trigger it";
        if (!cluster.IsClustered)
        {
            var why = $"{store} runs one node, so no two nodes start together; a node restarted in turn tests nothing simultaneous";
            record.NotRun(DefinitionStep, DefinitionExpected, why);
            record.NotRun(OccurrenceStep, OccurrenceExpected, why);
            record.ShouldHaveRunAStep();
            return;
        }

        await record.StepAsync(DefinitionStep, DefinitionExpected, async observed =>
        {
            var names = (await cluster.Client.AskForAsync("recurring-names", "names")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var created = cluster.Logged(2100);
            var migrations = cluster.Logged(1008, 1029);
            observed.Add($"stored recurring jobs: {string.Join(", ", names)}; 2100 by {Describe(created)}; 2101 by {Describe(cluster.Logged(2101))}; 2107 by {Describe(cluster.Logged(2107))}; migrations {Describe(migrations)}");
            names.Should().ContainSingle(n => n == _recurring);
            created.Should().ContainSingle(l => l.Line.State["RecurringJobName"] == _recurring, "one node stores the definition");
            cluster.Logged(2101, 2107, 1002).Should().BeEmpty("no node updates it, fails to reconcile it or fails its start");
            cluster.Nodes.SelectMany(n => n.Logs).Where(l => l.IsBellhop && l.Level is "Error" or "Critical").Should().BeEmpty();
        });

        await record.StepAsync(OccurrenceStep, OccurrenceExpected, async observed =>
        {
            var occurrences = await Poll.UntilAsync(
                () => cluster.Client.GetOccurrencesAsync(_recurring),
                o => o.Count(x => x.JobId is not null) >= _instants,
                $"{_instants} occurrences of {_recurring} have their jobs");
            var started = occurrences.Where(o => o.JobId is not null).ToList();
            var ticks = cluster.Workers.Select(w => $"{w.Name} {w.ScenarioRuns().Count(r => r.Tag == "tick")}");
            var runs = started.Select(o => cluster.Runs().Count(r => r.Job == o.JobId)).ToList();
            observed.Add($"{occurrences.Count} occurrences: {string.Join(", ", occurrences.Select(o => $"{o.ScheduledFor.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {o.JobId ?? "no job"}"))}; tick runs by worker: {string.Join(", ", ticks)}; runs per job: {string.Join(" ", runs)}");
            occurrences.Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems("each due instant gets one occurrence");
            started.Select(o => o.JobId).Should().OnlyHaveUniqueItems("each occurrence gets its own job");
            runs.Should().OnlyContain(n => n <= 1, "each occurrence's job runs once, though both workers trigger it");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    private static string Describe(List<(string Node, LogLine Line)> logged) =>
        logged.Count == 0 ? "none" : string.Join(", ", logged.Select(l => $"{l.Node} {l.Line.EventId}"));
}
