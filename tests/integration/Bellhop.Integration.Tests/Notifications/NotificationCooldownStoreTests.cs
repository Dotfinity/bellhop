using Bellhop.Notifications;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's decision of a rule's firing and its digests of ended rule cooldowns: it runs the conformance
/// suite's <see cref="NotificationCooldownConformance"/>, and the cases after it check each cooldown's end to the tick on
/// a fake clock.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NotificationCooldownStoreTests : NotificationCooldownConformance
{
    // The in-memory store's calls are cheap, so it runs more race rounds than the suite asks.
    protected override int RaceRounds => 50;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    // The fake clock is exact, so the end of each cooldown is checked to the tick: open one tick before, closed at it.
    [Fact]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-12")]
    public async Task BothCooldowns_AreOpenATickBeforeTheirEnd_AndClosedExactlyAtIt()
    {
        var (store, passTime) = NewStore();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var a = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, a.Id);
        await passTime(NotificationCooldownStoreChecks.Cooldown - TimeSpan.FromTicks(1));

        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Duplicate);
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped);
        (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().BeEmpty("one tick before its end the rule cooldown is open");

        await passTime(TimeSpan.FromTicks(1));

        NotificationCooldownStoreChecks.ExpectDigest((await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().ContainSingle().Subject, "dead-letters", 1, 1, "b");
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Pending, "at its end the subject cooldown is closed");
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-12")]
    public async Task ARuleCooldownThatEnded_IsNotCountedByAFiringBeforeItsDigestPass_AndAFiringAtItsEndOpensANewOne()
    {
        var (store, passTime) = NewStore();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var a = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, a.Id);
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped);
        await passTime(NotificationCooldownStoreChecks.Cooldown);

        var c = await NotificationCooldownStoreChecks.FireAsync(store, lease, "c", cap: 1);
        Kind(c).Should().Be(NotificationCooldownStoreChecks.Pending, "at its end the rule cooldown is closed, though no digest pass ended it yet");
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "d", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped, "c opened a new rule cooldown at once");

        var digest = (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().ContainSingle("only the ended rule cooldown is digested").Subject;
        NotificationCooldownStoreChecks.ExpectDigest(digest, "dead-letters", 1, 1, "b");
        (await store.AllDeliveriesAsync(Ct)).Select(Kind).Should().Equal(
            nameof(NotificationDeliveryState.Sent),
            NotificationCooldownStoreChecks.Capped,
            NotificationCooldownStoreChecks.Pending,
            NotificationCooldownStoreChecks.Capped,
            NotificationCooldownStoreChecks.Pending);
    }

    private static string Kind(NotificationDelivery delivery) => NotificationCooldownStoreChecks.Kind(delivery);

    private static (InMemoryJobStore Store, Func<TimeSpan, Task> PassTime) NewStore()
    {
        var time = new FakeTimeProvider(JobNode.Start);
        return (new InMemoryJobStore(time), span =>
        {
            time.Advance(span);
            return Task.CompletedTask;
        });
    }
}
