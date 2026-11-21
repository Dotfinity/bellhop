using System.Collections;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>Waits, in real time, for something the database or a node does in the background.</summary>
internal static class Poll
{
    /// <summary>Reads until <paramref name="done"/> accepts what was read, and returns that.</summary>
    public static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            var value = await read();
            if (done(value))
            {
                return value;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}; last read: {Describe(value)}.");
            }

            await Task.Delay(100, AcceptanceRun.Ct);
        }
    }

    private static string Describe<T>(T value) => value is IEnumerable rows and not string
        ? "[" + string.Join("; ", rows.Cast<object?>()) + "]"
        : value?.ToString() ?? "null";
}
