namespace Bellhop.Benchmarks.Tests.HarnessTests;

/// <summary>Runs actions on the pool released at one instant, so a recorder's lock is contended rather than taken in turn.</summary>
internal static class Together
{
    /// <param name="count">How many actions run.</param>
    /// <param name="action">The action, given its index from 0 to <paramref name="count"/> - 1.</param>
    public static async Task RunAsync(int count, Action<int> action)
    {
        // Awaited rather than a Barrier: this project keeps the runtime's default minimum of pool threads, so blocking
        // them would leave the later actions waiting for the pool to grow.
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count)
            .Select(index => Task.Run(
                async () =>
                {
                    await go.Task;
                    action(index);
                },
                TestContext.Current.CancellationToken))
            .ToArray();
        go.SetResult();
        await Task.WhenAll(tasks);
    }
}
