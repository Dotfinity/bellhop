using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// What <see cref="IRecurringJobManager"/> lets an operator do with a job defined in configuration: exactly what it lets
/// them do with one defined in code. Each job is stored as a node with its entry stores it.
/// </summary>
public sealed class ConfiguredRecurringManagerTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-212")]
    public async Task AnEditOfAJobMarkedAllowRuntimeOverride_IsStored_KeepingItsOriginHashAndPoliciesOfConfiguration()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await StoreAsync(op, Plain("r1", "0 3 * * *", ("AllowRuntimeOverride", "true"), ("OrphanPolicy", "Delete"), Payload(new PlainJob("ops", 1))));
        op.StoreClock.Now = At(2026, 11, 10, 12, 40);

        var added = await op.Manager.AddOrUpdateAsync("r1", "*/15 * * * *", new PlainJob("ops", 2), ct: Ct);

        added.Should().BeFalse("the stored job was updated");
        var edited = (await op.Memory.RecurringAsync("r1"))!;
        edited.Should().BeEquivalentTo(
            stored with { Schedule = "*/15 * * * *", Payload = PayloadOf(new PlainJob("ops", 2)), NextRunAt = At(2026, 11, 10, 12, 45) },
            o => o.Excluding(j => j.Version),
            "the edit lasts until the entry changes: its origin, hash, orphan policy and AllowRuntimeOverride are the entry's");
        (edited.Origin, edited.DefinitionHash).Should().Be((RecurringJobOrigin.Configuration, stored.DefinitionHash));
    }

    [Fact]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    public async Task AnEditOfAJobNotMarkedAllowRuntimeOverride_IsRejectedAsDefinedInConfiguration_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await StoreAsync(op, Plain("r1", "0 3 * * *"));

        var act = () => op.Manager.AddOrUpdateAsync<PlainJob>("r1", "*/15 * * * *", ct: Ct);

        var rejected = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        (rejected.Reason, rejected.Origin).Should().Be((RecurringJobRejection.DefinedInConfiguration, (RecurringJobOrigin?)RecurringJobOrigin.Configuration));
        rejected.Message.Should().Contain("\"r1\" is defined in configuration and not marked AllowRuntimeOverride")
            .And.Contain("Bellhop:RecurringJobs")
            .And.Contain("can still be paused and resumed");
        (await op.StoredAsync()).Should().Equal([stored]);
    }

    [Fact]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "REQ-226")]
    public async Task AJobNotMarkedAllowRuntimeOverride_CanStillBePausedResumedAndTriggeredNow()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await StoreAsync(op, Plain("r1", "0 * * * *"));

        (await op.Manager.PauseAsync("r1", Ct)).Should().BeTrue();
        (await op.Memory.RecurringAsync("r1"))!.State.Should().Be(RecurringJobState.Paused);
        op.StoreClock.Now = At(2026, 11, 10, 14, 10);
        (await op.Manager.ResumeAsync("r1", Ct)).Should().BeTrue();
        var resumed = (await op.Memory.RecurringAsync("r1"))!;
        (resumed.State, resumed.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 10, 15)));
        var occurrence = await op.Manager.TriggerAsync("r1", ct: Ct);

        occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        (await op.Memory.RecurringAsync("r1"))!.Origin.Should().Be(RecurringJobOrigin.Configuration);
    }

    [Theory]
    [Trait("Req", "INV-206")]
    [Trait("Req", "INV-209")]
    [InlineData(RecurringJobState.Active, false)]
    [InlineData(RecurringJobState.Paused, false)]
    [InlineData(RecurringJobState.Active, true)]
    public async Task RemovingAJobThatIsNotOrphaned_IsRefusedAsItWouldBeRecreated_AndChangesNothing(RecurringJobState state, bool allowOverride)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await StoreAsync(op, Plain("r1", "0 3 * * *", ("AllowRuntimeOverride", allowOverride ? "true" : null)));
        if (state == RecurringJobState.Paused)
        {
            await op.Manager.PauseAsync("r1", Ct);
            stored = (await op.Memory.RecurringAsync("r1"))!;
        }

        var act = () => op.Manager.RemoveAsync("r1", Ct);

        var rejected = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        rejected.Reason.Should().Be(RecurringJobRejection.WouldBeRecreated);
        rejected.Message.Should().Contain("would be re-created at the next start");
        (await op.StoredAsync()).Should().Equal([stored]);
    }

    [Fact]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "INV-209")]
    public async Task RemovingAnOrphanedJob_DeletesIt_ButEditingItIsRejectedAsOrphaned()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await StoreAsync(op, Plain("r1", "0 3 * * *", ("AllowRuntimeOverride", "true")));
        await op.Memory.EditDirectlyAsync("r1", j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active });

        var edit = () => op.Manager.AddOrUpdateAsync<PlainJob>("r1", "*/15 * * * *", ct: Ct);
        (await edit.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Orphaned);

        (await op.Manager.RemoveAsync("r1", Ct)).Should().BeTrue();
        (await op.StoredAsync()).Should().BeEmpty();
    }

    /// <summary>Stores the job an entry declares, as a worker node with it creates it at the store's time.</summary>
    private static async Task<RecurringJobRecord> StoreAsync(RecurringOperator op, Dictionary<string, string?> settings)
    {
        var name = Read(settings).Entries.Single().Name;
        return await op.Memory.AddDirectlyAsync(Declared(settings, name).Create(op.StoreClock.Now));
    }
}
