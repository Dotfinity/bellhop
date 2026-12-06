using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Notifications;

/// <summary>
/// Alerts nodes on PostgreSQL whose own clocks are years off the database's: the notification lease is decided by the
/// database's clock alone, one node holds it, and a stopping holder hands it over at the other's next check.
/// </summary>
public sealed class NotificationLeaseHostTests(PostgresServer server)
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-51")]
    public async Task TwoAlertsNodesWithClocksFarFromTheDatabases_ShareOneLeaseByTheDatabasesClock_AndAStoppingHolderHandsItOver()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var past = await StartAsync(store, new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var future = await StartAsync(store, new DateTimeOffset(2051, 1, 1, 0, 0, 0, TimeSpan.Zero));
        try
        {
            await RunCheckAsync(past);
            await RunCheckAsync(future);

            var lease = (await store.GetNotificationLeaseAsync(Ct))!;
            var now = await db.NowAsync();
            lease.ExpiresAt.Should().BeCloseTo(now + TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), "the lease ends LeaseDuration after its take by the database's clock, not a node's");
            var holder = lease.Node == past.Id ? past : future;
            var other = holder == past ? future : past;
            other.Logged("NotificationRulesEvaluated").Should().BeEmpty();
            (await store.GetNotificationRulesAsync(Ct))!.Node.Should().Be(holder.Id);

            await holder.DisposeAsync();
            await RunCheckAsync(other);

            (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(other.Id, "the stopped holder released the lease");
            other.Logged("NotificationRulesEvaluated").Should().ContainSingle();
        }
        finally
        {
            await past.DisposeAsync();
        }
    }

    private static async Task<JobNode> StartAsync(IJobStore store, DateTimeOffset clock)
    {
        var node = JobNode.Create(
            store,
            client: false,
            configure: b => b.AddAlerts(a => a.AddRule(new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" })),
            clock: clock,
            recordTimers: true);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => node.Timers!.StartsOf(_interval).Count >= 1, "the node's first notification check was done");
        return node;
    }

    private static async Task RunCheckAsync(JobNode node)
    {
        var done = node.Timers!.StartsOf(_interval).Count;
        node.Clock.Advance(_interval);
        await Eventually.Async(() => node.Timers!.StartsOf(_interval).Count > done, "the node's notification check was done");
    }
}
