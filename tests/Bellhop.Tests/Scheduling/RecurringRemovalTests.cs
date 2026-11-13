using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator removes recurring jobs through <see cref="IRecurringJobManager.RemoveAsync"/>: a job defined at runtime,
/// or an orphaned one of any origin. A job defined in code or configuration that is not orphaned would be re-created at
/// the next start, so its removal is refused.
/// </summary>
public sealed class RecurringRemovalTests
{
    private static readonly DateTimeOffset StoreNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-213")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task RemovingARuntimeJob_DeletesIt_SoItIsNoLongerListed(RecurringJobState state)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.AddAsync<PlainJob>("tenant-8-export", "0 * * * *", ct: Ct);
        if (state == RecurringJobState.Paused)
        {
            await op.Manager.PauseAsync("tenant-7-export", Ct);
        }

        (await op.Manager.RemoveAsync("tenant-7-export", Ct)).Should().BeTrue();

        (await op.Manager.ListAsync(Ct)).Select(j => j.Name).Should().Equal("tenant-8-export");
        op.Memory.FindDueRecurringJobs(StoreNow.AddYears(1)).Should().NotContain("tenant-7-export");
        var removed = op.Node.Logged("RecurringJobRemovedByOperator").Should().ContainSingle().Subject;
        (removed.Level, removed.EventId.Id).Should().Be((LogLevel.Information, 2112));
        removed.Message.Should().Contain("\"tenant-7-export\"").And.Contain(state.ToString());
    }

    [Theory]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "INV-206")]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Paused)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Paused)]
    public async Task RemovingAnOrphanedJobOfAnyOrigin_DeletesIt(RecurringJobOrigin origin, RecurringJobState before)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", StoreNow) with
        {
            Origin = origin,
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = before,
        });

        (await op.Manager.RemoveAsync("nightly-cleanup", Ct)).Should().BeTrue();

        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-203")]
    public async Task ARemovedOrphanedCodeDefinedJob_IsCreatedAgain_WhenANodeThatDeclaresItStarts()
    {
        var release = new Release(("nightly-cleanup", Cron.Daily(3), new PlainJob("ops", 1), null));
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Memory.AddDirectlyAsync(release["nightly-cleanup"].Create(StoreNow) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Paused,
        });
        await op.Manager.RemoveAsync("nightly-cleanup", Ct);
        op.StoreClock.Now = At(2026, 11, 11, 5);

        await using var worker = await JobNode.StartAsync(op.Memory, worker: true, claims: false, configure: release.Configure);

        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().BeEquivalentTo(
            release["nightly-cleanup"].Create(op.StoreClock.Now),
            o => o.Excluding(j => j.Version),
            "it is created as new: Active, from the code, next due from now");
    }

    [Theory]
    [Trait("Req", "INV-206")]
    [Trait("Req", "SCN-212")]
    [Trait("Req", "REQ-213")]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Paused)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Paused)]
    public async Task RemovingACodeOrConfigurationDefinedJobThatIsNotOrphaned_IsRefusedAsItWouldBeRecreated_AndChangesNothing(
        RecurringJobOrigin origin, RecurringJobState state)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", StoreNow) with { Origin = origin, State = state });

        var act = () => op.Manager.RemoveAsync("nightly-cleanup", Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        (rejection.Reason, rejection.RecurringJobName, rejection.Origin)
            .Should().Be((RecurringJobRejection.WouldBeRecreated, "nightly-cleanup", (RecurringJobOrigin?)origin));
        rejection.Message.Should().Contain("\"nightly-cleanup\"").And.Contain("would be re-created at the next start");
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(stored, "its state, nextRunAt and definition are unchanged");
        op.Node.Logged("RecurringJobRemovedByOperator").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-213")]
    public async Task RemovingANameThatIsNotStored_ReturnsFalse_SoARetriedRemovalIsHarmless()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.AddAsync<PlainJob>("tenant-8-export", "0 * * * *", ct: Ct);
        await op.Manager.RemoveAsync("tenant-7-export", Ct);

        (await op.Manager.RemoveAsync("tenant-7-export", Ct)).Should().BeFalse();
        (await op.Manager.RemoveAsync("never-stored", Ct)).Should().BeFalse();

        (await op.StoredAsync()).Select(j => j.Name).Should().Equal("tenant-8-export");
    }

    [Fact]
    [Trait("Req", "INV-206")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-206")]
    public async Task ARemovalThatReadTheJobOrphaned_AndLosesToARestore_DeletesNothing_AndIsRefusedWhenTriedAgain()
    {
        var release = new Release(("nightly-cleanup", Cron.Daily(3), new PlainJob("ops", 1), null));
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Memory.AddDirectlyAsync(release["nightly-cleanup"].Create(StoreNow) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Paused,
        });

        // A worker node that declares the job runs again, and its scheduler pass restores the job before the removal writes.
        op.Store.BeforeRecurringWrite = async _ =>
        {
            op.Store.BeforeRecurringWrite = null;
            await ((IJobStore)op.Memory).RecordHeartbeatAsync(release.Heartbeat("node-b"), Ct);
            await release.Reconciler().ReconcilePassAsync(op.Memory, Ct);
        };

        var act = () => op.Manager.RemoveAsync("nightly-cleanup", Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Changed);
        var restored = (await op.Memory.RecurringAsync("nightly-cleanup"))!;
        (restored.Origin, restored.State).Should().Be((RecurringJobOrigin.Code, RecurringJobState.Paused), "the restore stands");
        op.Node.Logged("RecurringWriteLost").Should().ContainSingle().Which.EventId.Id.Should().Be(2106);

        (await FluentActions.Awaiting(() => op.Manager.RemoveAsync("nightly-cleanup", Ct)).Should().ThrowAsync<RecurringJobRejectedException>())
            .Which.Reason.Should().Be(RecurringJobRejection.WouldBeRecreated, "read again, it is a code-defined job that is not orphaned");
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(restored);
    }
}
