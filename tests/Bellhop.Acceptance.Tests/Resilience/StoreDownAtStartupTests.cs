using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Resilience;

/// <summary>
/// A node that starts while its database is down: the host starts and stays up, the node stays Starting, reports
/// Unhealthy and claims no job, though one falls due meanwhile; once the database is back, the node finishes starting
/// and claims it. "Down" is the test's own container, stopped.
/// </summary>
public sealed class StoreDownAtStartupTests(DemoApps apps)
{
    public static TheoryData<string> Hosts => [DemoApps.Worker, DemoApps.Console];

    [Theory]
    [MemberData(nameof(Hosts))]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "SCN-6")]
    [Trait("Req", "TECH-101")]
    public async Task ANodeStartedWhileTheStoreIsDown_StaysUpAndStartingAndUnhealthy_ClaimsNothing_AndRunsOnceTheStoreIsBack(string app)
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, $"store-down-at-startup-{app}");
        var before = await cluster.StartNodeAsync(app, "before-the-outage");
        await before.WaitForEventAsync(1004, "logs that its node runs");
        var waiting = await before.CreateAsync("schedule-in 20 due-during-the-outage");
        (await before.StopAsync()).Should().Be(0);
        var due = (await cluster.Rows.JobAsync(waiting)).ScheduledAt!.Value;

        await cluster.Postgres.StopAsync();
        var node = await cluster.StartNodeAsync(app, "started-during-the-outage");
        await node.WaitForEventAsync(1015, "logs that the store is unreachable at startup");

        // Past the job's due time: it is due, and still nothing claims it.
        do
        {
            (await node.AskAsync("health")).Should().Be("health Unhealthy Bellhop is Unhealthy: the Bellhop node is starting.");
            node.HasExited.Should().BeFalse("the host stays up while the store is down");
            await Task.Delay(TimeSpan.FromSeconds(2), AcceptanceRun.Ct);
        }
        while (DateTimeOffset.UtcNow < due + TimeSpan.FromSeconds(5));

        node.Logs.Should().NotContain(l => l.IsBellhop && (l.EventId == 1004 || l.EventId == 1002), "the node neither runs nor fails while the store is down");

        var back = DateTimeOffset.UtcNow;
        await cluster.Postgres.StartAgainAsync();
        await node.WaitForEventAsync(1017, "logs that it reached the store", TimeSpan.FromSeconds(60));
        await node.WaitForEventAsync(1004, "logs that its node runs");

        await cluster.Rows.UntilStateAsync(waiting, JobState.Succeeded);
        var claim = (await cluster.Rows.TransitionsAsync(waiting)).Should().ContainSingle(t => t.Reason == JobTransitionReason.Claimed).Subject;
        claim.Node.Should().Contain($":{node.Id}:");
        claim.At.Should().BeAfter(back, "nothing was claimed before the store came back");
        await Poll.UntilAsync(() => node.AskAsync("health"), answer => answer.StartsWith("health Healthy", StringComparison.Ordinal), "the node reports Healthy");
        cluster.ShouldNotHaveLeakedSecrets();
    }
}
