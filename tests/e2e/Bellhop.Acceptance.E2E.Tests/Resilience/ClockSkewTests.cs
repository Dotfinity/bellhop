using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Resilience;

/// <summary>
/// A node whose clock is two minutes from the database's, ahead and behind. The database server's clock is the one
/// moved (libfaketime in its container), so the node runs unchanged, on the machine's clock through TimeProvider.System,
/// as a node on a host whose clock is off would: it logs a warning that names the skew, and claims, due times and
/// leases still follow the database clock.
/// </summary>
public sealed class ClockSkewTests(DemoApps apps)
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _tolerance = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "REQ-26")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "NFR-57")]
    public async Task ANodeWhoseClockIsSkewedFromTheDatabase_WarnsNamingTheSkew_WhileClaimsDueTimesAndLeasesFollowTheDatabaseClock(int databaseAheadSeconds)
    {
        var offset = TimeSpan.FromSeconds(databaseAheadSeconds);
        await using var cluster = await AcceptanceCluster.StartAsync(apps, $"clock-skew-database-{(databaseAheadSeconds > 0 ? "ahead" : "behind")}");
        await cluster.Postgres.SetClockOffsetAsync(offset);
        var node = await cluster.StartNodeAsync(DemoApps.Worker, "skewed");
        await node.WaitForEventAsync(1004, "logs that its node runs");

        var warning = await node.WaitForEventAsync(1018, "warns that its clock is skewed from the store's");
        warning.Level.Should().Be("Warning");
        TimeSpan.Parse(warning.State["Skew"], CultureInfo.InvariantCulture).Should().BeCloseTo(offset.Duration(), _tolerance, "the warning names the measured skew");
        warning.State["Direction"].Should().Be(databaseAheadSeconds > 0 ? "behind" : "ahead of");

        // Due by a delay: from the store's clock, and run when that clock reaches it.
        var delayedAt = DateTimeOffset.UtcNow;
        var delayed = await node.CreateAsync("schedule-in 10 delayed");
        var stored = await cluster.Rows.JobAsync(delayed);
        stored.CreatedAt.Should().BeCloseTo(delayedAt + offset, _tolerance, "it is created at the store's time");
        (stored.ScheduledAt!.Value - stored.CreatedAt).Should().BeCloseTo(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));

        // Due at a time the node read from its own clock: compared with the store's clock, so it is long past when the
        // database is ahead, and still two and a half minutes away when it is behind.
        var atNodeClock = await node.CreateAsync("schedule-at 30 at-the-node-clock-plus-30s");
        if (databaseAheadSeconds > 0)
        {
            await cluster.Rows.UntilStateAsync(atNodeClock, JobState.Succeeded, TimeSpan.FromSeconds(10));
        }

        await cluster.Rows.UntilStateAsync(delayed, JobState.Succeeded, TimeSpan.FromSeconds(30));
        var claim = (await cluster.Rows.TransitionsAsync(delayed)).Single(t => t.Reason == JobTransitionReason.Claimed);
        (claim.At - stored.ScheduledAt!.Value).Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThan(_tolerance, "it is claimed once the store's clock reaches its due time");
        (DateTimeOffset.UtcNow - delayedAt).Should().BeLessThan(TimeSpan.FromSeconds(30), "the skew does not delay it");

        if (databaseAheadSeconds < 0)
        {
            var waiting = await cluster.Rows.JobAsync(atNodeClock);
            waiting.State.Should().Be(JobState.Scheduled, "by the store's clock it is not due yet");
            (waiting.ScheduledAt!.Value - await cluster.Postgres.NowAsync()).Should().BeGreaterThan(TimeSpan.FromSeconds(100));
        }

        // A claim's lease: from the store's clock.
        var held = await node.CreateAsync("enqueue holds-first-attempt held");
        await node.WaitForLogAsync(l => l.Message == $"Holding job {held} until this process is killed.", "runs the held job");
        var running = await cluster.Rows.JobAsync(held);
        var claimed = (await cluster.Rows.TransitionsAsync(held)).Single(t => t.Reason == JobTransitionReason.Claimed);
        claimed.At.Should().BeCloseTo(DateTimeOffset.UtcNow + offset, _tolerance + _tolerance, "the claim is stamped with the store's time");
        (running.LeaseExpiresAt!.Value - claimed.At).Should().BeCloseTo(_leaseDuration, _tolerance, "the lease runs for LeaseDuration from the store's time");

        node.Logs.Where(l => l.IsBellhop && l.Level is "Error" or "Critical").Should().BeEmpty();
        cluster.ShouldNotHaveLeakedSecrets();
    }
}
