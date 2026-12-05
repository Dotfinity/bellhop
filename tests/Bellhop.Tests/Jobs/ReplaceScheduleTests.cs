using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// A schedule call under ReplaceSchedule whose key an active job holds: it moves a scheduled holder's time and nothing
/// else, and changes nothing once the holder has left Scheduled, even when the two race.
/// </summary>
public sealed class ReplaceScheduleTests
{
    private const string _key = KeyTest.Key;

    private static readonly EnqueueOptions _replace = new() { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule };

    private const int _spinsForAClientCall = 2_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> ActiveStatesButScheduled => KeyHolders.ActiveStatesButScheduled;

    [Theory]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-121")]
    [InlineData(2)]
    [InlineData(48)]
    public async Task ScheduleForAFutureTime_MovesTheScheduledHoldersTime_AndNothingElse(int hours)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var (before, transitions) = test.Snapshot(holder);
        var t2 = KeyTest.StoreStart.AddHours(hours);

        var result = await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), t2, _replace, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        var after = test.Store.Job(holder);
        (after.State, after.ScheduledAt, after.Payload).Should().Be((JobState.Scheduled, t2, KeyHolders.Payload), "only the time moves");
        after.Should().BeEquivalentTo(before, o => o.Excluding(job => job.ScheduledAt));
        test.Store.History(holder).Should().HaveCount(transitions, "the job stays Scheduled, so no transition is recorded");
        (await test.JobCountAsync()).Should().Be(1, "no job was created");
        test.Events.All.Should().BeEmpty("nothing was enqueued");
        var logged = test.Node.Logged("DuplicateJobRescheduled").Should().ContainSingle().Which;
        (logged.EventId.Id, logged.Level, logged.Value("JobName"), logged.Value("ExistingJobId"))
            .Should().Be((2005, LogLevel.Debug, (object?)"PlainJob", (object?)holder));
        logged.Message.Should().NotContain(_key);
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "INV-105")]
    public async Task ScheduleAfterADelay_MovesTheHoldersTimeToTheStoresTimePlusTheDelay_WhateverTheNodesClockSays()
    {
        await using var test = await KeyTest.StartAsync(nodeTime: KeyTest.StoreStart.AddHours(-5));
        var holder = await test.HolderAsync(JobState.Scheduled);
        var before = test.Store.Job(holder);

        var result = await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), TimeSpan.FromMinutes(30), _replace, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        var after = test.Store.Job(holder);
        (after.State, after.ScheduledAt).Should().Be((JobState.Scheduled, KeyTest.StoreStart.AddMinutes(30)));
        after.Should().BeEquivalentTo(before, o => o.Excluding(job => job.ScheduledAt));
        (await test.JobCountAsync()).Should().Be(1);
    }

    public static TheoryData<string> TimesNotInTheFuture => new("past time", "now", "zero delay", "negative delay");

    [Theory]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-182")]
    [Trait("Req", "REQ-122")]
    [MemberData(nameof(TimesNotInTheFuture))]
    public async Task ScheduleForATimeNotInTheFuture_MovesTheHoldersTime_AndPromotionThenEnqueuesIt(string when)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var now = KeyTest.StoreStart;
        var client = test.Node.Client;
        var job = new PlainJob("p2", 2);

        var (result, requested) = when switch
        {
            "past time" => (await client.ScheduleAsync(job, now.AddMinutes(-10), _replace, Ct), now.AddMinutes(-10)),
            "now" => (await client.ScheduleAsync(job, now, _replace, Ct), now),
            "zero delay" => (await client.ScheduleAsync(job, TimeSpan.Zero, _replace, Ct), now),
            _ => (await client.ScheduleAsync(job, TimeSpan.FromMinutes(-5), _replace, Ct), now.AddMinutes(-5)),
        };

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true), "a schedule call for a past time still schedules");
        (test.Store.Job(holder).State, test.Store.Job(holder).ScheduledAt).Should().Be((JobState.Scheduled, (DateTimeOffset?)requested));
        test.Node.Logged("DuplicateJobRescheduled").Should().ContainSingle();

        var promoted = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;

        promoted.Should().Equal(holder);
        (test.Store.Job(holder).State, test.Store.Job(holder).ScheduledAt).Should().Be((JobState.Enqueued, (DateTimeOffset?)requested));
        (await test.JobCountAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-122")]
    public async Task HolderMovedLater_IsNotPromotedAtItsOldTime_AndIsPromotedOnceAtItsNewOne()
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var t1 = test.Store.Job(holder).ScheduledAt!.Value;
        await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), t1.AddHours(2), _replace, Ct);

        test.Clock.Now = t1.AddHours(1);
        var atOldTime = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
        test.Clock.Now = t1.AddHours(2);
        var atNewTime = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
        var after = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;

        atOldTime.Should().BeEmpty("the holder is no longer due at its old time");
        atNewTime.Should().Equal(holder);
        after.Should().BeEmpty();
        test.Store.History(holder).Count(t => t.Reason == JobTransitionReason.Promoted).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-122")]
    public async Task HolderMovedEarlier_IsPromotedAtItsNewTime_AndNotAgainAtItsOldOne()
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var t1 = test.Store.Job(holder).ScheduledAt!.Value;
        await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), t1.AddHours(-2), _replace, Ct);

        test.Clock.Now = t1.AddHours(-2);
        var atNewTime = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
        test.Clock.Now = t1.AddHours(1);
        var atOldTime = (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;

        atNewTime.Should().Equal(holder);
        atOldTime.Should().BeEmpty("the old due time was dropped when the time moved");
        test.Store.History(holder).Count(t => t.Reason == JobTransitionReason.Promoted).Should().Be(1);
    }

    [Theory]
    [Trait("Req", "REQ-151")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayPastTheLastRepresentableTime_IsRejected_AndTheHolderIsLeftAsItWas(bool positive)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var before = test.Snapshot(holder);

        await FluentActions.Awaiting(() => test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), positive ? TimeSpan.MaxValue : TimeSpan.MinValue, _replace, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*not a representable time*");

        test.Snapshot(holder).Should().BeEquivalentTo(before);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000);
    }

    [Theory]
    [Trait("Req", "INV-135")]
    [Trait("Req", "REQ-107")]
    [MemberData(nameof(ActiveStatesButScheduled))]
    public async Task ScheduleWithAHolderThatIsNotScheduled_CreatesNothing_ChangesNothing_AndReturnsTheHoldersId(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state);
        var before = test.Snapshot(holder);

        var results = new List<EnqueueResult>
        {
            await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), KeyTest.StoreStart.AddHours(3), _replace, Ct),
            await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), TimeSpan.FromHours(3), _replace, Ct),
            await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), KeyTest.StoreStart.AddHours(-3), _replace, Ct),
        };

        results.Should().AllBeEquivalentTo(new EnqueueResult(holder, WasDuplicate: true));
        test.Snapshot(holder).Should().BeEquivalentTo(before, "its scheduledAt and retryAt included, nothing changes");
        (await test.JobCountAsync()).Should().Be(1);
        test.Events.All.Should().BeEmpty();
        test.Node.Logged("DuplicateJobRescheduled").Should().BeEmpty();
        test.Node.Logged("DuplicateJobIgnored").Should().HaveCount(3)
            .And.AllSatisfy(entry => entry.Value("Policy").Should().Be(DuplicatePolicy.ReplaceSchedule));
    }

    [Fact]
    [Trait("Req", "INV-135")]
    [Trait("Req", "REQ-122")]
    public async Task ScheduleAfterTheHoldersPromotion_ChangesNothing()
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        test.Clock.Now = test.Store.Job(holder).ScheduledAt!.Value;
        (await test.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().Equal(holder);
        var before = test.Snapshot(holder);

        var result = await test.Node.Client.ScheduleAsync(new PlainJob("p2", 2), test.Clock.Now.AddHours(1), _replace, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        test.Snapshot(holder).Should().BeEquivalentTo(before, "a promoted holder has left Scheduled, so its time stays");
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "INV-135")]
    [Trait("Req", "REQ-122")]
    public async Task ReplaceRacingPromotion_EitherMovesTheStillScheduledHolder_OrFindsItEnqueuedAndChangesNothing()
    {
        var clock = new ManualClock(KeyTest.StoreStart);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(store, clock: KeyTest.StoreStart);
        var (moved, untouched) = (0, 0);

        for (var round = 0; round < 200; round++)
        {
            var key = $"race-{round}";
            var t1 = clock.Now.AddSeconds(1);
            var holder = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", scheduledAt: t1, uniqueKey: key), "client", Ct)).JobId;
            clock.Now = t1.AddSeconds(1);
            var t2 = clock.Now.AddHours(1);
            using var start = new Barrier(2);

            // The call does more work before it reaches the store than promotion does, so promotion waits a random while,
            // and either may reach the store first.
            var jitter = new Random(round).Next(_spinsForAClientCall);
            var promotion = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(jitter);
                    return store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct);
                },
                Ct);
            var replace = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    return node.Client.ScheduleAsync(new PlainJob("p2", 2), t2, new EnqueueOptions { UniqueKey = key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule }, Ct);
                },
                Ct);
            var promoted = (await promotion).Promoted;
            var result = await replace;

            result.Should().Be(new EnqueueResult(holder, WasDuplicate: true), $"round {round}");
            var job = store.Job(holder);
            if (promoted.Contains(holder))
            {
                (job.State, job.ScheduledAt).Should().Be((JobState.Enqueued, (DateTimeOffset?)t1), $"round {round}: the call found the holder enqueued and changed nothing");
                untouched++;
            }
            else
            {
                (job.State, job.ScheduledAt).Should().Be((JobState.Scheduled, (DateTimeOffset?)t2), $"round {round}: the call moved the holder before it was due");
                moved++;
            }
        }

        moved.Should().BePositive("some rounds must reach the store before promotion for the race to say anything");
        untouched.Should().BePositive("some rounds must reach the store after promotion for the race to say anything");
        (await KeyHolders.AllJobsAsync(store)).Should().HaveCount(200, "no call created a job");
        node.Logged("DuplicateJobRescheduled").Should().HaveCount(moved);
        node.Logged("DuplicateJobIgnored").Should().HaveCount(untouched);
    }

    [Fact]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "INV-100")]
    public async Task TwoReplaceCallsRacingFromTwoNodes_LeaveTheHolderAtOneOfTheirTimes_DueOnlyThen()
    {
        var clock = new ManualClock(KeyTest.StoreStart);
        var store = new InMemoryJobStore(clock);
        await using var nodeA = await JobNode.StartAsync(store, clock: KeyTest.StoreStart);
        await using var nodeB = await JobNode.StartAsync(store, clock: KeyTest.StoreStart);

        for (var round = 0; round < 100; round++)
        {
            var key = $"race-{round}";
            var options = new EnqueueOptions { UniqueKey = key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule };
            var (t1, t2, t3) = (clock.Now.AddHours(1), clock.Now.AddHours(2), clock.Now.AddHours(3));
            var holder = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", scheduledAt: t1, uniqueKey: key), "client", Ct)).JobId;
            using var start = new Barrier(2);

            var calls = new[] { (nodeA, t2), (nodeB, t3) }.Select(call => Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    return call.Item1.Client.ScheduleAsync(new PlainJob("p2", 2), call.Item2, options, Ct);
                },
                Ct)).ToList();
            var results = await Task.WhenAll(calls);

            results.Should().AllBeEquivalentTo(new EnqueueResult(holder, WasDuplicate: true), $"round {round}");
            var final = store.Job(holder).ScheduledAt;
            final.Should().BeOneOf([t2, t3], $"round {round}: one of the two calls moved it last");
            clock.Now = t2;
            var atT2 = (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
            clock.Now = t3;
            var atT3 = (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
            (atT2.Contains(holder), atT3.Contains(holder)).Should().Be((final == t2, final == t3), $"round {round}: it is due only at its final time");
        }

        (await KeyHolders.AllJobsAsync(store)).Should().HaveCount(100, "no call created a job");
    }
}
