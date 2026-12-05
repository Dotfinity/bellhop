using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The manager's add for a job type known only at run time, which the dashboard's launch page uses: it adds the same
/// runtime-defined job the generic add does, and refuses what the generic add refuses, with the same errors.
/// </summary>
public sealed class RecurringAddByTypeTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-208")]
    public async Task AddingByType_StoresTheActiveRuntimeJobTheGenericAddStores_WithNextRunAtFromNow()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var options = new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" };

        await Manager(op).AddAsync("by-type", "0 3 * * *", typeof(PlainJob), new PlainJob("tenant-7", 7), options, Ct);
        await op.Manager.AddAsync("generic", "0 3 * * *", new PlainJob("tenant-7", 7), options, Ct);

        var byType = (await op.Memory.RecurringAsync("by-type"))!;
        (byType.Origin, byType.State, byType.JobName, byType.Payload).Should().Be(
            (RecurringJobOrigin.Runtime, RecurringJobState.Active, PlainJobName, PayloadOf(new PlainJob("tenant-7", 7))));
        byType.NextRunAt.Should().Be(At(2026, 11, 11, 2), "03:00 in Berlin after the store's now is 02:00 UTC the next day");
        byType.Should().BeEquivalentTo((await op.Memory.RecurringAsync("generic"))!, o => o.Excluding(j => j.Name).Excluding(j => j.Version));
    }

    [Fact]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-208")]
    public async Task AddingByTypeWithoutAPayload_StoresNone()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        await Manager(op).AddAsync("no-payload", "0 * * * *", typeof(PlainJob), job: null, options: null, Ct);

        var job = (await op.Memory.RecurringAsync("no-payload"))!;
        (job.Payload, job.TimeMode, job.NextRunAt).Should().Be(((string?)null, TimeMode.Utc, (DateTimeOffset?)At(2026, 11, 10, 13)));
    }

    [Fact]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-208")]
    public async Task AddingByTypeATakenName_IsRejectedAsNameTaken_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared("nightly-export", _storeNow, "0 2 * * *"));
        var before = await op.StoredAsync();

        var act = () => Manager(op).AddAsync("nightly-export", "0 * * * *", typeof(PlainJob), new PlainJob("tenant-7", 7), null, Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        (rejection.Reason, rejection.RecurringJobName).Should().Be((RecurringJobRejection.NameTaken, "nightly-export"));
        (await op.StoredAsync()).Should().Equal(before, "a rejected add stores and changes nothing");
    }

    [Fact]
    [Trait("Req", "REQ-322")]
    public async Task AddingByType_AnUnregisteredTypeOrAPayloadOfAnotherType_IsRefused_AndStoresNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var unregistered = () => Manager(op).AddAsync("unregistered", "0 * * * *", typeof(string), "text", null, Ct);
        var mismatched = () => Manager(op).AddAsync("mismatched", "0 * * * *", typeof(PlainJob), new BlobJob("data"), null, Ct);

        (await unregistered.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("System.String is not registered").And.Contain("\"unregistered\"");
        await mismatched.Should().ThrowAsync<ArgumentException>();
        (await op.StoredAsync()).Should().BeEmpty();
    }

    private static RecurringJobManager Manager(RecurringOperator op) => (RecurringJobManager)op.Manager;
}
