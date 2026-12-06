using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's deliberate clock skew, per store: two more workers whose clocks read two minutes from the machine's,
/// one ahead and one behind, each draining a queue of its own so the test knows which node claims. The skew is an
/// offset TimeProvider in the node (Scenario:ClockOffset), the one clock Bellhop reads on a node, so only that node's clock
/// moves while the store's server keeps the machine's. Each warns that its clock is skewed; due times, claims and leases
/// still follow the store's clock, so nothing runs early and no lease ends early.
/// </summary>
public sealed class SkewedClockTests(DemoApps apps)
{
    private static readonly TimeSpan _skew = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _lease = ScenarioCluster.LeaseDuration;

    // How far a measured skew may be from the offset: the container's clock and the machine's may differ a little.
    private static readonly TimeSpan _skewTolerance = TimeSpan.FromSeconds(5);

    // How far a stamp of the store's may be from a read of its clock around it: a statement's now and a later read's.
    private static readonly TimeSpan _stampTolerance = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan _delay = TimeSpan.FromSeconds(10);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "REQ-26")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "TECH-59")]
    public async Task WorkersWhoseClocksAreSkewed_WarnNamingTheSkew_WhileDueTimesClaimsAndLeasesFollowTheStoresClock(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-clock-skew");
        var record = cluster.Record;

        const string WarningStep = "Skew warning";
        const string WarningExpected = "REQ-26: a node whose clock is 2 minutes ahead of the store's, and one 2 minutes behind, each log 1018 naming the skew and its direction";
        const string DueStep = "Due time and claim on the node ahead";
        const string DueExpected = "INV-105 (on Redis TECH-59): a job scheduled 10 s ahead from the node ahead is due 10 s after the store's now, and is neither promoted nor claimed before that by the store's clock";
        const string LeaseStep = "Lease of the node behind";
        const string LeaseExpected = "INV-105 (on Redis TECH-59): a lease the node behind takes runs by the store's clock, so no node, the one ahead included, ends it early while its holder renews it";
        if (!cluster.IsClustered)
        {
            var why = $"the {store} store's clock is the node's own TimeProvider, so no node can be skewed from it";
            record.NotRun(WarningStep, WarningExpected, why);
            record.NotRun(DueStep, DueExpected, why);
            record.NotRun(LeaseStep, LeaseExpected, why);
            record.ShouldHaveRunAStep();
            return;
        }

        var ahead = await cluster.StartNodeAsync("worker-ahead", ScenarioRoles.Worker, $"--Scenario:ClockOffset={_skew:c}", "--Bellhop:Worker:Queues:0=ahead");
        var behind = await cluster.StartNodeAsync("worker-behind", ScenarioRoles.Worker, $"--Scenario:ClockOffset=-{_skew:c}", "--Bellhop:Worker:Queues:0=behind");

        await record.StepAsync(WarningStep, WarningExpected, async observed =>
        {
            foreach (var (node, direction, offset) in new[] { (ahead, "ahead of", _skew), (behind, "behind", -_skew) })
            {
                var clocks = await node.ReadClocksAsync();
                var warning = await node.WaitForEventAsync(1018, "warns that its clock is skewed from the store's");
                observed.Add($"{node.Name} reads {clocks.Node:O} while the store reads {clocks.Store:O}; {warning.EventId} {warning.Level}: {warning.Message}");
                (clocks.Node - clocks.Store).Should().BeCloseTo(offset, _skewTolerance, "the node's clock is skewed by its offset from the store's, which keeps the machine's");
                warning.Level.Should().Be("Warning");
                warning.State["Direction"].Should().Be(direction);
                TimeSpan.Parse(warning.State["Skew"], CultureInfo.InvariantCulture).Should().BeCloseTo(_skew, _skewTolerance, "the warning names the measured skew");
            }
        });

        await record.StepAsync(DueStep, DueExpected, async observed =>
        {
            // The store's clock is also read on the client node, which is not skewed: stamps compared only with each
            // other would agree as well if the store took its now from the node ahead.
            var before = (await cluster.Client.ReadClocksAsync()).Store;
            var id = await ahead.CreateJobAsync($"schedule-to ahead {_delay.TotalSeconds:0} skew-due");
            var created = (await cluster.Client.ReadClocksAsync()).Store;
            var scheduled = (await ahead.GetJobAsync(id))!;
            var job = await ahead.UntilFinishedAsync(id, TimeSpan.FromSeconds(90));
            var after = (await cluster.Client.ReadClocksAsync()).Store;
            var history = (await ahead.ReadHistoryAsync(id))!;
            observed.Add($"the store's clock, read on {cluster.Client.Name}: {before:O} before the create, {created:O} after it, {after:O} once the job finished");
            observed.Add($"job {id} created {scheduled.CreatedAt:O}, due {scheduled.ScheduledAt:O}; {history.Describe()}; runs {cluster.RunsOf(id)}");
            scheduled.CreatedAt.Should().BeOnOrAfter(before - _stampTolerance).And.BeOnOrBefore(created + _stampTolerance, "the store stamps the job with its own now, not the node's");
            scheduled.ScheduledAt!.Value.Should().BeOnOrAfter(before + _delay - _stampTolerance).And.BeOnOrBefore(created + _delay + _stampTolerance, "the delay counts from the store's now");
            (scheduled.ScheduledAt.Value - scheduled.CreatedAt).Should().BeCloseTo(_delay, TimeSpan.FromSeconds(1), "the delay counts from the store's now");
            job.State.Should().Be(JobState.Succeeded);
            var promoted = history.Single(t => t.To == JobState.Enqueued);
            var claimed = history.Single(t => t.Reason == JobTransitionReason.Claimed);
            claimed.At.Should().BeOnOrBefore(after + _stampTolerance, "the store stamps the claim with its own now, not the node's");
            promoted.At.Should().BeOnOrAfter(scheduled.ScheduledAt.Value, "it is enqueued once the store's clock reaches its due time");
            claimed.At.Should().BeOnOrAfter(scheduled.ScheduledAt.Value, "it is claimed once the store's clock reaches its due time");
            claimed.Node.Should().Contain($":{ahead.Id}:", "only the node ahead drains its queue");
            (claimed.At - scheduled.ScheduledAt.Value).Should().BeLessThan(_skew / 2, "the skew does not delay it either");
        });

        await record.StepAsync(LeaseStep, LeaseExpected, async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("hold behind skew-held");
            await Poll.UntilAsync(() => Task.FromResult(behind.ScenarioRuns().Any(r => r.Job == id)), ran => ran, $"{behind.Name} runs job {id}");
            var claimedAt = (await cluster.Client.ReadHistoryAsync(id))!.Single(t => t.Reason == JobTransitionReason.Claimed).At;

            // Three leases: a lease stamped by the node's clock would have ended two minutes before it was taken.
            var held = DateTimeOffset.UtcNow;
            while (DateTimeOffset.UtcNow - held < 3 * _lease)
            {
                var running = (await cluster.Client.GetJobAsync(id))!;
                running.State.Should().Be(JobState.Processing, "the lease of a running holder does not end");
                running.Attempt.Should().Be(1);
                await Task.Delay(TimeSpan.FromSeconds(1), AcceptanceRun.Ct);
            }

            await behind.ReleaseAsync("skew-held");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var history = (await cluster.Client.ReadHistoryAsync(id))!;
            // 2020 and 2029 name the lease's end the store stamped, to the second.
            var leaseEnds = behind.Logs
                .Where(l => l.IsBellhop && l.EventId is 2020 or 2029 && l.State.GetValueOrDefault("JobId") == id)
                .Select(l => DateTimeOffset.Parse(l.State["LeaseExpiresAt"], CultureInfo.InvariantCulture))
                .ToList();
            observed.Add($"job {id} claimed by {behind.Name} at {claimedAt:O}, held {3 * _lease.TotalSeconds:0} s; lease ends stamped {string.Join(", ", leaseEnds.Select(e => e.ToString("HH:mm:ss", CultureInfo.InvariantCulture)))}; {history.Describe()}; events {cluster.EventsOf(id)}");
            leaseEnds.Should().NotBeEmpty().And.OnlyContain(e => e >= claimedAt + _lease - TimeSpan.FromSeconds(1), "each lease runs LeaseDuration from the store's now, not from the node's two minutes earlier");
            job.State.Should().Be(JobState.Succeeded);
            job.Attempt.Should().Be(1);
            history.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            history.Skip(1).Should().OnlyContain(t => t.Node.Contains($":{behind.Id}:"));
            cluster.Nodes.Should().NotContain(n => n.Logs.Any(l => l.IsBellhop && l.EventId == 2080), "no node takes a lease back");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }
}
