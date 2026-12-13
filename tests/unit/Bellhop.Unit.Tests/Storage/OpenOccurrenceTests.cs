using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Whether an open occurrence a SQL store read holds a new one of its name back: a waiting one does, and a started one
/// does while its job is unfinished and not Unroutable.
/// </summary>
public sealed class OpenOccurrenceTests
{
    [Theory]
    [InlineData(RecurringOccurrenceState.Waiting, null, true)]
    [InlineData(RecurringOccurrenceState.Started, JobState.Enqueued, true)]
    [InlineData(RecurringOccurrenceState.Started, JobState.Processing, true)]
    [InlineData(RecurringOccurrenceState.Started, JobState.Scheduled, true)]
    [InlineData(RecurringOccurrenceState.Started, JobState.Unroutable, false)]
    [InlineData(RecurringOccurrenceState.Started, null, false)]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-239")]
    public void AnOccurrence_IsInTheWay_WhileWaitingOrWhileItsJobIsUnfinishedAndRoutable(
        RecurringOccurrenceState state, JobState? jobState, bool inTheWay) =>
        new OpenOccurrence(1, state, jobState is null ? null : 7, jobState).IsInTheWay.Should().Be(inTheWay);
}
