namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The start gate of the race checks. Each caller starts on a pool thread, reports that it has arrived and waits without
/// holding the thread; the gate opens once every caller has arrived, so none is let go before the last has started and a
/// store with few pool threads still sees every caller at once.
/// </summary>
internal static class RaceGate
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Calls <paramref name="call"/> once for each caller index from 0 to <paramref name="callers"/> - 1, all released at
    /// once, and returns their results in caller order.
    /// </summary>
    public static async Task<T[]> RunAsync<T>(int callers, Func<int, Task<T>> call)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = new Task[callers];
        var calls = new Task<T>[callers];
        for (var c = 0; c < callers; c++)
        {
            var caller = c;
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            arrivals[caller] = arrived.Task;
            calls[caller] = Task.Run(
                async () =>
                {
                    arrived.SetResult();
                    await go.Task;
                    return await call(caller);
                },
                Ct);
        }

        try
        {
            await Task.WhenAll(arrivals).WaitAsync(Ct);
            go.SetResult();
        }
        finally
        {
            // When the test is cancelled before every caller arrived, the ones waiting end instead of waiting for ever.
            go.TrySetCanceled();
        }

        return await Task.WhenAll(calls);
    }
}
