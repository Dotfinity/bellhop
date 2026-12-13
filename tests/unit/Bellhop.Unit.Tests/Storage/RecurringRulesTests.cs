using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Which recurring job writes stop the job, so its waiting occurrences are skipped, and with which reason; and the
/// occurrence records the SQL stores build.
/// </summary>
public sealed class RecurringRulesTests
{
    public static TheoryData<RecurringJobState, RecurringJobState?, RecurringOccurrenceSkipReason?> Writes => new()
    {
        { RecurringJobState.Active, null, RecurringOccurrenceSkipReason.Removed },
        { RecurringJobState.Paused, null, RecurringOccurrenceSkipReason.Removed },
        { RecurringJobState.Orphaned, null, RecurringOccurrenceSkipReason.Removed },
        { RecurringJobState.Active, RecurringJobState.Orphaned, RecurringOccurrenceSkipReason.Orphaned },
        { RecurringJobState.Paused, RecurringJobState.Orphaned, RecurringOccurrenceSkipReason.Orphaned },
        { RecurringJobState.Active, RecurringJobState.Paused, RecurringOccurrenceSkipReason.Paused },
        { RecurringJobState.Orphaned, RecurringJobState.Orphaned, null },
        { RecurringJobState.Paused, RecurringJobState.Paused, null },
        { RecurringJobState.Orphaned, RecurringJobState.Paused, null },
        { RecurringJobState.Active, RecurringJobState.Active, null },
        { RecurringJobState.Paused, RecurringJobState.Active, null },
        { RecurringJobState.Orphaned, RecurringJobState.Active, null },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    [Trait("Req", "REQ-237")]
    public void StopReason_IsTheReasonOfAWriteThatRemovesOrphansOrPausesTheJob_AndNullForAnyOther(
        RecurringJobState from, RecurringJobState? to, RecurringOccurrenceSkipReason? reason)
    {
        var read = Record(from);

        RecurringRules.StopReason(read, to is { } state ? Record(state) : null).Should().Be(reason);
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public void Occurrence_HoldsWhatItIsGiven()
    {
        var at = new DateTimeOffset(2026, 12, 13, 9, 30, 0, TimeSpan.Zero);

        RecurringRules.Occurrence(5, "sync-crm", RecurringOccurrenceState.Skipped, at, null, RecurringOccurrenceSkipReason.Overlap)
            .Should().Be(new RecurringOccurrence
            {
                Id = 5,
                RecurringJobName = "sync-crm",
                State = RecurringOccurrenceState.Skipped,
                ScheduledFor = at,
                SkipReason = RecurringOccurrenceSkipReason.Overlap,
            });
    }

    private static RecurringJobRecord Record(RecurringJobState state) => new()
    {
        Name = "sync-crm",
        Origin = RecurringJobOrigin.Code,
        JobName = "sync",
        Schedule = "*/5 * * * *",
        State = state,
    };
}
