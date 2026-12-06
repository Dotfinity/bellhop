using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's deliberate failure of the store, per store: a node started while its store is unreachable keeps its
/// host up, stays Starting and Unhealthy and claims nothing, though a job falls due meanwhile, and runs once the store is
/// back. Unreachable is the store's container stopped, started again later on the same port with its data, or for
/// SQLite the database file's folder moved away and back, as a volume not mounted yet would be.
/// </summary>
public sealed class StoreUnreachableTests(DemoApps apps)
{
    private const int _dueInSeconds = 20;

    // The node waits up to 30 s between attempts to reach the store.
    private static readonly TimeSpan _reachTimeout = TimeSpan.FromSeconds(90);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "SCN-6")]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-31")]
    public async Task ANodeStartedWhileTheStoreIsUnreachable_StaysUpStartingAndUnhealthy_ClaimsNothing_AndRunsOnceTheStoreIsBack(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-store-unreachable");
        var record = cluster.Record;

        const string Step = "Start a node while the store is unreachable";
        const string Expected = "SCN-6, REQ-25, REQ-31: the host stays up, the node stays Starting and reports Unhealthy, retries with backoff and claims nothing, though a job falls due; once the store is back the node runs and claims it";
        if (!cluster.CanStopStore)
        {
            record.NotRun(Step, Expected, $"the {store} store lives in the node's process, so it cannot be unreachable from it");
            record.ShouldHaveRunAStep();
            return;
        }

        await record.StepAsync(Step, Expected, async observed =>
        {
            var id = await cluster.Client.CreateJobAsync($"schedule-in {_dueInSeconds} due-during-the-outage");
            var due = (await cluster.Client.GetJobAsync(id))!.ScheduledAt!.Value;
            // Every node stops first: the node started during the outage is the only one that could claim the job.
            foreach (var running in cluster.Nodes)
            {
                (await running.StopAsync()).Should().Be(0, "{0} stops cleanly", running.Name);
            }

            await cluster.StopStoreAsync();
            var node = await cluster.LaunchNodeAsync("started-during-the-outage", ScenarioRoles.Worker);
            var unreachable = await node.WaitForEventAsync(1015, "logs that the store is unreachable at startup");
            observed.Add($"job {id} due at {due:O}; the store was made unreachable and {node.Name} started: {unreachable.EventId} {unreachable.Level}");

            var answers = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var health = await node.AskAsync("health");
                answers.Add(health);
                health.Should().StartWith("health Unhealthy ", "the node reports Unhealthy while the store is unreachable");
                node.HasExited.Should().BeFalse("the host stays up while the store is unreachable");
                await Task.Delay(TimeSpan.FromSeconds(2), AcceptanceRun.Ct);
            }
            while (DateTimeOffset.UtcNow < due + TimeSpan.FromSeconds(5));

            var meanwhile = node.Logs.Where(l => l.IsBellhop && l.EventId is 1002 or 1004 or 1015 or 1016 or 2020).ToList();
            // Each failed attempt is logged with the wait before the next one.
            var waits = meanwhile.Where(l => l.EventId is 1015 or 1016).Select(l => TimeSpan.Parse(l.State["RetryIn"], CultureInfo.InvariantCulture)).ToList();
            observed.Add($"until 5 s past the due time, health answered {string.Join(" / ", answers)}; {node.Name} logged {string.Join(" ", meanwhile.Select(l => l.EventId))}, " +
                $"waiting {string.Join(", ", waits.Select(w => $"{w.TotalSeconds:0} s"))} after its failed attempts, and ran {node.ScenarioRuns().Count} jobs");
            answers.Should().OnlyContain(a => a.Contains("starting", StringComparison.Ordinal), "the node is still Starting");
            meanwhile.Select(l => l.EventId).Should().NotContain(e => e == 1002 || e == 1004 || e == 2020, "the node neither runs, nor fails, nor claims while the store is unreachable");
            waits.Should().HaveCountGreaterThanOrEqualTo(2, "the node tries again while the store is unreachable");
            waits.Zip(waits.Skip(1)).Should().OnlyContain(w => w.Second > w.First, "each wait is longer than the one before, as the waits of the first 30 s stay below the longest");
            node.ScenarioRuns().Should().BeEmpty();

            await cluster.StartStoreAgainAsync();
            var reached = await node.WaitForEventAsync(1017, "logs that it reached the store", _reachTimeout);
            await node.WaitForEventAsync(1004, "logs that its node runs");
            var job = await node.UntilFinishedAsync(id);
            var history = (await node.ReadHistoryAsync(id))!;
            var healthy = await Poll.UntilAsync(() => node.AskAsync("health"), a => a.StartsWith("health Healthy", StringComparison.Ordinal), "the node reports Healthy");
            observed.Add($"store back: {reached.EventId} \"{reached.Message}\"; {history.Describe()}; then {healthy}");
            job.State.Should().Be(JobState.Succeeded);
            var claim = history.Should().ContainSingle(t => t.Reason == JobTransitionReason.Claimed).Subject;
            claim.Node.Should().Contain($":{node.Id}:");
            claim.At.Should().BeOnOrAfter(due);
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }
}
