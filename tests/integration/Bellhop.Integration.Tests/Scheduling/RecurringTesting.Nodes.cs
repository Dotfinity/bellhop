namespace Bellhop.Tests.Scheduling;

/// <summary>The part that drives nodes, which only the integration tests compile.</summary>
internal static partial class RecurringTesting
{
    /// <summary>
    /// Moves the store's clock on a minute at a time, with a whole heartbeat pass, and so a reconciliation pass, of every
    /// node after each minute, so the nodes stay live while a node stopped before stops counting.
    /// </summary>
    public static async Task PassAsync(ManualClock storeClock, TimeSpan duration, params JobNode[] nodes)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += TimeSpan.FromMinutes(1))
        {
            storeClock.Now += TimeSpan.FromMinutes(1);
            await JobNode.RunHeartbeatsAsync(nodes);
        }
    }
}
