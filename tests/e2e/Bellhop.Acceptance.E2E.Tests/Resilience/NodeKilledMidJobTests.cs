using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Resilience;

/// <summary>
/// A node killed while it runs a job, as a crash or an OOM kill would end it: no shutdown, no release. Once the lease
/// expires by the database clock, the other node returns the job to Enqueued as Interrupted, keeping the attempt
/// counted, claims it and completes it. Each app is killed once and recovers once.
/// </summary>
public sealed class NodeKilledMidJobTests(DemoApps apps)
{
    // A short lease keeps the wait for the expiry short; recovery runs every PollInterval, 1 second by default.
    private const string _lease = "--Bellhop:LeaseDuration=00:00:06";

    public static TheoryData<string, string> Pairs => new()
    {
        { DemoApps.Worker, DemoApps.Console },
        { DemoApps.Console, DemoApps.Worker },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "NFR-57")]
    public async Task AJobWhoseNodeIsKilledMidRun_IsRecoveredByTheOtherNodeAsInterrupted_AndCompletesThere(string killed, string recovering)
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, $"node-killed-{killed}-recovered-by-{recovering}");
        var first = await cluster.StartNodeAsync(killed, $"killed-{killed.ToLowerInvariant()}", [_lease]);
        await first.WaitForEventAsync(1004, "logs that its node runs");

        var job = await first.CreateAsync("enqueue holds-first-attempt held-1");
        await first.WaitForLogAsync(l => l.Message == $"Holding job {job} until this process is killed.", "runs the job");
        var held = await cluster.Rows.JobAsync(job);
        held.State.Should().Be(JobState.Processing);
        held.LeaseOwner.Should().Contain($":{first.Id}:", "the first node holds the lease");

        var second = await cluster.StartNodeAsync(recovering, $"recovering-{recovering.ToLowerInvariant()}", [_lease]);
        await second.WaitForEventAsync(1004, "logs that its node runs");
        await first.KillAsync();

        var done = await cluster.Rows.UntilStateAsync(job, JobState.Succeeded, TimeSpan.FromSeconds(90));
        done.Attempt.Should().Be(2, "the interrupted attempt stays counted");

        var history = await cluster.Rows.TransitionsAsync(job);
        var interrupted = history.Should().ContainSingle(t => t.Reason == JobTransitionReason.Interrupted).Subject;
        interrupted.From.Should().Be(JobState.Processing);
        interrupted.To.Should().Be(JobState.Enqueued);
        interrupted.Node.Should().Contain($":{second.Id}:", "the node that is still running recovers it");
        interrupted.At.Should().BeOnOrAfter(held.LeaseExpiresAt!.Value, "the lease expired first, by the database clock");
        history.Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Node).Should().SatisfyRespectively(
            claim => claim.Should().Contain($":{first.Id}:"),
            claim => claim.Should().Contain($":{second.Id}:"));
        history[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
        history[^1].Node.Should().Contain($":{second.Id}:");
        second.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 2080 && l.Message.Contains(job, StringComparison.Ordinal), "the recovering node logs the interruption");
        cluster.ShouldNotHaveLeakedSecrets();
    }
}
