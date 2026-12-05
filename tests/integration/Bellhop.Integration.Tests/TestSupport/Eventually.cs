namespace Bellhop.Tests.TestSupport;

/// <summary>Waits, in real time, for something the node does in the background.</summary>
internal static class Eventually
{
    public static async Task Async(Func<bool> condition, string what, Action? meanwhile = null, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            meanwhile?.Invoke();
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }
}
