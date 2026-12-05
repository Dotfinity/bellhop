using Bellhop.Notifications;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's notification lease and its lease-checked writes: it runs the conformance suite's
/// <see cref="NotificationConformance"/>, and the case after it checks a delivery's due time to the tick.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NotificationLeaseStoreTests : NotificationConformance
{
    // The in-memory store's calls are cheap, so it runs more race rounds and random runs than the suite asks.
    protected override int RaceRounds => 50;

    protected override int RandomRuns => 20;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-12")]
    public async Task APendingDelivery_IsDueExactlyAtItsDueTimeByTheStoresClock_AndNotATickBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, passTime) = NewStoreWithExactTime();
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromDays(1), ct))!;
        var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, NotificationStoreChecks.Delivery(), ct))!;
        var retryAfter = TimeSpan.FromTicks(100_000_007);
        var written = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = delivery.Id, State = NotificationDeliveryState.Pending, Attempts = 1, RetryAfter = retryAfter }, ct))!;

        await passTime(retryAfter - TimeSpan.FromTicks(1));
        (await store.GetDueNotificationDeliveriesAsync(10, ct)).Should().BeEmpty("one tick before its due time it is not due");

        await passTime(TimeSpan.FromTicks(1));
        (await store.GetDueNotificationDeliveriesAsync(10, ct)).Should().Equal([written], "at its due time it is due");
    }

    private static (InMemoryJobStore Store, Func<TimeSpan, Task> PassTime) NewStoreWithExactTime()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), span =>
        {
            clock.Now += span;
            return Task.CompletedTask;
        });
    }
}
