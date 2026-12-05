using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

public sealed class RecurringScheduleTests
{
    [Fact]
    [Trait("Req", "TECH-23")]
    public void AttributeSchedule_InEitherTextForm_IsReadAsASchedule()
    {
        var metadata = RegisteredMetadata(typeof(ScheduleFormsJob));

        metadata.Recurring["nightly"].Schedule.Should().BeOfType<CronSchedule>().Which.Expression.Should().Be("30 0 3 * * *");
        metadata.Recurring["quarter-hourly"].Schedule.Should().BeOfType<IntervalSchedule>().Which.Interval.Should().Be(TimeSpan.FromMinutes(15));
        Occurrences(metadata.Recurring["nightly"].Schedule, At(2026, 1, 1), 1).Should().Equal(At(2026, 1, 1, 3, 0, 30));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void AttributeWithATextThatIsNotASchedule_FailsRegistrationNamingTheJobAndTheProblem()
    {
        var registry = new JobRegistry();

        var act = () => registry.Register(typeof(FourFieldScheduleJob), typeof(NoopHandler<FourFieldScheduleJob>));

        act.Should().Throw<InvalidOperationException>().WithMessage(
            $"The job type {typeof(FourFieldScheduleJob).FullName} has invalid metadata: " +
            "[Recurring(\"four-fields\")] has an invalid schedule: The cron expression \"0 3 * *\" is not valid: it has 4 fields*");
        registry.Registrations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-25")]
    public void ApplicationSchedule_IsAcceptedWhereverAScheduleIs()
    {
        var calendar = new ListedDates(At(2026, 12, 24, 18));
        var registry = new JobRegistry();
        var registration = registry.Register(typeof(AttributedJob), typeof(NoopHandler<AttributedJob>));

        registry.Configure(typeof(AttributedJob)).Recurring("nightly", calendar).Recurring("holidays", calendar);

        var recurring = registry.GetMetadata(registration).Recurring;
        recurring["holidays"].Schedule.Should().BeSameAs(calendar);
        recurring["nightly"].Schedule.Should().BeSameAs(calendar, "a fluent definition replaces the attribute's of the same name");
        recurring["hourly"].Schedule.ToString().Should().Be("0 * * * *");
    }

    [Fact]
    [Trait("Req", "TECH-25")]
    public void ApplicationSchedule_AloneDecidesItsOccurrences_AndGetsTheJobsZone()
    {
        DateTimeOffset[] dates = [At(2026, 12, 24, 17), At(2026, 12, 31, 13), At(2027, 1, 1, 9)];
        var calendar = new ListedDates(dates);

        var occurrences = Occurrences(calendar, At(2026, 12, 1), 10, Berlin);

        occurrences.Should().Equal(dates);
        calendar.Zones.Should().HaveCount(dates.Length + 1).And.OnlyContain(zone => zone.Equals(Berlin));
        Schedule.NextOccurrence(calendar, dates[^1], Berlin).Should().BeNull("a calendar can run out of occurrences");
    }

    [Fact]
    [Trait("Req", "TECH-25")]
    public void ApplicationSchedule_GivenInAnotherOffset_IsReturnedInUtc()
    {
        var calendar = new ListedDates(new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.FromHours(1)));

        var next = Schedule.NextOccurrence(calendar, At(2026, 12, 1), TimeZoneInfo.Utc);

        next.Should().Be(At(2026, 12, 24, 17));
        next!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [Trait("Req", "TECH-25")]
    [InlineData(0)]
    [InlineData(-1)]
    public void ApplicationSchedule_ThatDoesNotMoveForward_IsRefused(int ticks)
    {
        var stuck = new Stuck(TimeSpan.FromTicks(ticks));

        var act = () => Schedule.NextOccurrence(stuck, At(2026, 1, 1), TimeZoneInfo.Utc);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            $"The schedule {typeof(Stuck).FullName} returned * as its next occurrence after 2026-01-01T00:00:00.0000000+00:00; " +
            "an occurrence must be later than the instant it follows.");
    }

    [Fact]
    [Trait("Req", "TECH-25")]
    public void ApplicationScheduleThatThrows_PropagatesItsException()
    {
        var act = () => Schedule.NextOccurrence(new Throwing(), At(2026, 1, 1), TimeZoneInfo.Utc);

        act.Should().Throw<TimeoutException>().WithMessage("calendar service did not answer");
    }

    [Fact]
    [Trait("Req", "TECH-25")]
    public void BuiltInSchedules_ImplementTheOneScheduleContract()
    {
        var method = typeof(ISchedule).GetMethods().Should().ContainSingle().Subject;
        method.Name.Should().Be(nameof(ISchedule.GetNextOccurrence));
        method.ReturnType.Should().Be<DateTimeOffset?>();
        method.GetParameters().Select(p => (p.ParameterType, p.Name)).Should().Equal(
            (typeof(DateTimeOffset), "after"), (typeof(TimeZoneInfo), "timeZone"));

        var schedules = typeof(ISchedule).Assembly.GetExportedTypes().Where(t => t.IsAssignableTo(typeof(ISchedule)) && !t.IsInterface);
        schedules.Should().BeEquivalentTo([typeof(CronSchedule), typeof(IntervalSchedule)]);
        Schedule.Parse("0 3 * * *").Should().BeOfType<CronSchedule>();
        Schedule.Parse("@every 00:15:00").Should().BeOfType<IntervalSchedule>();
        typeof(Cron).GetMethods(BindingFlags.Public | BindingFlags.Static).Should().OnlyContain(m => m.ReturnType == typeof(CronSchedule));
    }

    private static JobMetadata RegisteredMetadata(Type jobType)
    {
        var registry = new JobRegistry();
        return registry.GetMetadata(registry.Register(jobType, Handlers.Noop(jobType)));
    }

    /// <summary>A calendar that occurs on listed instants only.</summary>
    private sealed class ListedDates(params DateTimeOffset[] dates) : ISchedule
    {
        public List<TimeZoneInfo> Zones { get; } = [];

        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
        {
            Zones.Add(timeZone);
            return dates.Order().Cast<DateTimeOffset?>().FirstOrDefault(date => date > after);
        }
    }

    private sealed class Stuck(TimeSpan shift) : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) => after + shift;
    }

    private sealed class Throwing : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) =>
            throw new TimeoutException("calendar service did not answer");
    }
}
