using Bellhop.Benchmarks.Tests.Harness;
using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class CronAccountingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan OnTimeBound = TimeSpan.FromSeconds(1);

    private readonly List<RecurringOccurrence> _occurrences = [];
    private readonly Dictionary<JobId, DateTimeOffset> _starts = [];

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_EveryInstantStartedWithinTheBound_IsAllOnTime()
    {
        for (var second = 0; second < 10; second++)
        {
            Occur(second, startedAfter: TimeSpan.FromMilliseconds(150));
        }

        var accounting = AccountSeconds(0, 10);

        accounting.Should().BeEquivalentTo(new { Due = 10, OnTime = 10, Late = 0, Missing = 0, NotRun = 0, Enqueued = 10, Executed = 10 });
        accounting.OnTimePercent.Should().Be(100);
        accounting.LagsMilliseconds.Should().HaveCount(10).And.OnlyContain(lag => lag == 150);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    [InlineData(-2_000_000L, true)]
    [InlineData(0L, true)]
    [InlineData(9_999_999L, true)]
    [InlineData(10_000_000L, false)]
    [InlineData(25_000_000L, false)]
    public void Account_StartAtOrAfterTheBound_IsLateAndBelowItIsOnTime(long lagTicks, bool onTime)
    {
        Occur(0, startedAfter: TimeSpan.FromTicks(lagTicks));

        var accounting = AccountSeconds(0, 1);

        accounting.OnTime.Should().Be(onTime ? 1 : 0);
        accounting.Late.Should().Be(onTime ? 0 : 1);
        accounting.Executed.Should().Be(1);
        accounting.LagsMilliseconds.Should().Equal(TimeSpan.FromTicks(lagTicks).TotalMilliseconds);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_InstantWithNoOccurrence_IsMissingAndStaysInTheCount()
    {
        for (var second = 0; second < 10; second++)
        {
            if (second != 4)
            {
                Occur(second, startedAfter: TimeSpan.FromMilliseconds(50));
            }
        }

        var accounting = AccountSeconds(0, 10);

        accounting.Should().BeEquivalentTo(new { Due = 10, OnTime = 9, Late = 0, Missing = 1, NotRun = 0, Enqueued = 9, Executed = 9 });
        accounting.OnTimePercent.Should().Be(90);
        accounting.LagsMilliseconds.Should().HaveCount(9);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_SkippedOccurrence_IsMissing()
    {
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(50));
        _occurrences.Add(new RecurringOccurrence
        {
            Id = 99,
            RecurringJobName = "bench-cron",
            State = RecurringOccurrenceState.Skipped,
            ScheduledFor = Start.AddSeconds(1),
            SkipReason = RecurringOccurrenceSkipReason.Overlap,
        });

        var accounting = AccountSeconds(0, 2);

        accounting.Should().BeEquivalentTo(new { Due = 2, OnTime = 1, Missing = 1, NotRun = 0, Enqueued = 1, Executed = 1 });
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_OccurrenceWhoseJobNeverRan_IsNotRunAndMakesTheRunIncomplete()
    {
        for (var second = 0; second < 10; second++)
        {
            Occur(second, startedAfter: second == 7 ? null : TimeSpan.FromMilliseconds(50));
        }

        var accounting = AccountSeconds(0, 10);
        var verdict = Verdicts.Judge(new JobTally(accounting.Enqueued, accounting.Executed, 0), accounting.OnTimePercent, Bound.NotBelow(99, "%"));

        accounting.Should().BeEquivalentTo(new { Due = 10, OnTime = 9, Late = 0, Missing = 0, NotRun = 1, Enqueued = 10, Executed = 9 });
        accounting.LagsMilliseconds.Should().HaveCount(9, "a job that never ran has no lag");
        verdict.Should().Be(Verdict.Incomplete);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_WindowOnWholeSeconds_IncludesItsStartAndExcludesItsEnd()
    {
        for (var second = -1; second <= 5; second++)
        {
            Occur(second, startedAfter: TimeSpan.FromMilliseconds(50));
        }

        var accounting = AccountSeconds(0, 5);

        accounting.Should().BeEquivalentTo(new { Due = 5, OnTime = 5, Enqueued = 5, Executed = 5 });
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_WindowStartingWithinASecond_BeginsAtTheNextWholeSecond()
    {
        for (var second = 0; second <= 6; second++)
        {
            Occur(second, startedAfter: TimeSpan.FromMilliseconds(50));
        }

        var accounting = CronAccounting.Account(
            Start.AddMilliseconds(400), Start.AddSeconds(5).AddMilliseconds(400), _occurrences, _starts, OnTimeBound);

        accounting.Should().BeEquivalentTo(new { Due = 5, OnTime = 5, Enqueued = 5 }, "the instants are seconds 1 to 5");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_OneOccurrenceStandingForSeveralMissedInstants_CountsTheOlderInstantsMissing()
    {
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(50));
        Occur(1, startedAfter: TimeSpan.FromMilliseconds(50));
        Occur(2, startedAfter: TimeSpan.FromMilliseconds(50));

        // RunOnce after a stall: a single occurrence, for the latest due instant, replaces seconds 3 and 4.
        Occur(5, startedAfter: TimeSpan.FromMilliseconds(300));

        var accounting = AccountSeconds(0, 6);

        accounting.Should().BeEquivalentTo(new { Due = 6, OnTime = 4, Late = 0, Missing = 2, NotRun = 0, Enqueued = 4, Executed = 4 });
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    [InlineData(10, 0, 99.0, Verdict.Pass)]
    [InlineData(11, 0, 98.9, Verdict.Fail)]
    [InlineData(0, 10, 99.0, Verdict.Pass)]
    [InlineData(0, 11, 98.9, Verdict.Fail)]
    [InlineData(5, 6, 98.9, Verdict.Fail)]
    public void Account_ThousandInstants_PassesAt99PercentOnTimeAndFailsJustBelow(int missing, int late, double expectedPercent, Verdict expected)
    {
        for (var second = 0; second < 1_000; second++)
        {
            if (second < missing)
            {
                continue;
            }

            Occur(second, startedAfter: second < missing + late ? TimeSpan.FromMilliseconds(1_200) : TimeSpan.FromMilliseconds(40));
        }

        var accounting = AccountSeconds(0, 1_000);
        var verdict = Verdicts.Judge(new JobTally(accounting.Enqueued, accounting.Executed, 0), accounting.OnTimePercent, Bound.NotBelow(99, "%"));

        accounting.Due.Should().Be(1_000);
        accounting.Missing.Should().Be(missing);
        accounting.Late.Should().Be(late);
        accounting.OnTimePercent.Should().BeApproximately(expectedPercent, 1e-9);
        verdict.Should().Be(expected, "missing and late instants make the run fail, not incomplete");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_EveryInstantMissing_IsZeroPercentAndFailsRatherThanIncomplete()
    {
        var accounting = AccountSeconds(0, 5);
        var verdict = Verdicts.Judge(new JobTally(accounting.Enqueued, accounting.Executed, 0), accounting.OnTimePercent, Bound.NotBelow(99, "%"));

        accounting.Should().BeEquivalentTo(new { Due = 5, OnTime = 0, Missing = 5, Enqueued = 0, Executed = 0 });
        accounting.OnTimePercent.Should().Be(0);
        verdict.Should().Be(Verdict.Fail);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_EmptyWindow_HasNoDueInstantsAndZeroPercent()
    {
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(50));

        var accounting = AccountSeconds(0, 0);

        accounting.Should().BeEquivalentTo(new { Due = 0, OnTime = 0, Enqueued = 0 });
        accounting.OnTimePercent.Should().Be(0);
        accounting.LagsMilliseconds.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_WindowEndingBeforeItStarts_IsRejected()
    {
        var act = () => AccountSeconds(5, 4);

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("windowEnd");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_SameOccurrenceListedTwice_CountsItsJobOnce()
    {
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(50));
        _occurrences.Add(_occurrences[0]);

        var accounting = AccountSeconds(0, 1);

        accounting.Should().BeEquivalentTo(new { Due = 1, OnTime = 1, Enqueued = 1, Executed = 1 });
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-8")]
    public void Account_TwoJobsForOneInstant_CountsBothAndTakesTheEarlierStart()
    {
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(1_500));
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(200));

        var accounting = AccountSeconds(0, 1);

        accounting.Should().BeEquivalentTo(new { Due = 1, OnTime = 1, Late = 0, Enqueued = 2, Executed = 2 });
        accounting.LagsMilliseconds.Should().Equal(200);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_OccurrenceInstantWithAnOffset_MatchesItsUtcInstant()
    {
        var id = new JobId("offset-job");
        var instant = Start.AddSeconds(1).ToOffset(TimeSpan.FromHours(2));
        _occurrences.Add(StartedOccurrence(instant, id));
        _starts[id] = instant.AddMilliseconds(80);

        var accounting = AccountSeconds(0, 2);

        accounting.Should().BeEquivalentTo(new { Due = 2, OnTime = 1, Missing = 1, Enqueued = 1 });
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_OccurrencesInAnyOrder_ListsLagsInInstantOrder()
    {
        Occur(2, startedAfter: TimeSpan.FromMilliseconds(30));
        Occur(0, startedAfter: TimeSpan.FromMilliseconds(10));
        Occur(1, startedAfter: TimeSpan.FromMilliseconds(20));

        var accounting = AccountSeconds(0, 3);

        accounting.LagsMilliseconds.Should().Equal(10, 20, 30);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Account_NullArguments_AreRejected()
    {
        var noOccurrences = () => CronAccounting.Account(Start, Start.AddSeconds(1), null!, _starts, OnTimeBound);
        var noStarts = () => CronAccounting.Account(Start, Start.AddSeconds(1), _occurrences, null!, OnTimeBound);

        noOccurrences.Should().ThrowExactly<ArgumentNullException>().WithParameterName("occurrences");
        noStarts.Should().ThrowExactly<ArgumentNullException>().WithParameterName("handlerStarts");
    }

    private void Occur(int second, TimeSpan? startedAfter)
    {
        var id = new JobId($"job-{_occurrences.Count}");
        var instant = Start.AddSeconds(second);
        _occurrences.Add(StartedOccurrence(instant, id));
        if (startedAfter is { } lag)
        {
            _starts[id] = instant + lag;
        }
    }

    private RecurringOccurrence StartedOccurrence(DateTimeOffset instant, JobId id) => new()
    {
        Id = _occurrences.Count + 1,
        RecurringJobName = "bench-cron",
        State = RecurringOccurrenceState.Started,
        ScheduledFor = instant,
        JobId = id,
    };

    private CronAccounting AccountSeconds(int fromSecond, int toSecond) =>
        CronAccounting.Account(Start.AddSeconds(fromSecond), Start.AddSeconds(toSecond), _occurrences, _starts, OnTimeBound);
}
