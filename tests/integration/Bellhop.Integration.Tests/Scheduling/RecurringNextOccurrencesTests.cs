using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator lists the stored recurring jobs and previews a job's next occurrences, computed from its stored schedule
/// in its own time zone, through <see cref="IRecurringJobManager"/>.
/// </summary>
public sealed class RecurringNextOccurrencesTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-230")]
    [InlineData(TimeMode.Local, "Europe/Berlin", 2)]
    [InlineData(TimeMode.Utc, null, 3)]
    public async Task TheNextThreeOccurrences_OfADailyJobAt0300_AreAt0300InItsZoneOnThreeDays_StartingAtNextRunAt(TimeMode mode, string? zone, int utcHour)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("nightly-export", "0 3 * * *", options: new RecurringJobOptions { TimeMode = mode, TimeZone = zone }, ct: Ct);

        var occurrences = await op.Manager.GetNextOccurrencesAsync("nightly-export", 3, Ct);

        occurrences.Should().Equal(At(2026, 11, 11, utcHour), At(2026, 11, 12, utcHour), At(2026, 11, 13, utcHour));
        occurrences[0].Should().Be((await op.Memory.RecurringAsync("nightly-export"))!.NextRunAt!.Value);
        occurrences.Should().AllSatisfy(o => o.Offset.Should().Be(TimeSpan.Zero, "they are instants"));
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-229")]
    public async Task TheNextOccurrences_AcrossTheEndOfDaylightSaving_KeepTheLocalTime()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 10, 23, 12));
        await op.Manager.AddAsync<PlainJob>(
            "nightly-export", "0 3 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }, ct: Ct);

        var occurrences = await op.Manager.GetNextOccurrencesAsync("nightly-export", 3, Ct);

        occurrences.Should().Equal(
            [At(2026, 10, 24, 1), At(2026, 10, 25, 2), At(2026, 10, 26, 2)],
            "03:00 is 01:00 UTC in summer time and 02:00 UTC once Berlin falls back on 25 October");
    }

    [Theory]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    [InlineData("30 2 * * *", 2026, 3, 27)]
    [InlineData("30 2 * * *", 2026, 10, 23)]
    [InlineData("0 * * * *", 2026, 3, 29)]
    [InlineData("0 * * * *", 2026, 10, 25)]
    public async Task TheNextOccurrences_AcrossADaylightSavingChange_AreTheSchedulesOwnOccurrencesInItsZone(string schedule, int year, int month, int day)
    {
        var now = At(year, month, day);
        await using var op = await RecurringOperator.StartAsync(now);
        await op.Manager.AddAsync<PlainJob>(
            "berlin", schedule, options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }, ct: Ct);

        var occurrences = await op.Manager.GetNextOccurrencesAsync("berlin", 48, Ct);

        occurrences.Should().Equal(Occurrences(Schedule.Parse(schedule), now, 48, Berlin));
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-212")]
    public async Task AfterARuntimeEditOfTheSchedule_TheNextOccurrencesFollowTheEditedSchedule()
    {
        var release = new Release(("nightly-export", Cron.Daily(3), null, new RecurringJobOptions { AllowRuntimeOverride = true }));
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(release["nightly-export"].Create(_storeNow));

        await op.Manager.AddOrUpdateAsync<PlainJob>("nightly-export", "0 */6 * * *", ct: Ct);

        (await op.Manager.GetNextOccurrencesAsync("nightly-export", 3, Ct))
            .Should().Equal(At(2026, 11, 10, 18), At(2026, 11, 11, 0), At(2026, 11, 11, 6));
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    public async Task ForAnActiveJobWhoseNextRunAtHasPassed_TheListStartsAtNextRunAt_TheOccurrenceStillToBeCreated()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        op.StoreClock.Now = At(2026, 11, 10, 15, 20);

        (await op.Manager.GetNextOccurrencesAsync("tenant-7-export", 3, Ct))
            .Should().Equal(At(2026, 11, 10, 13), At(2026, 11, 10, 14), At(2026, 11, 10, 15));
    }

    [Theory]
    [Trait("Req", "REQ-230")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Orphaned)]
    public async Task ForAPausedOrOrphanedJob_TheListStartsAfterNow_WhereAResumeOrRestoreWouldRunItFrom(RecurringJobState state)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared("nightly-cleanup", _storeNow) with
        {
            State = state,
            StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Active : null,
        });
        op.StoreClock.Now = At(2026, 11, 10, 15, 20);

        (await op.Manager.GetNextOccurrencesAsync("nightly-cleanup", 2, Ct)).Should().Equal(At(2026, 11, 10, 16), At(2026, 11, 10, 17));
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    public async Task AnIntervalSchedule_GivesOccurrencesOneIntervalApart()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("quarter-hourly", "@every 00:15:00", ct: Ct);

        var occurrences = await op.Manager.GetNextOccurrencesAsync("quarter-hourly", 4, Ct);

        occurrences.Should().HaveCount(4);
        occurrences[0].Should().Be((await op.Memory.RecurringAsync("quarter-hourly"))!.NextRunAt!.Value);
        occurrences.Zip(occurrences.Skip(1), (a, b) => b - a).Should().AllBeEquivalentTo(TimeSpan.FromMinutes(15));
    }

    [Theory]
    [Trait("Req", "REQ-230")]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task TheCount_FromOneTo1000_GivesThatManyOccurrences(int count)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("minutely", "* * * * *", ct: Ct);

        (await op.Manager.GetNextOccurrencesAsync("minutely", count, Ct)).Should().HaveCount(count);
    }

    [Theory]
    [Trait("Req", "REQ-230")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task ACountOutsideOneTo1000_IsRejected(int count)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("minutely", "* * * * *", ct: Ct);

        await FluentActions.Awaiting(() => op.Manager.GetNextOccurrencesAsync("minutely", count, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    public async Task ANameThatIsNotStored_IsRejectedAsNotFound()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var rejection = (await FluentActions.Awaiting(() => op.Manager.GetNextOccurrencesAsync("never-stored", 3, Ct))
            .Should().ThrowAsync<RecurringJobRejectedException>()).Which;

        (rejection.Reason, rejection.RecurringJobName, rejection.Origin)
            .Should().Be((RecurringJobRejection.NotFound, "never-stored", (RecurringJobOrigin?)null));
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    public async Task AJobWhoseScheduleThisNodeCannotRead_FailsNamingTheJob()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared("full-moon", _storeNow) with { Schedule = "at every full moon" });

        (await FluentActions.Awaiting(() => op.Manager.GetNextOccurrencesAsync("full-moon", 3, Ct)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("\"full-moon\"");
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task List_ReturnsEveryStoredJob_OfEveryOriginAndState_OrderedByName()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("d-runtime-active", "0 * * * *", ct: Ct);
        await op.Manager.AddAsync<PlainJob>("a-runtime-paused", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("a-runtime-paused", Ct);
        await op.Memory.AddDirectlyAsync(Declared("c-code-orphaned", _storeNow) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Paused,
        });
        await op.Memory.AddDirectlyAsync(Declared("b-configuration-active", _storeNow) with { Origin = RecurringJobOrigin.Configuration });

        var listed = await op.Manager.ListAsync(Ct);

        listed.Should().Equal(await op.StoredAsync());
        listed.Select(j => (j.Name, j.Origin, j.State)).Should().Equal(
            ("a-runtime-paused", RecurringJobOrigin.Runtime, RecurringJobState.Paused),
            ("b-configuration-active", RecurringJobOrigin.Configuration, RecurringJobState.Active),
            ("c-code-orphaned", RecurringJobOrigin.Code, RecurringJobState.Orphaned),
            ("d-runtime-active", RecurringJobOrigin.Runtime, RecurringJobState.Active));
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task List_OfAStoreWithNoRecurringJobs_IsEmpty()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        (await op.Manager.ListAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-310")]
    public async Task TheSharedComputation_TheDashboardUses_GivesExactlyTheManagersNextOccurrences_ForEveryState()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("active-berlin", "30 2 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }, ct: Ct);
        await op.Manager.AddAsync<PlainJob>("paused-hourly", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("paused-hourly", Ct);
        await op.Memory.AddDirectlyAsync(Declared("orphaned-daily", _storeNow, "0 3 * * *") with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });

        // Later than the active job's stored next run, which it still starts at; the others start after now.
        op.StoreClock.Now = At(2026, 11, 12, 7, 15);
        var code = op.Node.Host.Services.GetRequiredService<DeclaredRecurringJobs>();

        foreach (var stored in await op.StoredAsync())
        {
            var (occurrences, zone) = code.NextOccurrences(stored, op.StoreClock.Now, 5);

            occurrences.Should().Equal(await op.Manager.GetNextOccurrencesAsync(stored.Name, 5, Ct), stored.Name);
            zone.Should().Be(ScheduleTimeZone.Resolve(stored.TimeMode, stored.TimeZone), stored.Name);
        }

        code.NextOccurrences((await op.Memory.RecurringAsync("active-berlin"))!, null, 1).Occurrences
            .Should().Equal([(await op.Memory.RecurringAsync("active-berlin"))!.NextRunAt!.Value], "an Active job needs no now");
        var paused = (await op.Memory.RecurringAsync("paused-hourly"))!;
        FluentActions.Invoking(() => code.NextOccurrences(paused, null, 1)).Should().Throw<ArgumentNullException>("a paused job runs again from now");
    }
}
