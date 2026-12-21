using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// What the conformance suite's occurrence checks leave to the unit tests: a new occurrence no store could decide is
/// refused, and an earlier job that left the store while it was processing, as no store member removes one, is not in
/// the way.
/// </summary>
public sealed class OccurrenceStoreTests
{
    private const string _name = "sync-crm";

    [Fact]
    [Trait("Req", "REQ-239")]
    public async Task AProcessingEarlierJobThatIsNoLongerStored_CountsAsFinished()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        store.Memory.RemoveForTest(earlier).Should().BeTrue();

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "a deleted job would otherwise hold the recurring job back for good");
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-233")]
    [InlineData("null name", typeof(ArgumentNullException))]
    [InlineData("null job", typeof(ArgumentNullException))]
    [InlineData("blank name", typeof(ArgumentException))]
    [InlineData("job with a time", typeof(ArgumentException))]
    [InlineData("job with a delay", typeof(ArgumentException))]
    [InlineData("job with a unique key", typeof(ArgumentException))]
    [InlineData("undefined policy", typeof(ArgumentOutOfRangeException))]
    [InlineData("maximum of 0", typeof(ArgumentOutOfRangeException))]
    public void ANewOccurrence_ThatNoStoreCouldDecide_IsRefused(string what, Type exception)
    {
        var job = new NewJob("PlainJob", "{}", "default");
        Func<NewOccurrence> create = what switch
        {
            "null name" => () => new NewOccurrence(null!, job, OverlapPolicy.Skip),
            "null job" => () => new NewOccurrence(_name, null!, OverlapPolicy.Skip),
            "blank name" => () => new NewOccurrence(" ", job, OverlapPolicy.Skip),
            "job with a time" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", scheduledAt: ConformanceTime.Start), OverlapPolicy.Skip),
            "job with a delay" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromMinutes(1)), OverlapPolicy.Skip),
            "job with a unique key" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", uniqueKey: "k"), OverlapPolicy.Skip),
            "undefined policy" => () => new NewOccurrence(_name, job, (OverlapPolicy)9),
            _ => () => new NewOccurrence(_name, job, OverlapPolicy.Queue, 0),
        };

        FluentActions.Invoking(create).Should().Throw<ArgumentException>(what).Which.Should().BeOfType(exception);
    }
}
