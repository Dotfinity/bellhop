using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

[Recurring("catch-up-3", "0 4 * * *", MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 3)]
public sealed record CatchUpJob : IJob;

[Recurring("catch-up-none", "0 4 * * *", MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 0)]
public sealed record NoCatchUpJob : IJob;

/// <summary>
/// RunAll's maximum, MaxRunAllOccurrences: kept by every way a recurring job is defined and by the definition hash, from
/// 1 to 1000, 1 by default, and refused with any other misfire policy, so no setting is silently ignored.
/// </summary>
public sealed class RunAllMaximumTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-208")]
    public async Task AddingUnderRunAll_StoresItsMaximum_AndOneWhenNoneIsGiven()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        await op.Manager.AddAsync<PlainJob>("run-all-5", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 5 }, ct: Ct);
        await op.Manager.AddAsync<PlainJob>("run-all", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll }, ct: Ct);

        (await op.StoredAsync()).Select(j => (j.Name, j.MisfirePolicy, j.MaxRunAllOccurrences)).Should().Equal(
            ("run-all", MisfirePolicy.RunAll, 1), ("run-all-5", MisfirePolicy.RunAll, 5));
    }

    [Theory]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-209")]
    [InlineData(MisfirePolicy.RunAll, 0, "MaxRunAllOccurrences 0 is not from 1 to 1000")]
    [InlineData(MisfirePolicy.RunAll, 1001, "MaxRunAllOccurrences 1001 is not from 1 to 1000")]
    [InlineData(MisfirePolicy.RunOnce, 2, "the MisfirePolicy is RunOnce")]
    [InlineData(MisfirePolicy.Skip, 3, "the MisfirePolicy is Skip")]
    public async Task AddingWithAMaximumThatDoesNotFitThePolicy_IsRejectedSayingWhy_AndStoresNothing(MisfirePolicy policy, int max, string problem)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var options = new RecurringJobOptions { MisfirePolicy = policy, MaxRunAllOccurrences = max };

        foreach (var add in new Func<Task>[]
        {
            () => op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", options: options, ct: Ct),
            () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", "0 * * * *", options: options, ct: Ct),
        })
        {
            var rejection = (await add.Should().ThrowAsync<ArgumentException>()).Which;
            rejection.ParamName.Should().Be("options");
            rejection.Message.Should().Contain("\"tenant-7-export\"").And.Contain(problem).And.Contain("nothing was stored");
        }

        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-219")]
    public async Task EditingOnlyTheMaximum_StoresIt_AsAChange()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll }, ct: Ct);
        var before = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        await op.Manager.AddOrUpdateAsync<PlainJob>(
            "tenant-7-export", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 4 }, ct: Ct);

        var edited = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        edited.Should().BeEquivalentTo(before with { MaxRunAllOccurrences = 4 }, o => o.Excluding(j => j.Version));
        edited.Version.Should().NotBe(before.Version);
    }

    [Fact]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-219")]
    public async Task DeclaringIt_InEitherForm_StoresIt()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b
            .AddJob<CatchUpJob, NoopHandler<CatchUpJob>>()
            .AddRecurring<PlainJob>("catch-up-2", Cron.Daily(6), options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 2 }));

        (await store.RecurringAsync("catch-up-3"))!.MaxRunAllOccurrences.Should().Be(3);
        (await store.RecurringAsync("catch-up-2"))!.MaxRunAllOccurrences.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-219")]
    public void DeclaringAMaximumThatDoesNotFit_FailsTheHostNamingTheJob()
    {
        var attribute = () => TestNode.Create(b => b.AddWorker().AddJob<NoCatchUpJob, NoopHandler<NoCatchUpJob>>(), storedVersion: 1);
        var fluent = () => TestNode.Create(
            b => b.AddWorker().AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("nightly", "0 3 * * *", options: new RecurringJobOptions { MaxRunAllOccurrences = 2 }),
            storedVersion: 1);

        attribute.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("\"catch-up-none\"").And.Contain("MaxRunAllOccurrences 0 is not from 1 to 1000");
        fluent.Should().Throw<ArgumentException>().Which.Message.Should().Contain("\"nightly\"").And.Contain("the MisfirePolicy is RunOnce");
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-219")]
    public void TheDefinitionHash_CoversTheMaximum()
    {
        var plain = new Release(("catch-up", Cron.Daily(4), null, new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll }));
        var three = new Release(("catch-up", Cron.Daily(4), null, new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 3 }));

        three.HashOf("catch-up").Should().NotBe(plain.HashOf("catch-up"));
        three["catch-up"].Create(_storeNow).MaxRunAllOccurrences.Should().Be(3);
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task AStore_RefusesARecordWithAMaximumOutOfRange(int max)
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(_storeNow));
        var job = new RecurringJobRecord
        {
            Name = "catch-up", Origin = RecurringJobOrigin.Runtime, JobName = "PlainJob", Schedule = "0 * * * *",
            MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = max,
        };

        await FluentActions.Awaiting(() => store.AddRecurringJobAsync(job, Ct)).Should().ThrowAsync<ArgumentException>().WithMessage("*MaxRunAllOccurrences*");
    }
}
