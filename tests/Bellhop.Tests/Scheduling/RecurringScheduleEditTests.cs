using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The dashboard's edit of a stored recurring job, <see cref="RecurringJobManager.EditScheduleAsync"/>: only the
/// schedule, time mode and zone change, of the job as each attempt reads it, through the same compare-and-set as every
/// edit; and <see cref="RecurringJobManager.FindScheduleProblem"/>, the check it and the dashboard's boundary share.
/// </summary>
public sealed class RecurringScheduleEditTests
{
    private const string _name = "tenant-7-export";

    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static readonly RecurringJobOptions _policies = new()
    {
        OverlapPolicy = OverlapPolicy.Queue,
        MaxQueuedOccurrences = 3,
        MisfirePolicy = MisfirePolicy.RunAll,
        MaxRunAllOccurrences = 4,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, TimeMode, string?, DateTimeOffset> Edits() => new()
    {
        { "0 8 * * *", TimeMode.Utc, null, At(2026, 11, 11, 8) },
        { "30 9 * * *", TimeMode.Local, "Asia/Kolkata", At(2026, 11, 11, 4) },
        { "0 * * * *", TimeMode.Local, "Asia/Kolkata", At(2026, 11, 10, 14, 30) },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "REQ-310")]
    public async Task OfARuntimeJob_ChangesOnlyItsSchedule_KeepingItsPayloadAndPolicies_AndRunsFromNow(
        string schedule, TimeMode mode, string? zone, DateTimeOffset expected)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), _policies, Ct);
        var before = (await op.Memory.RecurringAsync(_name))!;

        // The hourly 13:00 instant has passed and nothing triggered it.
        op.StoreClock.Now = At(2026, 11, 10, 13, 40);

        (await Edit(op).EditScheduleAsync(_name, schedule, mode, zone, Ct)).Should().BeTrue("the edit was stored");

        var edited = (await op.Memory.RecurringAsync(_name))!;
        edited.Should().BeEquivalentTo(
            before with { Schedule = schedule, TimeMode = mode, TimeZone = zone, NextRunAt = expected },
            o => o.Excluding(j => j.Version),
            "the payload, the policies, the origin and the state are kept, and nextRunAt runs from the store's now");
        edited.Version.Should().NotBe(before.Version);
        op.Node.Logged("RecurringJobEdited").Should().ContainSingle().Which.Message.Should().Contain("Schedule changed: True");
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    public async Task WithTheStoredSchedule_ReturnsFalse_AndWritesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), _policies, Ct);
        await op.Manager.PauseAsync(_name, Ct);
        var stored = (await op.Memory.RecurringAsync(_name))!;
        op.StoreClock.Now = At(2026, 11, 10, 14);

        (await Edit(op).EditScheduleAsync(_name, "0 * * * *", TimeMode.Utc, null, Ct)).Should().BeFalse();

        (await op.Memory.RecurringAsync(_name)).Should().Be(stored, "not even the version moves");
        op.Node.Logged("RecurringJobEdited").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-310")]
    public async Task OfACodeDefinedJobMarkedAllowRuntimeOverride_StoresTheSchedule_AndKeepsWhatBelongsToTheCode()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared(_name, _storeNow, "0 3 * * *", new PlainJob("ops", 1), _policies with { AllowRuntimeOverride = true }));

        (await Edit(op).EditScheduleAsync(_name, "0 4 * * *", TimeMode.Local, "Europe/Berlin", Ct)).Should().BeTrue();

        (await op.Memory.RecurringAsync(_name)).Should().BeEquivalentTo(
            stored with { Schedule = "0 4 * * *", TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin", NextRunAt = At(2026, 11, 11, 3) },
            o => o.Excluding(j => j.Version),
            "its origin, hash, AllowRuntimeOverride, payload and policies are kept");
    }

    public static TheoryData<string, RecurringJobRejection> Refusals() => new()
    {
        { "not stored", RecurringJobRejection.NotFound },
        { "defined in code", RecurringJobRejection.DefinedInCode },
        { "defined in configuration", RecurringJobRejection.DefinedInConfiguration },
        { "orphaned", RecurringJobRejection.Orphaned },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-310")]
    public async Task OfAJobThatMayNotBeEdited_IsRejected_AndChangesNothing(string job, RecurringJobRejection reason)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var declared = Declared(_name, _storeNow, "0 3 * * *", new PlainJob("ops", 1));
        switch (job)
        {
            case "defined in code":
                await op.Memory.AddDirectlyAsync(declared);
                break;
            case "defined in configuration":
                await op.Memory.AddDirectlyAsync(declared with { Origin = RecurringJobOrigin.Configuration });
                break;
            case "orphaned":
                await op.Memory.AddDirectlyAsync(declared with
                {
                    AllowRuntimeOverride = true,
                    State = RecurringJobState.Orphaned,
                    StateBeforeOrphan = RecurringJobState.Active,
                });
                break;
        }

        var before = await op.StoredAsync();

        var act = () => Edit(op).EditScheduleAsync(_name, "0 4 * * *", TimeMode.Utc, null, Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>(job)).Which;
        (rejection.Reason, rejection.RecurringJobName).Should().Be((reason, _name));
        if (reason == RecurringJobRejection.DefinedInCode)
        {
            rejection.Message.Should().Contain("defined in code", "the dashboard shows this message");
        }

        (await op.StoredAsync()).Should().Equal(before, "nothing is changed, and a name that is not stored is not added");
    }

    public static TheoryData<string, TimeMode, string?, string> InvalidSchedules() => new()
    {
        { "0 3 * *", TimeMode.Utc, null, "4 fields" },
        { "0 3 * * *", TimeMode.Local, null, "IANA time zone" },
        { "0 3 * * *", TimeMode.Local, "  ", "IANA time zone" },
        { "0 3 * * *", TimeMode.Local, "Mars/Olympus_Mons", "Mars/Olympus_Mons" },
        { "0 3 * * *", TimeMode.Utc, "Europe/Berlin", "time mode is Utc" },
    };

    [Theory]
    [MemberData(nameof(InvalidSchedules))]
    [Trait("Req", "REQ-209")]
    public async Task WithAnInvalidScheduleOrZone_IsRefusedSayingWhatIsWrong_BeforeReadingTheStore(string schedule, TimeMode mode, string? zone, string problem)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var stored = (await op.Memory.RecurringAsync(_name))!;
        var reads = op.Store.RecurringReads;

        var act = () => Edit(op).EditScheduleAsync(_name, schedule, mode, zone, Ct);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain($"\"{_name}\"").And.Contain(problem);
        (await op.Memory.RecurringAsync(_name)).Should().Be(stored);
        op.Store.RecurringReads.Should().Be(reads, "the schedule is checked before the job is read");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-212")]
    public async Task ThatLosesItsCompareAndSet_ReadsTheJobAgain_AndKeepsThePayloadAndPoliciesWrittenMeanwhile()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), _policies, Ct);
        var landed = false;
        op.Store.BeforeRecurringWrite = async name =>
        {
            if (!landed)
            {
                landed = true;
                await op.Memory.EditDirectlyAsync(name, j => j with { Payload = PayloadOf(new PlainJob("tenant-7", 8)), OverlapPolicy = OverlapPolicy.Allow });
            }
        };

        (await Edit(op).EditScheduleAsync(_name, "0 8 * * *", TimeMode.Utc, null, Ct)).Should().BeTrue();

        var job = (await op.Memory.RecurringAsync(_name))!;
        (job.Schedule, job.Payload, job.OverlapPolicy, job.NextRunAt).Should().Be(
            ("0 8 * * *", PayloadOf(new PlainJob("tenant-7", 8)), OverlapPolicy.Allow, (DateTimeOffset?)At(2026, 11, 11, 8)),
            "no write is lost: the edit was made again on the job as the other write left it");
        op.Node.Logged("RecurringWriteLost").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-211")]
    public async Task ThatLosesItsCompareAndSetToAWriteThatOrphansTheJob_DecidesAnew_AndIsRejected()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared(_name, _storeNow, "0 3 * * *", new PlainJob("ops", 1), new RecurringJobOptions { AllowRuntimeOverride = true }));
        RecurringJobRecord? orphaned = null;
        op.Store.BeforeRecurringWrite = async name =>
            orphaned ??= await op.Memory.EditDirectlyAsync(name, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State });

        var act = () => Edit(op).EditScheduleAsync(_name, "0 4 * * *", TimeMode.Utc, null, Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Orphaned);
        (await op.Memory.RecurringAsync(_name)).Should().Be(orphaned, "the edit read the orphaned job again and made no write");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    public async Task ThatKeepsLosingItsCompareAndSet_GivesUpAfterTheLastAttempt_AsChanged()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var count = 0;
        op.Store.BeforeRecurringWrite = async name =>
            await op.Memory.EditDirectlyAsync(name, j => j with { Payload = PayloadOf(new PlainJob("tenant-7", ++count)) });

        var act = () => Edit(op).EditScheduleAsync(_name, "0 8 * * *", TimeMode.Utc, null, Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Changed);
        count.Should().Be(RecurringJobManager.MaxWriteAttempts);
        (await op.Memory.RecurringAsync(_name))!.Schedule.Should().Be("0 * * * *", "no attempt's edit landed");
    }

    public static TheoryData<string, TimeMode, string?> UsableSchedules() => new()
    {
        { "0 3 * * *", TimeMode.Utc, null },
        { "30 45 2 * * *", TimeMode.Utc, null },
        { "@every 00:15:00", TimeMode.Utc, null },
        { "0 3 * * *", TimeMode.Local, "Europe/Berlin" },
        { "0 9 * * 1-5", TimeMode.Local, "America/New_York" },
    };

    [Theory]
    [MemberData(nameof(UsableSchedules))]
    [Trait("Req", "REQ-209")]
    public void FindScheduleProblem_OfAScheduleThatReads_InAZoneThatResolves_IsNull(string schedule, TimeMode mode, string? zone) =>
        RecurringJobManager.FindScheduleProblem(schedule, mode, zone).Should().BeNull();

    [Theory]
    [MemberData(nameof(InvalidSchedules))]
    [Trait("Req", "REQ-209")]
    public void FindScheduleProblem_SaysWhatIsWrong_WithoutTheParameterName(string schedule, TimeMode mode, string? zone, string problem)
    {
        var found = RecurringJobManager.FindScheduleProblem(schedule, mode, zone);

        found.Should().Contain(problem);
        found.Should().NotContain("(Parameter", "the parameter's name means nothing to whoever reads the problem");
    }

    private static RecurringJobManager Edit(RecurringOperator op) =>
        (RecurringJobManager)op.Node.Host.Services.GetRequiredService<IRecurringJobManager>();
}
