using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Storage;

public sealed class InMemoryJobStoreTests
{
    private static readonly DateTimeOffset _start = new(2026, 11, 10, 9, 30, 0, TimeSpan.Zero);
    private static readonly string[] _ids = ["j1", "j2", "j3", "j10", "j_1", "a"];
    private static readonly string[] _names = ["tag", "Tag", "correlation-id"];
    private static readonly string[] _values = ["vip", "VIP", "eu"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-12")]
    public async Task StoreClock_IsTheFakeTime_AndMovesOnlyWhenTheFakeTimeIsAdvanced()
    {
        var time = new FakeTimeProvider(_start);
        IJobStore store = new InMemoryJobStore(time);

        (await store.GetUtcNowAsync(Ct)).Should().Be(_start);

        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        (await store.GetUtcNowAsync(Ct)).Should().Be(_start, "real time passing does not move the store's clock");

        time.Advance(TimeSpan.FromHours(3));
        (await store.GetUtcNowAsync(Ct)).Should().Be(_start.AddHours(3));
    }

    [Fact]
    [Trait("Req", "TECH-12")]
    public async Task StoreClock_IsReportedWithAZeroOffset()
    {
        var local = new DateTimeOffset(2026, 11, 10, 11, 30, 0, TimeSpan.FromHours(2));
        IJobStore store = new InMemoryJobStore(new FixedClock(local));

        var now = await store.GetUtcNowAsync(Ct);

        now.Offset.Should().Be(TimeSpan.Zero);
        now.Should().Be(local);
    }

    [Fact]
    [Trait("Req", "TECH-12")]
    public void MissingTimeProvider_IsRejected() =>
        FluentActions.Invoking(() => new InMemoryJobStore(null!)).Should().Throw<ArgumentNullException>();

    [Fact]
    [Trait("Req", "TECH-12")]
    public async Task CancelledClockRead_Throws()
    {
        IJobStore store = new InMemoryJobStore(new FakeTimeProvider(_start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.GetUtcNowAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-43")]
    [Trait("Req", "TECH-12")]
    public async Task WithoutCalls_NothingInTheStoreChanges_HoweverFarTimeAdvances()
    {
        var time = new FakeTimeProvider(_start);
        IJobStore store = new InMemoryJobStore(time);
        var random = new Random(7);
        for (var i = 0; i < 40; i++)
        {
            await store.AddAsync(new JobId(random.Pick(_ids)), random.Pick(_names), random.Pick(_values), Ct);
        }

        var before = await Snapshot(store);

        foreach (var step in new[] { TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), TimeSpan.FromDays(400), TimeSpan.FromDays(3650) })
        {
            time.Advance(step);
            (await Snapshot(store)).Should().Equal(before, $"only calls change the store, and {step} passed");
        }
    }

    [Fact]
    [Trait("Req", "TECH-43")]
    public async Task SameCallsWithTheSameFakeTime_GiveTheSameResults_OnTwoNewStores()
    {
        await RandomCases.ForAllAsync(200, async random =>
        {
            var calls = RandomCalls(random);

            var first = await Run(calls);
            var second = await Run(calls);

            second.Should().Equal(first);
        });
    }

    [Fact]
    [Trait("Req", "TECH-43")]
    public async Task TwoStores_ShareNothing()
    {
        IJobStore a = new InMemoryJobStore(new FakeTimeProvider(_start));
        IJobStore b = new InMemoryJobStore(new FakeTimeProvider(_start.AddDays(1)));

        await a.AddAsync(new JobId("j1"), "tag", "vip", Ct);

        (await b.CountAsync("tag", "vip", Ct)).Should().Be(0);
        (await b.GetUtcNowAsync(Ct)).Should().Be(_start.AddDays(1));
        (await a.GetUtcNowAsync(Ct)).Should().Be(_start);
    }

    // The store orders equal due times by job id, so the seek for the next due time must take in every id at each end.
    [Fact]
    [Trait("Req", "TECH-43")]
    [Trait("Req", "REQ-122")]
    public async Task NextDueTime_PassesEveryIdDueNow_AndReachesEveryIdATickLater_AndAtTheLookAheadsEnd()
    {
        var clock = new ManualClock(_start);
        var store = new InMemoryJobStore(clock);
        var lookAhead = TimeSpan.FromSeconds(10);
        var dueNow = Enumerable.Range(0, 3).Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: _start)).ToList();
        var tickLater = new[]
        {
            store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: _start.AddTicks(1)),
            store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: _start.AddTicks(1)),
        };
        var atTheEnd = _start.AddTicks(1) + lookAhead;
        store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: atTheEnd);
        store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Scheduled, scheduledAt: atTheEnd);

        var first = await store.PromoteDueJobsAsync(1, lookAhead, "test-node", Ct);
        var rest = await store.PromoteDueJobsAsync(100, lookAhead, "test-node", Ct);

        first.Promoted.Should().Equal(dueNow[0]);
        first.NextDueIn.Should().Be(TimeSpan.FromTicks(1), "the jobs due now that the full batch left are due, not next");
        rest.Promoted.Should().Equal(dueNow.Skip(1));
        rest.NextDueIn.Should().Be(TimeSpan.FromTicks(1));

        clock.Now = _start.AddTicks(1);
        var later = await store.PromoteDueJobsAsync(100, lookAhead, "test-node", Ct);
        later.Promoted.Should().Equal(tickLater);
        later.NextDueIn.Should().Be(lookAhead, "both jobs due at the look-ahead's end are within it");
        (await store.PromoteDueJobsAsync(100, lookAhead - TimeSpan.FromTicks(1), "test-node", Ct)).NextDueIn
            .Should().BeNull("both are a tick beyond a look-ahead a tick shorter");
    }

    [Fact]
    [Trait("Req", "TECH-43")]
    public void InMemoryStore_ShipsInTheCorePackage() =>
        typeof(InMemoryJobStore).Assembly.Should().BeSameAs(typeof(IJob).Assembly);

    private static List<Func<IJobStore, FakeTimeProvider, Task<string>>> RandomCalls(Random random)
    {
        var calls = new List<Func<IJobStore, FakeTimeProvider, Task<string>>>();
        for (var step = random.Next(80); step > 0; step--)
        {
            var id = new JobId(random.Pick(_ids));
            var name = random.Pick(_names);
            var value = random.Pick(_values);
            var size = random.Next(1, 4);
            JobId? after = random.Chance() ? null : new JobId(random.Pick(_ids));
            var advance = TimeSpan.FromMilliseconds(random.Next(1, 100_000));

            calls.Add(random.Next(6) switch
            {
                0 => async (store, _) => $"add {id} {name} {value}: {await store.AddAsync(id, name, value, Ct)}",
                1 => async (store, _) => $"remove {id} {name} {value}: {await store.RemoveAsync(id, name, value, Ct)}",
                2 => async (store, _) =>
                    $"query {name} {value} {size} {after}: {string.Join(',', await store.QueryAsync(name, value, new JobIndexPage(size, after), Ct))}",
                3 => async (store, _) => $"count {name} {value}: {await store.CountAsync(name, value, Ct)}",
                4 => async (store, _) => $"now: {(await store.GetUtcNowAsync(Ct)).ToString("O", CultureInfo.InvariantCulture)}",
                _ => (_, time) =>
                {
                    time.Advance(advance);
                    return Task.FromResult($"advance {advance}");
                },
            });
        }

        return calls;
    }

    private static async Task<List<string>> Run(List<Func<IJobStore, FakeTimeProvider, Task<string>>> calls)
    {
        var time = new FakeTimeProvider(_start);
        IJobStore store = new InMemoryJobStore(time);
        var trace = new List<string>();
        foreach (var call in calls)
        {
            trace.Add(await call(store, time));
        }

        trace.AddRange(await Snapshot(store));
        return trace;
    }

    private static async Task<List<string>> Snapshot(IJobIndex index)
    {
        var lines = new List<string>();
        foreach (var name in _names)
        {
            foreach (var value in _values)
            {
                var page = await index.QueryAsync(name, value, new JobIndexPage(JobIndexPage.MaxSize), Ct);
                lines.Add($"{name}={value} [{await index.CountAsync(name, value, Ct)}]: {string.Join(',', page)}");
            }
        }

        return lines;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
