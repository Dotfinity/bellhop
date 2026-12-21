using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The far edge of the job counts' window in memory, which needs the clock set back to before a transition; the rest is
/// checked by the conformance suite.
/// </summary>
public sealed class JobCountsStoreTests
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task TheWindow_HoldsATransitionAtTheStoresTime_AndNoneLaterThanIt()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var memory = new InMemoryJobStore(clock);
        IJobStore store = memory;
        await MemoryJobs.InStateAsync(memory, JobState.Succeeded, d => clock.Now += d);

        (await store.GetJobCountsAsync(_window, Ct)).Succeeded.Should().Be(1, "the store's time itself is in the window");
        clock.Now -= TimeSpan.FromTicks(1);
        (await store.GetJobCountsAsync(_window, Ct)).Succeeded.Should().Be(0, "a transition later than the store's time is out");
    }
}
