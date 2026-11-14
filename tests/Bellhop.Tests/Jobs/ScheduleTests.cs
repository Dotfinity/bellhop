using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Jobs;

public sealed class ScheduleTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "TECH-19")]
    public async Task ScheduledForAFutureTime_IsStoredScheduled_AtThatTime()
    {
        await using var node = await ClientNode(storeTime: T, nodeTime: T);

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddHours(1), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Scheduled, T.AddHours(1)));
        job.Name.Should().Be("PlainJob");
        job.Queue.Should().Be("default");
    }

    [Fact]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "INV-105")]
    public async Task ScheduledAfterADelay_IsDueAtTheStoresTimePlusTheDelay_WhateverTheNodesClockSays()
    {
        await using var node = await ClientNode(storeTime: T, nodeTime: T.AddHours(-5));

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), TimeSpan.FromMinutes(10), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Scheduled, T.AddMinutes(10)));
    }

    [Fact]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "REQ-182")]
    [Trait("Req", "INV-105")]
    public async Task TimeInTheFutureByTheNodesClockOnly_IsEnqueuedAtOnce()
    {
        // The node's clock is behind the store's: 11:30 is ahead of the node, and behind the store.
        await using var node = await ClientNode(storeTime: T, nodeTime: T.AddHours(-1));

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(-30), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, T.AddMinutes(-30)));
    }

    [Theory]
    [Trait("Req", "REQ-182")]
    [Trait("Req", "TECH-19")]
    [InlineData(-60)]
    [InlineData(0)]
    public async Task ScheduledForATimeThatIsNotInTheFuture_IsEnqueuedAtOnce_RecordingTheRequestedTime(int minutes)
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(T)));
        await using var node = await ClientNode(store, T);

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(minutes), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, T.AddMinutes(minutes)));
        store.PromoteCalls.Should().Be(0, "it is enqueued by the call itself, with no promotion pass");
    }

    [Fact]
    [Trait("Req", "REQ-182")]
    public async Task ZeroDelay_IsEnqueuedAtOnce_WithScheduledAtAtTheStoresTime()
    {
        await using var node = await ClientNode(storeTime: T, nodeTime: T.AddDays(3));

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), TimeSpan.Zero, ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, T));
    }

    [Fact]
    [Trait("Req", "REQ-182")]
    public async Task NegativeDelay_IsEnqueuedAtOnce_WithScheduledAtAtTheStoresTimePlusTheDelay()
    {
        await using var node = await ClientNode(storeTime: T, nodeTime: T);

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), TimeSpan.FromMinutes(-5), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Enqueued, T.AddMinutes(-5)), "scheduledAt records the requested time");
    }

    [Fact]
    [Trait("Req", "REQ-182")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "INV-105")]
    public async Task TimeInThePastByTheNodesClockOnly_IsStoredScheduled()
    {
        // The node's clock is ahead of the store's: 12:30 is behind the node, and ahead of the store.
        await using var node = await ClientNode(storeTime: T, nodeTime: T.AddHours(1));

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), T.AddMinutes(30), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        (job!.State, job.ScheduledAt).Should().Be((JobState.Scheduled, T.AddMinutes(30)));
    }

    [Fact]
    [Trait("Req", "REQ-121")]
    public async Task TimeWithAnOffset_IsStoredAsTheSameInstantInUtc()
    {
        await using var node = await ClientNode(storeTime: T, nodeTime: T);
        var at = new DateTimeOffset(2026, 11, 10, 15, 0, 0, TimeSpan.FromHours(2));

        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), at, ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        job!.ScheduledAt.Should().Be(at);
        job.ScheduledAt!.Value.Offset.Should().Be(TimeSpan.Zero);
        job.State.Should().Be(JobState.Scheduled);
    }

    [Theory]
    [Trait("Req", "REQ-121")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayPastTheLastRepresentableTime_IsRejected_AndNothingIsStored(bool positive)
    {
        var store = new InMemoryJobStore(new ManualClock(T));
        await using var node = await ClientNode(store, T);

        await FluentActions.Awaiting(() => node.Client.ScheduleAsync(new PlainJob("a", 1), positive ? TimeSpan.MaxValue : TimeSpan.MinValue, ct: Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*not a representable time*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("JobCreationFailed").Should().BeEmpty("the store rejected the caller's delay before storing anything");
    }

    [Fact]
    [Trait("Req", "INV-105")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "REQ-182")]
    public async Task EveryScheduleDecision_FollowsTheStoresClock_NeverTheNodes_ForRandomClockOffsets()
    {
        var storeClock = new ManualClock(T);
        await using var node = await ClientNode(new InMemoryJobStore(storeClock), T);
        var disagreements = 0;

        await RandomCases.ForAllAsync(300, async random =>
        {
            // The node's clock stays where it is; the store's moves up to a day either way of it.
            var storeNow = node.Clock.GetUtcNow().AddSeconds(random.Next(-86_400, 86_401));
            storeClock.Now = storeNow;
            var offset = TimeSpan.FromSeconds(random.Next(-7_200, 7_201));

            JobId id;
            DateTimeOffset requested;
            bool nodeWouldDiffer;
            var nodeNow = node.Clock.GetUtcNow();
            if (random.Chance())
            {
                requested = random.Chance() ? storeNow + offset : nodeNow + offset;
                nodeWouldDiffer = (requested <= nodeNow) != (requested <= storeNow);
                id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), requested, ct: Ct)).JobId;
            }
            else
            {
                // A delay is due or not either way; by the node's clock its scheduledAt would differ.
                requested = storeNow + offset;
                nodeWouldDiffer = nodeNow + offset != requested;
                id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), offset, ct: Ct)).JobId;
            }

            var dueByStore = requested <= storeNow;
            if (nodeWouldDiffer)
            {
                disagreements++;
            }

            var job = await node.Client.GetAsync(id, Ct);
            job!.State.Should().Be(dueByStore ? JobState.Enqueued : JobState.Scheduled, $"the store's time is {storeNow:O} and the requested time {requested:O}");
            job.ScheduledAt.Should().Be(requested);
            job.CreatedAt.Should().Be(storeNow);
        });

        disagreements.Should().BeGreaterThan(50, "the clocks must often disagree for the property to say anything");
    }

    private static Task<JobNode> ClientNode(DateTimeOffset storeTime, DateTimeOffset nodeTime) =>
        ClientNode(new InMemoryJobStore(new ManualClock(storeTime)), nodeTime);

    private static Task<JobNode> ClientNode(IJobStore store, DateTimeOffset nodeTime) =>
        JobNode.StartAsync(store, clock: nodeTime);
}
