using Bellhop.Queues;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator pauses and resumes recurring jobs of every origin through <see cref="IRecurringJobManager"/>. A pause
/// keeps nextRunAt; a resume computes it from the store's now, so instants that fell due while paused are dropped.
/// </summary>
public sealed class RecurringPauseResumeTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-211")]
    [InlineData(RecurringJobOrigin.Runtime)]
    [InlineData(RecurringJobOrigin.Code)]
    [InlineData(RecurringJobOrigin.Configuration)]
    public async Task PausingAnActiveJobOfAnyOrigin_MarksItPaused_AndKeepsNextRunAt(RecurringJobOrigin origin)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", _storeNow) with
        {
            Origin = origin,
            DefinitionHash = origin == RecurringJobOrigin.Runtime ? null : "some-release",
        });
        op.StoreClock.Now = At(2026, 11, 10, 14);

        (await op.Manager.PauseAsync("nightly-cleanup", Ct)).Should().BeTrue();

        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().BeEquivalentTo(
            stored with { State = RecurringJobState.Paused },
            o => o.Excluding(j => j.Version),
            "a pause changes the state only");
        op.Memory.FindDueRecurringJobs(_storeNow.AddYears(1)).Should().NotContain("nightly-cleanup", "a paused job is never due");
        var paused = op.Node.Logged("RecurringJobPaused").Should().ContainSingle().Subject;
        (paused.Level, paused.EventId.Id).Should().Be((LogLevel.Information, 2113));
    }

    [Theory]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-204")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APausedCodeDefinedJob_StaysPaused_WhenANodeStarts_WithChangedOrUnchangedCode(bool codeChanged)
    {
        var release = new Release(("nightly-cleanup", Cron.Daily(3), new PlainJob("ops", 1), null));
        var next = codeChanged ? new Release(("nightly-cleanup", Cron.Daily(3), new PlainJob("ops", 2), null)) : release;
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(release["nightly-cleanup"].Create(_storeNow));
        await op.Manager.PauseAsync("nightly-cleanup", Ct);

        await using var worker = await JobNode.StartAsync(op.Memory, worker: true, claims: false, configure: next.Configure);

        var job = (await op.Memory.RecurringAsync("nightly-cleanup"))!;
        (job.State, job.DefinitionHash).Should().Be((RecurringJobState.Paused, next.HashOf("nightly-cleanup")));
    }

    [Fact]
    [Trait("Req", "REQ-214")]
    public async Task PausingAPausedJob_ReturnsFalse_AndWritesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("tenant-7-export", Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        (await op.Manager.PauseAsync("tenant-7-export", Ct)).Should().BeFalse();

        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored);
        op.Node.Logged("RecurringJobUnchanged").Should().ContainSingle().Which.EventId.Id.Should().Be(2115);
    }

    [Fact]
    [Trait("Req", "REQ-215")]
    public async Task AnHourlyJobPausedAt0110AndResumedAt0430_IsActiveNextAt0500_WithNothingCaughtUp()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 11, 10, 0, 30));
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        op.StoreClock.Now = At(2026, 11, 10, 1, 10);
        await op.Manager.PauseAsync("tenant-7-export", Ct);
        op.StoreClock.Now = At(2026, 11, 10, 4, 30);

        (await op.Manager.ResumeAsync("tenant-7-export", Ct)).Should().BeTrue();

        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        (job.State, job.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 10, 5)));
        op.Memory.FindDueRecurringJobs(At(2026, 11, 10, 5).AddTicks(-1))
            .Should().NotContain("tenant-7-export", "02:00, 03:00 and 04:00 fell due while it was paused and are dropped");
        var resumed = op.Node.Logged("RecurringJobResumed").Should().ContainSingle().Subject;
        (resumed.Level, resumed.EventId.Id).Should().Be((LogLevel.Information, 2114));
    }

    [Fact]
    [Trait("Req", "REQ-215")]
    public async Task ResumingUnderTheMaintenancePause_StillMarksTheJobActive_WithNextRunAtFromNow()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("tenant-7-export", Ct);
        await op.Node.Host.Services.GetRequiredService<IQueueManager>().StartMaintenanceAsync(Ct);
        op.StoreClock.Now = At(2026, 11, 10, 15, 20);

        (await op.Manager.ResumeAsync("tenant-7-export", Ct)).Should().BeTrue();

        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        (job.State, job.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 10, 16)));
    }

    [Theory]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "REQ-211")]
    [InlineData(RecurringJobOrigin.Code)]
    [InlineData(RecurringJobOrigin.Configuration)]
    public async Task ResumingAPausedCodeOrConfigurationDefinedJob_IsAllowed(RecurringJobOrigin origin)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", _storeNow, "0 3 * * *") with { Origin = origin, State = RecurringJobState.Paused });
        op.StoreClock.Now = At(2026, 11, 11, 4);

        (await op.Manager.ResumeAsync("nightly-cleanup", Ct)).Should().BeTrue();

        var job = (await op.Memory.RecurringAsync("nightly-cleanup"))!;
        (job.State, job.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 12, 3)));
    }

    [Fact]
    [Trait("Req", "REQ-215")]
    public async Task ResumingAnActiveJob_ReturnsFalse_AndWritesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        op.StoreClock.Now = At(2026, 11, 10, 15, 20);

        (await op.Manager.ResumeAsync("tenant-7-export", Ct)).Should().BeFalse();

        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored, "an Active job keeps its nextRunAt");
    }

    [Theory]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PausingOrResumingAnOrphanedJob_IsRejectedAsOrphaned_AndChangesNothing(bool pause)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", _storeNow) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = pause ? RecurringJobState.Active : RecurringJobState.Paused,
        });

        Func<Task<bool>> act = pause ? () => op.Manager.PauseAsync("nightly-cleanup", Ct) : () => op.Manager.ResumeAsync("nightly-cleanup", Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        (rejection.Reason, rejection.Origin).Should().Be((RecurringJobRejection.Orphaned, (RecurringJobOrigin?)RecurringJobOrigin.Code));
        rejection.Message.Should().Contain("\"nightly-cleanup\"").And.Contain("orphaned");
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-215")]
    public async Task ResumingAJobWhoseScheduleThisNodeCannotRead_FailsNamingTheJob_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("full-moon", _storeNow) with
        {
            Schedule = "at every full moon",
            State = RecurringJobState.Paused,
        });

        var act = () => op.Manager.ResumeAsync("full-moon", Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("\"full-moon\"").And.Contain("at every full moon");
        (await op.Memory.RecurringAsync("full-moon")).Should().Be(stored);
    }
}
