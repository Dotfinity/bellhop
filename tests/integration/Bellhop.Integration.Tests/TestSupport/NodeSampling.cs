using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.TestSupport;

/// <summary>Steps a node's clock through its metrics sample intervals, one exact interval at a time.</summary>
internal static class NodeSampling
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    public static TimeSpan Interval(JobNode node) => node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NodeSampleInterval;

    /// <summary>
    /// Moves the node's clock through <paramref name="count"/> sample intervals, each once the node waits for it, and
    /// checks that it writes no sample a tick before an interval ends and exactly one when it does. The node's clock must
    /// not have moved since its last write, nor since it started.
    /// </summary>
    public static async Task RunIntervalsAsync(JobNode node, int count)
    {
        var interval = Interval(node);
        for (var i = 0; i < count; i++)
        {
            var writes = node.Store.SampleWrites;
            await WaitingAsync(node);
            node.Clock.Advance(interval - _tick);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            node.Store.SampleWrites.Should().Be(writes, "no sample is taken before a whole interval has passed");
            node.Clock.Advance(_tick);
            await Eventually.Async(() => node.Store.SampleWrites >= writes + 1, "the node wrote its next sample");
            await WaitingAsync(node);
            node.Store.SampleWrites.Should().Be(writes + 1, "one write per interval");
        }
    }

    /// <summary>
    /// Waits until the node waits for its next sample: each write follows a wait of a whole interval, so there is one
    /// such wait per write so far and one more. Built with recordTimers.
    /// </summary>
    public static Task WaitingAsync(JobNode node) =>
        Eventually.Async(() => node.Timers!.StartsOf(Interval(node)).Count > node.Store.SampleWrites, "the node waits for its next sample");
}
