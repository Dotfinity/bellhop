using System.Globalization;
using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Properties over random expressions, intervals, zones with daylight saving and years 2000 to 2037, from fixed
/// instants and with no clock. The changes are found from each zone's own offsets, so they hold whichever tz data
/// the host has.
/// </summary>
public sealed class ScheduleProperties
{
    [Fact]
    [Trait("Req", "INV-208")]
    public void Interval_OccurrencesAreExactlyOneIntervalApart_AcrossChanges_InBothTimeModes()
    {
        RandomCases.ForAll(300, random =>
        {
            var (zone, transition) = RandomTransition(random, gap: null);
            var interval = TimeSpan.FromSeconds(random.Next(4) switch
            {
                0 => random.Next(1, 60),
                1 => 60 * random.Next(1, 180),
                2 => 3600 * random.Next(1, 25),
                _ => random.Next(1, 3 * 86400),
            });
            var schedule = random.Chance() ? Schedule.Every(interval) : Schedule.Parse(Schedule.Every(interval).ToString());
            const int steps = 40;
            var start = transition.At - (interval * random.Next(1, steps - 1)) - TimeSpan.FromTicks(random.NextInt64(interval.Ticks));
            var timeZone = random.Chance() ? TimeZoneInfo.Utc : zone;

            var occurrences = Occurrences(schedule, start, steps, timeZone);

            occurrences.Should().HaveCount(steps);
            occurrences[0].Should().BeAfter(start).And.BeOnOrBefore(start + interval);
            occurrences.Zip(occurrences.Skip(1), (a, b) => b - a).Should().OnlyContain(d => d == interval, $"{schedule} in {timeZone.Id}");
            occurrences[0].Should().BeOnOrBefore(transition.At);
            occurrences[^1].Should().BeOnOrAfter(transition.At);
            Occurrences(schedule, start, steps, timeZone.Equals(zone) ? TimeZoneInfo.Utc : zone).Should().Equal(occurrences);
        });
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    public void SkippedDailyTime_GivesExactlyOneOccurrenceThatDay_AtTheEndOfTheGap()
    {
        var checkedCases = 0;
        RandomCases.ForAll(200, random =>
        {
            var (zone, gap) = RandomTransition(random, gap: true);
            var first = CeilingToSecond(gap.LocalBefore.Ticks);
            var seconds = (gap.LocalAfter.Ticks - first) / TimeSpan.TicksPerSecond;
            var skipped = new DateTime(first + (random.NextInt64(seconds) * TimeSpan.TicksPerSecond));
            var expected = new DateTimeOffset(CeilingToSecond(gap.At.UtcTicks), TimeSpan.Zero);
            if (LocalTime(expected, zone).Date != skipped.Date)
            {
                return; // a gap across midnight has no "that day" to count in
            }

            zone.IsInvalidTime(skipped).Should().BeTrue($"{skipped:O} is skipped in {zone.Id}");
            var expression = skipped.Second == 0 && random.Chance()
                ? string.Create(CultureInfo.InvariantCulture, $"{skipped.Minute} {skipped.Hour} * * *")
                : string.Create(CultureInfo.InvariantCulture, $"{skipped.Second} {skipped.Minute} {skipped.Hour} * * *");

            var occurrences = OccurrencesBetween(Schedule.Parse(expression), zone, gap.At.AddDays(-4), gap.At.AddDays(4));

            var because = $"\"{expression}\" in {zone.Id} around {gap.At:O}";
            var byDay = occurrences.GroupBy(o => LocalTime(o, zone).Date).ToList();
            byDay.Should().OnlyContain(day => day.Count() == 1, because);
            var thatDay = byDay.Single(day => day.Key == skipped.Date).Single();
            thatDay.Should().Be(expected, because);
            thatDay.Should().BeOnOrAfter(gap.At, because);
            occurrences.Where(o => o != thatDay).Should().OnlyContain(o => LocalTime(o, zone).TimeOfDay == skipped.TimeOfDay, because);
            checkedCases++;
        });

        checkedCases.Should().BeGreaterThan(150);
    }

    [Fact]
    [Trait("Req", "REQ-229")]
    public void RepeatedLocalTimes_OccurOnceAtTheirFirstInstance_AndOccurrencesStrictlyIncrease()
    {
        RandomCases.ForAll(200, random =>
        {
            var (zone, repeat) = RandomTransition(random, gap: false);
            var fields = RandomCron.Create(random, repeat.LocalAfter.Hour);
            var from = repeat.At.AddDays(-1);
            var to = repeat.At.AddDays(1);

            var occurrences = OccurrencesBetween(Schedule.Parse(fields.Expression), zone, from, to);

            var because = $"\"{fields.Expression}\" in {zone.Id} around {repeat.At:O}";
            occurrences.Zip(occurrences.Skip(1), (a, b) => b > a).Should().OnlyContain(increasing => increasing, because);
            occurrences.Should().Equal(fields.ExpectedOccurrences(zone, from, to), because);

            // The repeated wall-clock range is [LocalAfter, LocalBefore): first passed with the earlier offset.
            foreach (var local in fields.LocalTimes(repeat.LocalAfter, repeat.LocalBefore))
            {
                var firstInstance = new DateTimeOffset(local.Ticks - repeat.Before.Ticks, TimeSpan.Zero);
                var secondInstance = new DateTimeOffset(local.Ticks - repeat.After.Ticks, TimeSpan.Zero);
                occurrences.Count(o => o == firstInstance).Should().Be(1, $"{local:O} occurs once at its first instance; {because}");
                occurrences.Should().NotContain(secondInstance, $"{local:O} does not occur again; {because}");
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    public void RandomExpressions_MatchTheOracle_OverGapsToo()
    {
        RandomCases.ForAll(200, random =>
        {
            var (zone, gap) = RandomTransition(random, gap: true);
            var fields = RandomCron.Create(random, gap.LocalBefore.Hour);
            var from = gap.At.AddDays(-1);
            var to = gap.At.AddDays(1);

            var occurrences = OccurrencesBetween(Schedule.Parse(fields.Expression), zone, from, to);

            occurrences.Should().Equal(fields.ExpectedOccurrences(zone, from, to), $"\"{fields.Expression}\" in {zone.Id} around {gap.At:O}");
        });
    }

    /// <summary>
    /// Every zone of the host, not only the sampled ones: in zones whose base offset changed, TimeZoneInfo's
    /// local-time methods can disagree with the offsets it gives for instants, which are what a change is.
    /// </summary>
    [Fact]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    public void LocalTimesAroundEveryChangeOfEveryZone_MapToTheInstantsTheZonesOffsetsGive()
    {
        var checkedChanges = 0;
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            // A daily scan keeps this fast; a change with another within a day of it is left out, because the
            // expected instants below assume one change.
            var changes = Enumerable.Range(2000, 38)
                .SelectMany(year => Transitions(zone, year, TimeSpan.FromDays(1)))
                .Where(change => IsTheOnlyChangeWithinADay(zone, change));
            foreach (var change in changes)
            {

                var low = Math.Min(change.LocalBefore.Ticks, change.LocalAfter.Ticks);
                var high = Math.Max(change.LocalBefore.Ticks, change.LocalAfter.Ticks);
                long[] locals =
                [
                    FloorToSecond(low) - TimeSpan.TicksPerHour, CeilingToSecond(low), FloorToSecond(low + ((high - low) / 2)),
                    CeilingToSecond(high), CeilingToSecond(high) + (10 * TimeSpan.TicksPerMinute),
                ];

                foreach (var local in locals.Select(ticks => new DateTime(ticks)))
                {
                    var expected = new DateTimeOffset(
                        local.Ticks < low ? local.Ticks - change.Before.Ticks
                        : local.Ticks >= high ? local.Ticks - change.After.Ticks
                        : change.IsGap ? CeilingToSecond(change.At.UtcTicks)
                        : local.Ticks - change.Before.Ticks,
                        TimeSpan.Zero);
                    var schedule = CronSchedule.Parse(
                        string.Create(CultureInfo.InvariantCulture, $"{local.Second} {local.Minute} {local.Hour} {local.Day} {local.Month} *"));

                    Schedule.NextOccurrence(schedule, expected.AddDays(-1), zone)
                        .Should().Be(expected, $"{local:s} local in {zone.Id} around its change at {change.At:O}");
                }

                checkedChanges++;
            }
        }

        checkedChanges.Should().BeGreaterThan(100);
    }

    private static bool IsTheOnlyChangeWithinADay(TimeZoneInfo zone, ZoneTransition change)
    {
        for (var instant = change.At.AddDays(-1); instant < change.At.AddDays(1); instant = instant.AddMinutes(15))
        {
            if (zone.GetUtcOffset(instant) != (instant < change.At ? change.Before : change.After))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A random cron expression with the sets it means, built without the parser, and the occurrences the
    /// specification gives for it, found by listing every matching local time.
    /// </summary>
    private sealed record RandomCron(
        string Expression, int[] Seconds, int[] Minutes, int[] Hours, int[] DaysOfMonth, int[] DaysOfWeek, bool EitherDayField)
    {
        public static RandomCron Create(Random random, int interestingHour)
        {
            var withSeconds = random.Chance();
            var (secondsText, seconds) = withSeconds ? RandomField(random, 0, 59, maxValues: 4) : ("0", [0]);
            var (minutesText, minutes) = RandomField(random, 0, 59, maxValues: 60);
            var (hoursText, hours) = random.Next(3) switch
            {
                0 => ("*", Enumerable.Range(0, 24).ToArray()),
                1 => (interestingHour.ToString(CultureInfo.InvariantCulture), [interestingHour]),
                _ => RandomField(random, 0, 23, maxValues: 24),
            };
            var (daysOfMonthText, daysOfMonth) = random.Next(4) == 0 ? RandomField(random, 1, 31, maxValues: 31) : ("*", Enumerable.Range(1, 31).ToArray());
            var (daysOfWeekText, daysOfWeek) = random.Next(4) == 0 ? RandomField(random, 0, 6, maxValues: 7) : ("*", Enumerable.Range(0, 7).ToArray());

            var expression = string.Join(' ', new[] { withSeconds ? secondsText : null, minutesText, hoursText, daysOfMonthText, "*", daysOfWeekText }.OfType<string>());
            var either = !daysOfMonthText.StartsWith('*') && !daysOfWeekText.StartsWith('*');
            return new RandomCron(expression, seconds, minutes, hours, daysOfMonth, daysOfWeek, either);
        }

        /// <summary>Matching local times in [from, to).</summary>
        public IEnumerable<DateTime> LocalTimes(DateTime from, DateTime to)
        {
            for (var day = from.Date; day < to; day = day.AddDays(1))
            {
                var dayOfMonth = DaysOfMonth.Contains(day.Day);
                var dayOfWeek = DaysOfWeek.Contains((int)day.DayOfWeek);
                if (!(EitherDayField ? dayOfMonth || dayOfWeek : dayOfMonth && dayOfWeek))
                {
                    continue;
                }

                foreach (var hour in Hours)
                {
                    foreach (var minute in Minutes)
                    {
                        foreach (var second in Seconds)
                        {
                            var local = day.Add(new TimeSpan(hour, minute, second));
                            if (local >= from && local < to)
                            {
                                yield return local;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Every matching local time as an instant: a skipped one at the first whole second after its gap, a
        /// repeated one at its first instance, then in order and without duplicates.
        /// </summary>
        public List<DateTimeOffset> ExpectedOccurrences(TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to)
        {
            var transitions = Transitions(zone, from.Year).Concat(Transitions(zone, from.Year + 1)).ToList();
            var localFrom = LocalTime(from, zone).AddDays(-1);
            var localTo = LocalTime(to, zone).AddDays(1);

            return LocalTimes(localFrom, localTo)
                .Select(local => Instant(local, zone, transitions))
                .Where(instant => instant > from && instant <= to)
                .Distinct()
                .Order()
                .ToList();
        }

        private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone, List<ZoneTransition> transitions)
        {
            var gap = transitions.SingleOrDefault(t => t.IsGap && local >= t.LocalBefore && local < t.LocalAfter);
            if (gap is not null)
            {
                return new DateTimeOffset(CeilingToSecond(gap.At.UtcTicks), TimeSpan.Zero);
            }

            var repeat = transitions.SingleOrDefault(t => !t.IsGap && local >= t.LocalAfter && local < t.LocalBefore);
            var offset = repeat?.Before ?? zone.GetUtcOffset(local);
            return new DateTimeOffset(local.Ticks - offset.Ticks, TimeSpan.Zero);
        }

        private static (string Text, int[] Values) RandomField(Random random, int min, int max, int maxValues)
        {
            string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

            switch (random.Next(4))
            {
                case 0:
                {
                    var value = random.Next(min, max + 1);
                    return (Text(value), [value]);
                }

                case 1:
                {
                    var values = Enumerable.Range(0, random.Next(2, Math.Min(5, maxValues + 1)))
                        .Select(_ => random.Next(min, max + 1)).Distinct().Order().ToArray();
                    return (string.Join(',', values.Select(Text)), values);
                }

                case 2:
                {
                    var from = random.Next(min, max + 1);
                    var to = Math.Min(max, from + random.Next(0, maxValues));
                    return ($"{Text(from)}-{Text(to)}", Enumerable.Range(from, to - from + 1).ToArray());
                }

                default:
                {
                    var step = Math.Max(random.Next(1, max + 1), (max - min + 1) / maxValues);
                    var values = Enumerable.Range(min, max - min + 1).Where(v => (v - min) % step == 0).ToArray();
                    return ($"*/{Text(step)}", values);
                }
            }
        }
    }
}
