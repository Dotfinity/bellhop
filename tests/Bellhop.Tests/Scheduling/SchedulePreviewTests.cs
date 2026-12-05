using System.Globalization;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The preview of a schedule that is not stored yet, <see cref="SchedulePreview.NextOccurrences"/>: at the store's now it
/// gives the instants adding or editing a job with the schedule stores as its next run and
/// <see cref="IRecurringJobManager.GetNextOccurrencesAsync"/> then lists, in the schedule's zone, across daylight-saving
/// changes and within the validity window.
/// </summary>
public sealed class SchedulePreviewTests
{
    private const int _five = 5;

    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30, 17);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, TimeMode, string?> Schedules() => new()
    {
        { "0 3 * * *", TimeMode.Local, "Europe/Berlin" },
        { "*/20 9-17 * * 1-5", TimeMode.Local, "America/New_York" },
        { "30 2 * * *", TimeMode.Local, "Australia/Lord_Howe" },
        { "15 10 * * *", TimeMode.Local, "Asia/Kolkata" },
        { "30 */7 * * * *", TimeMode.Local, "Europe/Berlin" },
        { "0 0 8 * * 1", TimeMode.Local, "America/New_York" },
        { "@every 00:45:00", TimeMode.Local, "Europe/Berlin" },
        { "@every 1.02:00:00", TimeMode.Local, "Asia/Kolkata" },
        { "0 3 * * *", TimeMode.Utc, null },
        { "@every 00:15:00", TimeMode.Utc, null },
    };

    [Theory]
    [MemberData(nameof(Schedules))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    public async Task ThePreview_IsTheFirstFiveNextOccurrences_OfAJobAddedWithTheScheduleAtTheSameNow(string schedule, TimeMode mode, string? zone)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var preview = await PreviewAsync(op, schedule, mode, zone);
        var listed = await AddAndListAsync(op, "report", schedule, new RecurringJobOptions { TimeMode = mode, TimeZone = zone });

        preview.Should().HaveCount(_five).And.Equal(listed, "the preview is what saving the schedule gives");
        preview[0].Should().Be((await op.Memory.RecurringAsync("report"))!.NextRunAt!.Value, "the first is the next run the add stored");
        preview.Should().OnlyContain(o => o.Offset == TimeSpan.Zero, "they are instants").And.BeInAscendingOrder().And.OnlyHaveUniqueItems();
        preview[0].Should().BeAfter(_storeNow, "the preview starts after the store's now");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    public async Task ADailyCronInEuropeBerlin_PreviewsThreeOClockBerlinTime_OnTheNextFiveDays()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var preview = await PreviewAsync(op, "0 3 * * *", TimeMode.Local, "Europe/Berlin");

        preview.Should().Equal(At(2026, 11, 11, 2), At(2026, 11, 12, 2), At(2026, 11, 13, 2), At(2026, 11, 14, 2), At(2026, 11, 15, 2));
        preview.Select(o => LocalTime(o, Berlin)).Should().OnlyContain(t => t.TimeOfDay == TimeSpan.FromHours(3), "03:00 in Berlin is 02:00 UTC in winter");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-200")]
    public async Task InUtcMode_ThePreviewIsInUtc_AndEqualsTheStoredJobsNextOccurrences()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var preview = await PreviewAsync(op, "0 3 * * *", TimeMode.Utc, null);

        preview.Should().Equal(At(2026, 11, 11, 3), At(2026, 11, 12, 3), At(2026, 11, 13, 3), At(2026, 11, 14, 3), At(2026, 11, 15, 3));
        preview.Should().Equal(await AddAndListAsync(op, "report", "0 3 * * *", new RecurringJobOptions { TimeMode = TimeMode.Utc }));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-230")]
    public async Task AcrossTheSpringChangeInBerlin_ASkippedLocalTime_IsPreviewedOnceAtTheNextValidInstant()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 3, 27, 12));

        var preview = await PreviewAsync(op, "30 2 * * *", TimeMode.Local, "Europe/Berlin");

        preview.Should().Equal(
            [At(2026, 3, 28, 1, 30), At(2026, 3, 29, 1), At(2026, 3, 30, 0, 30), At(2026, 3, 31, 0, 30), At(2026, 4, 1, 0, 30)],
            "02:30 does not exist on 29 March, so it runs once at 03:00 summer time, 01:00 UTC");
        LocalTime(preview[1], Berlin).Should().Be(new DateTime(2026, 3, 29, 3, 0, 0));
        preview.Should().Equal(await AddAndListAsync(op, "report", "30 2 * * *", InBerlin()));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-228")]
    public async Task AnHourlyCron_AcrossTheSpringChangeInBerlin_PreviewsTheSkippedHourOnce()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 3, 28, 23, 30));

        var preview = await PreviewAsync(op, "0 * * * *", TimeMode.Local, "Europe/Berlin");

        preview.Should().Equal(
            [At(2026, 3, 29, 0), At(2026, 3, 29, 1), At(2026, 3, 29, 2), At(2026, 3, 29, 3), At(2026, 3, 29, 4)],
            "01:00 CET, then 03:00 CEST for the skipped 02:00 and 03:00 at once, then every hour");
        preview.Should().Equal(await AddAndListAsync(op, "report", "0 * * * *", InBerlin()));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "REQ-230")]
    public async Task AcrossTheAutumnChangeInBerlin_ARepeatedLocalTime_IsPreviewedOnceAtItsFirstInstance()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 10, 23, 12));

        var preview = await PreviewAsync(op, "30 2 * * *", TimeMode.Local, "Europe/Berlin");

        preview.Should().Equal(
            [At(2026, 10, 24, 0, 30), At(2026, 10, 25, 0, 30), At(2026, 10, 26, 1, 30), At(2026, 10, 27, 1, 30), At(2026, 10, 28, 1, 30)],
            "02:30 happens twice on 25 October and runs at the first, summer time, 00:30 UTC");
        preview.Should().NotContain(At(2026, 10, 25, 1, 30), "02:30 winter time is the second instance");
        preview.Should().Equal(await AddAndListAsync(op, "report", "30 2 * * *", InBerlin()));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-229")]
    public async Task AnHourlyCron_AcrossTheAutumnChangeInBerlin_PreviewsTheRepeatedHourOnce()
    {
        await using var op = await RecurringOperator.StartAsync(At(2026, 10, 24, 23, 30));

        var preview = await PreviewAsync(op, "0 * * * *", TimeMode.Local, "Europe/Berlin");

        preview.Should().Equal(
            [At(2026, 10, 25, 0), At(2026, 10, 25, 2), At(2026, 10, 25, 3), At(2026, 10, 25, 4), At(2026, 10, 25, 5)],
            "02:00 summer time runs at 00:00 UTC and its repeat at 01:00 UTC does not");
        preview.Should().Equal(await AddAndListAsync(op, "report", "0 * * * *", InBerlin()));
    }

    public static TheoryData<string, DateTimeOffset?, DateTimeOffset?, int> Windows() => new()
    {
        { "an ActiveFrom ahead of now", At(2026, 11, 20), null, 5 },
        { "an ActiveFrom exactly on an instant", At(2026, 11, 20, 3), null, 5 },
        { "an ActiveUntil cutting the preview to three", null, At(2026, 11, 13, 3), 3 },
        { "an ActiveUntil just before the third instant", null, At(2026, 11, 13, 2, 59, 59), 2 },
        { "an ActiveUntil one instant away", null, At(2026, 11, 11, 3), 1 },
        { "a window of two instants ahead", At(2026, 11, 20), At(2026, 11, 21, 3), 2 },
        { "a window that has ended", At(2026, 11, 1), At(2026, 11, 5), 0 },
        { "a window far wider than five instants", At(2026, 1, 1), At(2027, 12, 31), 5 },
    };

    [Theory]
    [MemberData(nameof(Windows))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-230")]
    public async Task AValidityWindow_TrimsThePreview_AsItTrimsTheStoredJobsNextOccurrences(
        string window, DateTimeOffset? from, DateTimeOffset? until, int expected)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var schedule = Schedule.Parse("0 3 * * *");

        var preview = SchedulePreview.NextOccurrences(schedule, TimeZoneInfo.Utc, from, until, await StoreNowAsync(op), _five);

        preview.Should().HaveCount(expected, "the preview has {0}", window);
        preview.Should().OnlyContain(o => (from == null || o >= from) && (until == null || o <= until), "every previewed instant lies in {0}", window);
        if (expected > 0)
        {
            preview[0].Should().Be(Occurrences(schedule, from is { } start && start > _storeNow ? start.AddTicks(-1) : _storeNow, 1)[0], "the preview starts at the first instant in the window after now");
        }

        preview.Should().Equal(await AddAndListAsync(op, "report", "0 3 * * *", new RecurringJobOptions { ActiveFrom = from, ActiveUntil = until }));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "INV-202")]
    public async Task AfterAnEditOfTheSchedule_TheStoredNextRunAndNextOccurrences_AreThePreviewAtTheEditsNow()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var until = At(2026, 11, 15, 12);
        await op.Manager.AddAsync<PlainJob>("report", "0 * * * *", options: new RecurringJobOptions { ActiveUntil = until }, ct: Ct);
        op.StoreClock.Now = At(2026, 11, 11, 13, 40, 5);

        var preview = SchedulePreview.NextOccurrences(
            Schedule.Parse("30 9 * * *"), ScheduleTimeZone.Resolve(TimeMode.Local, "Asia/Kolkata"), null, until, await StoreNowAsync(op), _five);
        (await Manager(op).EditScheduleAsync("report", "30 9 * * *", TimeMode.Local, "Asia/Kolkata", Ct)).Should().BeTrue("the edit was stored");

        preview.Should().Equal(
            [At(2026, 11, 12, 4), At(2026, 11, 13, 4), At(2026, 11, 14, 4), At(2026, 11, 15, 4)],
            "09:30 in Kolkata is 04:00 UTC, and the window the job keeps ends on 15 November at noon");
        (await op.Memory.RecurringAsync("report"))!.NextRunAt.Should().Be(preview[0], "the edit stores the preview's first instant as the next run");
        (await op.Manager.GetNextOccurrencesAsync("report", _five, Ct)).Should().Equal(preview);
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    public async Task ThePreview_NeverHoldsMoreThanTheCountAskedFor()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var now = await StoreNowAsync(op);

        var preview = SchedulePreview.NextOccurrences(Schedule.Parse("* * * * * *"), TimeZoneInfo.Utc, null, null, now, _five);

        preview.Should().Equal(Enumerable.Range(1, _five).Select(s => At(2026, 11, 10, 12, 30, 17 + s)));
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    public void InvalidArguments_AreRefused()
    {
        var schedule = Schedule.Parse("0 3 * * *");

        FluentActions.Invoking(() => SchedulePreview.NextOccurrences(null!, TimeZoneInfo.Utc, null, null, _storeNow, _five))
            .Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("schedule");
        FluentActions.Invoking(() => SchedulePreview.NextOccurrences(schedule, null!, null, null, _storeNow, _five))
            .Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("timeZone");
        foreach (var count in new[] { 0, -1, int.MinValue })
        {
            FluentActions.Invoking(() => SchedulePreview.NextOccurrences(schedule, TimeZoneInfo.Utc, null, null, _storeNow, count))
                .Should().Throw<ArgumentOutOfRangeException>("a count of {0} is refused", count).Which.ParamName.Should().Be("count");
        }
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "INV-202")]
    public async Task ForRandomSchedulesZonesWindowsAndNows_ThePreviewIsWhatAddingTheJobStoresAndLists()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var zones = DaylightSavingZones.Append("Asia/Kolkata").ToList();
        var cases = 0;

        await RandomCases.ForAllAsync(300, async random =>
        {
            var now = At(2026, 1, 1).AddTicks(random.NextInt64(TimeSpan.FromDays(730).Ticks));
            var schedule = random.Next(4) == 0 ? RandomInterval(random) : RandomCron(random);
            var (mode, zone) = random.Next(5) == 0 ? (TimeMode.Utc, (string?)null) : (TimeMode.Local, random.Pick(zones));
            var (from, until) = RandomWindow(random, now);
            op.StoreClock.Now = now;
            var name = string.Create(CultureInfo.InvariantCulture, $"case-{cases++}");
            var because = string.Create(CultureInfo.InvariantCulture, $"\"{schedule}\" in {zone ?? "UTC"} from {now:O}, window {from:O} to {until:O}");

            var preview = SchedulePreview.NextOccurrences(Schedule.Parse(schedule), ScheduleTimeZone.Resolve(mode, zone), from, until, await StoreNowAsync(op), _five);
            var listed = await AddAndListAsync(op, name, schedule, new RecurringJobOptions { TimeMode = mode, TimeZone = zone, ActiveFrom = from, ActiveUntil = until });

            preview.Should().Equal(listed, because);
            (await op.Memory.RecurringAsync(name))!.NextRunAt.Should().Be(preview.Count == 0 ? null : preview[0], because);
        });

        cases.Should().Be(300);
    }

    private static RecurringJobOptions InBerlin() => new() { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" };

    private static RecurringJobManager Manager(RecurringOperator op) =>
        (RecurringJobManager)op.Node.Host.Services.GetRequiredService<IRecurringJobManager>();

    private static Task<DateTimeOffset> StoreNowAsync(RecurringOperator op) => ((IJobStore)op.Memory).GetUtcNowAsync(Ct);

    private static async Task<IReadOnlyList<DateTimeOffset>> PreviewAsync(RecurringOperator op, string schedule, TimeMode mode, string? zone) =>
        SchedulePreview.NextOccurrences(Schedule.Parse(schedule), ScheduleTimeZone.Resolve(mode, zone), null, null, await StoreNowAsync(op), _five);

    /// <summary>Adds the job at the store's now as an operator does, and lists its next five occurrences.</summary>
    private static async Task<IReadOnlyList<DateTimeOffset>> AddAndListAsync(RecurringOperator op, string name, string schedule, RecurringJobOptions options)
    {
        await op.Manager.AddAsync<PlainJob>(name, schedule, options: options, ct: Ct);
        return await op.Manager.GetNextOccurrencesAsync(name, _five, Ct);
    }

    private static string RandomCron(Random random)
    {
        string Field(int min, int max, int maxStep, bool mostlyAny)
        {
            if (mostlyAny && random.Next(3) != 0)
            {
                return "*";
            }

            var a = random.Next(min, max + 1);
            var b = random.Next(min, max + 1);
            return random.Next(5) switch
            {
                0 => "*",
                1 => a.ToString(CultureInfo.InvariantCulture),
                2 => string.Create(CultureInfo.InvariantCulture, $"*/{random.Next(1, maxStep + 1)}"),
                3 => string.Create(CultureInfo.InvariantCulture, $"{Math.Min(a, b)}-{Math.Max(a, b)}"),
                _ => a == b ? a.ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{Math.Min(a, b)},{Math.Max(a, b)}"),
            };
        }

        // Days of the month stop at 28, so every expression has an instant in every month.
        var fields = string.Join(' ', Field(0, 59, 30, false), Field(0, 23, 12, false), Field(1, 28, 10, true), Field(1, 12, 6, true), Field(0, 6, 3, true));
        return random.Chance() ? fields : string.Join(' ', Field(0, 59, 30, false), fields);
    }

    private static string RandomInterval(Random random) =>
        Schedule.Every(TimeSpan.FromSeconds(random.Next(3) switch
        {
            0 => random.Next(1, 120),
            1 => 60 * random.Next(1, 600),
            _ => random.Next(1, 3 * 86400),
        })).ToString()!;

    /// <summary>No window, or bounds of whole seconds within days of now, ahead or behind.</summary>
    private static (DateTimeOffset? From, DateTimeOffset? Until) RandomWindow(Random random, DateTimeOffset now)
    {
        DateTimeOffset Near() => new(FloorToSecond(now.UtcTicks) + (TimeSpan.TicksPerSecond * random.NextInt64(-3 * 86400, 10 * 86400)), TimeSpan.Zero);

        switch (random.Next(4))
        {
            case 0:
                return (null, null);
            case 1:
                return (Near(), null);
            case 2:
                return (null, Near());
            default:
                var a = Near();
                var b = Near();
                return a <= b ? (a, b) : (b, a);
        }
    }
}
