using System.Globalization;

namespace Bellhop.Acceptance.Tests.M2;

/// <summary>
/// The M2 run's nodes started at the same instant on an empty store, per store: every worker declares the recurring job
/// m2-tick (every 2 seconds) in code, one definition is stored, and each due instant gets one occurrence however many
/// workers trigger it.
/// </summary>
public sealed class SimultaneousNodeStartTests(DemoApps apps)
{
    private const string Recurring = "m2-tick";
    private const int Instants = 6;

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(M2Stores.Selected), MemberType = typeof(M2Stores))]
    [Trait("Req", "SCN-207")]
    [Trait("Req", "INV-200")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "INV-203")]
    public async Task NodesStartedAtTheSameInstant_StoreOneRecurringDefinition_AndOneOccurrencePerDueInstant(M2Store store)
    {
        await using var cluster = await M2Cluster.StartAsync(apps, store, "m2-simultaneous-start", simultaneous: true);
        var record = cluster.Record;

        const string DefinitionStep = "One recurring definition";
        const string DefinitionExpected = "SCN-207, INV-200: nodes started at once on an empty store, each declaring m2-tick, store it once, and none fails its start";
        const string OccurrenceStep = "One occurrence per due instant";
        const string OccurrenceExpected = "SCN-200, INV-203: each due instant of m2-tick gets one occurrence and one job, though both workers trigger it";
        if (!cluster.IsClustered)
        {
            var why = $"{store} runs one node, so no two nodes start together; a node restarted in turn tests nothing simultaneous";
            record.NotRun(DefinitionStep, DefinitionExpected, why);
            record.NotRun(OccurrenceStep, OccurrenceExpected, why);
            record.ShouldHavePassedEveryStep();
            return;
        }

        await record.StepAsync(DefinitionStep, DefinitionExpected, async observed =>
        {
            var names = (await cluster.Client.AskForAsync("recurring-names", "names")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var created = Logged(cluster, 2100);
            var migrations = Logged(cluster, 1008, 1029);
            observed.Add($"stored recurring jobs: {string.Join(", ", names)}; 2100 by {Describe(created)}; 2101 by {Describe(Logged(cluster, 2101))}; 2107 by {Describe(Logged(cluster, 2107))}; migrations {Describe(migrations)}");
            names.Should().ContainSingle(n => n == Recurring);
            created.Should().ContainSingle(l => l.Line.State["RecurringJobName"] == Recurring, "one node stores the definition");
            Logged(cluster, 2101, 2107, 1002).Should().BeEmpty("no node updates it, fails to reconcile it or fails its start");
            cluster.Nodes.SelectMany(n => n.Logs).Where(l => l.IsBellhop && l.Level is "Error" or "Critical").Should().BeEmpty();
        });

        await record.StepAsync(OccurrenceStep, OccurrenceExpected, async observed =>
        {
            var occurrences = await Poll.UntilAsync(
                () => cluster.Client.GetOccurrencesAsync(Recurring),
                o => o.Count(x => x.JobId is not null) >= Instants,
                $"{Instants} occurrences of {Recurring} have their jobs");
            var started = occurrences.Where(o => o.JobId is not null).ToList();
            var ticks = cluster.Workers.Select(w => $"{w.Name} {w.M2Runs().Count(r => r.Tag == "tick")}");
            var runs = started.Select(o => cluster.Runs().Count(r => r.Job == o.JobId)).ToList();
            observed.Add($"{occurrences.Count} occurrences: {string.Join(", ", occurrences.Select(o => $"{o.ScheduledFor.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {o.JobId ?? "no job"}"))}; tick runs by worker: {string.Join(", ", ticks)}; runs per job: {string.Join(" ", runs)}");
            occurrences.Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems("each due instant gets one occurrence");
            started.Select(o => o.JobId).Should().OnlyHaveUniqueItems("each occurrence gets its own job");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
    }

    private static List<(string Node, LogLine Line)> Logged(M2Cluster cluster, params int[] eventIds) =>
        [.. cluster.Nodes.SelectMany(n => n.Logs.Where(l => l.IsBellhop && eventIds.Contains(l.EventId)).Select(l => (n.Name, l)))];

    private static string Describe(List<(string Node, LogLine Line)> logged) =>
        logged.Count == 0 ? "none" : string.Join(", ", logged.Select(l => $"{l.Node} {l.Line.EventId}"));
}
