using Bellhop.Docs.Snippets.Recipes;
using Bellhop.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Recipes;

/// <summary>
/// The carbon-aware recipe's schedule: once a day at the start of the window's cleanest hour on the job's local clock,
/// the earliest on a tie, through both clock changes, the same instants on every call; and declared with the recipe's
/// registration, its job runs at that instant.
/// </summary>
public sealed class CarbonAwareScheduleTests
{
    private static readonly TimeZoneInfo _berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static readonly TimeOnly _one = new(1, 0);
    private static readonly TimeOnly _five = new(5, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A day's profile: 300 every hour, with the given hours set to the given values.</summary>
    private static double[] Profile(params (int Hour, double Value)[] hours)
    {
        var profile = Enumerable.Repeat(300.0, 24).ToArray();
        foreach (var (hour, value) in hours)
        {
            profile[hour] = value;
        }

        return profile;
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void OnAnOrdinaryDay_ItOccursAtTheWindowsCleanestHour_NotACleanerOneOutsideIt()
    {
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((0, 50), (2, 200), (3, 120), (4, 180), (23, 10)));

        // 2026-11-20 is in winter time, UTC+1: 03:00 in Berlin is 02:00 UTC.
        schedule.GetNextOccurrence(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero), _berlin)
            .Should().Be(new DateTimeOffset(2026, 11, 21, 2, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void OnATie_TheEarliestOfTheCleanestHours_Wins()
    {
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((4, 100), (2, 100), (5, 100)));

        schedule.GetNextOccurrence(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero), _berlin)
            .Should().Be(new DateTimeOffset(2026, 11, 21, 1, 0, 0, TimeSpan.Zero), "02:00 in Berlin, the earliest hour of the tie");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void AfterExactlyAnOccurrence_TheNextIsTheFollowingDays()
    {
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((3, 100)));
        var occurrence = new DateTimeOffset(2026, 11, 21, 2, 0, 0, TimeSpan.Zero);

        schedule.GetNextOccurrence(occurrence, _berlin).Should().Be(occurrence.AddDays(1));
        schedule.GetNextOccurrence(occurrence.AddTicks(-1), _berlin).Should().Be(occurrence);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void OnTheDayTheClocksGoForward_ACleanestHourTheySkip_GivesWayToTheNextBestHourThatDay()
    {
        // On 2026-03-29 Berlin's clocks go from 02:00 to 03:00, so 02:00 never happens; 04:00 is the next best hour.
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((2, 50), (4, 90), (1, 150)));

        var next = schedule.GetNextOccurrence(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero), _berlin);

        next.Should().Be(new DateTimeOffset(2026, 3, 29, 2, 0, 0, TimeSpan.Zero), "04:00 summer time, UTC+2");
        schedule.GetNextOccurrence(next!.Value, _berlin).Should().Be(new DateTimeOffset(2026, 3, 30, 0, 0, 0, TimeSpan.Zero), "02:00 summer time the day after");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void OnTheDayTheClocksGoForward_AWindowOfOnlyTheSkippedHour_HasNoOccurrence_AndTheNextDaysRuns()
    {
        var schedule = new CarbonAwareSchedule(new TimeOnly(2, 0), new TimeOnly(2, 0), Profile());

        schedule.GetNextOccurrence(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero), _berlin)
            .Should().Be(new DateTimeOffset(2026, 3, 30, 0, 0, 0, TimeSpan.Zero), "02:00 never happens on 2026-03-29; the next is 02:00 summer time on the 30th");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void OnTheDayTheClocksGoBack_ACleanestHourThatHappensTwice_OccursOnceAtItsFirstInstance()
    {
        // On 2026-10-25 Berlin's clocks go from 03:00 back to 02:00, so 02:00 happens at 00:00 UTC and again at 01:00 UTC.
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((2, 50)));

        var first = schedule.GetNextOccurrence(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero), _berlin);
        var after = schedule.GetNextOccurrence(first!.Value, _berlin);

        first.Should().Be(new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero), "the first 02:00, summer time");
        after.Should().Be(new DateTimeOffset(2026, 10, 26, 1, 0, 0, TimeSpan.Zero), "the repeated 02:00 does not run again; the next day's, winter time, does");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void InUtc_TheHoursAreUtcHours()
    {
        var schedule = new CarbonAwareSchedule(_one, _five, Profile((5, 1)));

        schedule.GetNextOccurrence(new DateTimeOffset(2026, 6, 1, 4, 59, 0, TimeSpan.Zero), TimeZoneInfo.Utc)
            .Should().Be(new DateTimeOffset(2026, 6, 1, 5, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void AWindowOfOneHour_OccursAtThatHourEveryDay()
    {
        var schedule = new CarbonAwareSchedule(new TimeOnly(4, 0), new TimeOnly(4, 0), Profile((3, 1)));

        schedule.GetNextOccurrence(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc)
            .Should().Be(new DateTimeOffset(2026, 6, 2, 4, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void TheSameInputs_GiveTheSameInstants_OnEveryCallAndEveryInstance()
    {
        var profile = Profile((1, 90), (3, 70), (5, 80));
        var one = new CarbonAwareSchedule(_one, _five, profile);
        var other = new CarbonAwareSchedule(_one, _five, [.. profile]);
        var after = new DateTimeOffset(2026, 3, 20, 0, 0, 0, TimeSpan.Zero);

        var instants = Walk(one, after, 30);

        Walk(one, after, 30).Should().Equal(instants);
        Walk(other, after, 30).Should().Equal(instants);
        instants.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        instants.Select(i => TimeZoneInfo.ConvertTime(i, _berlin).Hour).Should().AllBeEquivalentTo(3, "03:00 is the cleanest hour, and it happens every day");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void TheLabel_NamesTheWindowAndTheProfile_AndChangesWithEither()
    {
        var profile = Profile((3, 70.5));
        var label = new CarbonAwareSchedule(_one, _five, profile).ToString();

        label.Should().StartWith("carbon-aware 01:00-05:00 [").And.Contain("300,300,300,70.5,300");
        new CarbonAwareSchedule(_one, _five, [.. profile]).ToString().Should().Be(label);
        new CarbonAwareSchedule(_one, _five, Profile((3, 70.6))).ToString().Should().NotBe(label, "a new profile changes the stored definition");
        new CarbonAwareSchedule(_one, new TimeOnly(4, 0), profile).ToString().Should().NotBe(label);
    }

    public static TheoryData<string, TimeOnly, TimeOnly, double[]> InvalidArguments => new()
    {
        { "23 hours", _one, _five, Enumerable.Repeat(1.0, 23).ToArray() },
        { "25 hours", _one, _five, Enumerable.Repeat(1.0, 25).ToArray() },
        { "NaN", _one, _five, Profile((7, double.NaN)) },
        { "infinity", _one, _five, Profile((7, double.PositiveInfinity)) },
        { "negative", _one, _five, Profile((7, -0.5)) },
        { "earliest after latest", _five, _one, Profile() },
        { "earliest not a whole hour", new TimeOnly(1, 30), _five, Profile() },
        { "latest not a whole hour", _one, new TimeOnly(5, 0, 1), Profile() },
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void AnInvalidWindowOrProfile_IsRefused(string why, TimeOnly earliest, TimeOnly latest, double[] profile)
    {
        var create = () => new CarbonAwareSchedule(earliest, latest, profile);

        create.Should().Throw<ArgumentException>(why);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public void NoProfile_OrNoZone_IsRefused()
    {
        var noProfile = () => new CarbonAwareSchedule(_one, _five, null!);
        var noZone = () => new CarbonAwareSchedule(_one, _five, Profile()).GetNextOccurrence(DateTimeOffset.UnixEpoch, null!);

        noProfile.Should().Throw<ArgumentNullException>();
        noZone.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-25")]
    public async Task DeclaredWithTheRecipesRegistration_TheJobRunsAtTheNightsCleanestHourInBerlin()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero));
        var runs = new RecommendationRuns();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<RecalculateRecommendations, RecordingRecommendationsHandler>();
                CarbonAwareRegistration.Register(bellhop, Profile((1, 250), (2, 210), (3, 140), (4, 160), (5, 230)));
            },
            services => services.AddSingleton(runs),
            clock,
            Ct);

        await harness.AdvanceTimeAsync(TimeSpan.FromDays(2), Ct);

        runs.At.Should().Equal(
            new DateTimeOffset(2026, 11, 21, 2, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 22, 2, 0, 0, TimeSpan.Zero));
        harness.Jobs<RecalculateRecommendations>().Should().HaveCount(2).And.OnlyContain(job => job.State == JobState.Succeeded);
    }

    private static List<DateTimeOffset> Walk(CarbonAwareSchedule schedule, DateTimeOffset after, int count)
    {
        var instants = new List<DateTimeOffset>();
        for (var i = 0; i < count; i++)
        {
            after = schedule.GetNextOccurrence(after, _berlin)!.Value;
            instants.Add(after);
        }

        return instants;
    }
}

/// <summary>When the recommendations job ran, on the harness's clock.</summary>
public sealed class RecommendationRuns
{
    private readonly List<DateTimeOffset> _at = [];

    public IReadOnlyList<DateTimeOffset> At => _at;

    public void Record(DateTimeOffset at) => _at.Add(at);
}

public sealed class RecordingRecommendationsHandler(RecommendationRuns runs, TimeProvider time) : IJobHandler<RecalculateRecommendations>
{
    public Task HandleAsync(RecalculateRecommendations job, JobContext ctx, CancellationToken ct)
    {
        runs.Record(time.GetUtcNow());
        return Task.CompletedTask;
    }
}
