using Bellhop.Scheduling;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator edits a stored recurring job through <see cref="IRecurringJobManager.AddOrUpdateAsync{TJob}"/>: a job
/// defined at runtime, or one defined in code and marked AllowRuntimeOverride. The store's clock is set apart from the
/// node's, so nextRunAt shows which clock decided it.
/// </summary>
public sealed class RecurringEditTests
{
    private static readonly DateTimeOffset StoreNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task EditingThePayloadAndPolicies_OfAnActiveRuntimeJob_StoresThem_KeepsItActive_AndKeepsNextRunAt()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var before = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        // Recomputed from now, nextRunAt would move from 13:00 to 14:00.
        op.StoreClock.Now = At(2026, 11, 10, 13, 20);

        var added = await op.Manager.AddOrUpdateAsync(
            "tenant-7-export",
            "0 * * * *",
            new PlainJob("tenant-7", 8),
            new RecurringJobOptions { MisfirePolicy = MisfirePolicy.Skip, OverlapPolicy = OverlapPolicy.Queue },
            Ct);

        added.Should().BeFalse("the stored job was updated");
        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        job.Should().BeEquivalentTo(
            before with { Payload = PayloadOf(new PlainJob("tenant-7", 8)), MisfirePolicy = MisfirePolicy.Skip, OverlapPolicy = OverlapPolicy.Queue },
            o => o.Excluding(j => j.Version),
            "the schedule did not change, so neither does nextRunAt");
        job.Version.Should().NotBe(before.Version);
        var edited = op.Node.Logged("RecurringJobEdited").Should().ContainSingle().Subject;
        (edited.Level, edited.EventId.Id).Should().Be((LogLevel.Information, 2111));
        edited.Message.Should().Contain("\"tenant-7-export\"").And.Contain("Schedule changed: False");
    }

    public static TheoryData<RecurringJobState, string, string?, DateTimeOffset> ScheduleEdits() => new()
    {
        { RecurringJobState.Active, "0 8 * * *", null, At(2026, 11, 11, 8) },
        { RecurringJobState.Paused, "0 8 * * *", null, At(2026, 11, 11, 8) },
        { RecurringJobState.Active, "0 * * * *", "Asia/Kolkata", At(2026, 11, 10, 14, 30) },
        { RecurringJobState.Paused, "0 * * * *", "Asia/Kolkata", At(2026, 11, 10, 14, 30) },
    };

    [Theory]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-227")]
    [MemberData(nameof(ScheduleEdits))]
    public async Task EditingTheScheduleOrZone_ComputesNextRunAtFromNow_KeepsTheState_AndCatchesNothingUp(
        RecurringJobState state, string schedule, string? zone, DateTimeOffset expected)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        if (state == RecurringJobState.Paused)
        {
            await op.Manager.PauseAsync("tenant-7-export", Ct);
        }

        // The hourly 13:00 instant has passed and nothing triggered it.
        op.StoreClock.Now = At(2026, 11, 10, 13, 40);
        var options = zone is null ? null : new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = zone };

        await op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", schedule, options: options, ct: Ct);

        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        (job.Schedule, job.TimeZone, job.State, job.NextRunAt).Should().Be((schedule, zone, state, (DateTimeOffset?)expected));
        op.Memory.FindDueRecurringJobs(expected.AddTicks(-1))
            .Should().NotContain("tenant-7-export", "the old schedule's 13:00 instant is not caught up");
        op.Node.Logged("RecurringJobEdited").Should().ContainSingle().Which.Message.Should().Contain("Schedule changed: True");
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-241")]
    public async Task EditingACodeDefinedJobMarkedAllowRuntimeOverride_StoresTheEdit_KeepsItsHash_AndTheEditSurvivesNodesOnTheSameCode()
    {
        var release = new Release((
            "nightly-cleanup",
            Cron.Daily(3),
            new PlainJob("ops", 1),
            new RecurringJobOptions { AllowRuntimeOverride = true, OrphanPolicy = OrphanPolicy.Delete }));
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        var stored = await op.Memory.AddDirectlyAsync(release["nightly-cleanup"].Create(StoreNow));

        await op.Manager.AddOrUpdateAsync("nightly-cleanup", "0 4 * * *", new PlainJob("ops", 2), ct: Ct);

        var edited = (await op.Memory.RecurringAsync("nightly-cleanup"))!;
        edited.Should().BeEquivalentTo(
            stored with { Schedule = "0 4 * * *", Payload = PayloadOf(new PlainJob("ops", 2)), NextRunAt = At(2026, 11, 11, 4) },
            o => o.Excluding(j => j.Version),
            "the origin, hash, orphan policy and AllowRuntimeOverride belong to the code and are kept");

        await using var worker = await JobNode.StartAsync(op.Memory, worker: true, claims: false, configure: release.Configure);
        await worker.RunHeartbeatsAsync();

        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(edited, "the node's code has the stored hash, so the operator's edit stands");
    }

    public static TheoryData<string, string, RecurringJobOptions?, PlainJob?> CodeEdits() => new()
    {
        { "the schedule", "0 4 * * *", null, new PlainJob("ops", 1) },
        { "the time mode and zone", "0 3 * * *", new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }, new PlainJob("ops", 1) },
        { "a policy", "0 3 * * *", new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Allow }, new PlainJob("ops", 1) },
        { "the payload", "0 3 * * *", null, new PlainJob("ops", 2) },
    };

    [Theory]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "SCN-205")]
    [Trait("Req", "REQ-212")]
    [MemberData(nameof(CodeEdits))]
    public async Task EditingACodeDefinedJobNotMarkedAllowRuntimeOverride_IsRejectedAsDefinedInCode_AndChangesNothing(
        string edit, string schedule, RecurringJobOptions? options, PlainJob? job)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", StoreNow, "0 3 * * *", new PlainJob("ops", 1)));

        var act = () => op.Manager.AddOrUpdateAsync("nightly-cleanup", schedule, job, options, Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>(edit)).Which;
        (rejection.Reason, rejection.RecurringJobName, rejection.Origin)
            .Should().Be((RecurringJobRejection.DefinedInCode, "nightly-cleanup", (RecurringJobOrigin?)RecurringJobOrigin.Code));
        rejection.Message.Should().Contain("\"nightly-cleanup\"").And.Contain("defined in code");
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(stored, "the definition, hash, state and nextRunAt are unchanged");
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task EditingAConfigurationDefinedJob_IsRejectedAsDefinedInConfiguration_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", StoreNow, options: new RecurringJobOptions { AllowRuntimeOverride = true }) with
        {
            Origin = RecurringJobOrigin.Configuration,
        });

        var act = () => op.Manager.AddOrUpdateAsync<PlainJob>("nightly-cleanup", "0 4 * * *", ct: Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Should().BeEquivalentTo(new
        {
            Reason = RecurringJobRejection.DefinedInConfiguration,
            Origin = (RecurringJobOrigin?)RecurringJobOrigin.Configuration,
        });
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task EditingAnOrphanedJob_IsRejectedAsOrphaned_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", StoreNow, options: new RecurringJobOptions { AllowRuntimeOverride = true }) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });

        var act = () => op.Manager.AddOrUpdateAsync<PlainJob>("nightly-cleanup", "0 4 * * *", ct: Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Orphaned);
        (await op.Memory.RecurringAsync("nightly-cleanup")).Should().Be(stored);
    }

    public static TheoryData<string, TimeMode, string?, string> InvalidEdits() => new()
    {
        { "0 3 * *", TimeMode.Utc, null, "4 fields" },
        { "0 3 * * *", TimeMode.Local, null, "IANA time zone" },
        { "0 3 * * *", TimeMode.Local, "Mars/Olympus_Mons", "Mars/Olympus_Mons" },
    };

    [Theory]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-212")]
    [MemberData(nameof(InvalidEdits))]
    public async Task EditingWithAnInvalidScheduleOrZone_IsRejectedSayingWhatIsWrong_AndChangesNothing(string schedule, TimeMode mode, string? zone, string problem)
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("tenant-7-export", Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        var act = () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", schedule, options: new RecurringJobOptions { TimeMode = mode, TimeZone = zone }, ct: Ct);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("\"tenant-7-export\"").And.Contain(problem);
        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored, "the definition, state and nextRunAt are unchanged");
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-233")]
    public async Task EditingOnlyTheQueuesMaximum_StoresIt_AndARefusedMaximumChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue }, ct: Ct);
        var before = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        (await op.Manager.AddOrUpdateAsync<PlainJob>(
            "tenant-7-export", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 }, ct: Ct))
            .Should().BeFalse("the stored job was updated");

        var edited = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        edited.Should().BeEquivalentTo(before with { MaxQueuedOccurrences = 3 }, o => o.Excluding(j => j.Version));
        edited.Version.Should().NotBe(before.Version, "a new maximum is a change");
        op.Node.Logged("RecurringJobEdited").Should().ContainSingle();

        var act = () => op.Manager.AddOrUpdateAsync<PlainJob>(
            "tenant-7-export", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Skip, MaxQueuedOccurrences = 3 }, ct: Ct);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("\"tenant-7-export\"").And.Contain("the OverlapPolicy is Skip");
        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(edited);
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task EditingWithAnotherJobType_IsRejected_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;

        var act = () => op.Manager.AddOrUpdateAsync<BareJob>("tenant-7-export", "0 4 * * *", ct: Ct);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("\"tenant-7-export\"").And.Contain(stored.JobName);
        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task EditingWithTheStoredDefinition_WritesNothing_AndReportsNoAdd()
    {
        await using var op = await RecurringOperator.StartAsync(StoreNow);
        await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        op.StoreClock.Now = At(2026, 11, 10, 14);

        (await op.Manager.AddOrUpdateAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct)).Should().BeFalse();

        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored, "not even the version moves");
        op.Node.Logged("RecurringJobEdited").Should().BeEmpty();
        var unchanged = op.Node.Logged("RecurringJobUnchanged").Should().ContainSingle().Subject;
        (unchanged.Level, unchanged.EventId.Id).Should().Be((LogLevel.Debug, 2115));
    }
}
