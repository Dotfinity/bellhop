using System.Diagnostics;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Real-time waits of the reset tests: hosts whose clocks are fakes the test moves on a step at a time, letting real time
/// pass between steps, so their loops make the calls they fell due for while the server's clock runs on; and a wait for
/// the server's clock itself, which a reconciliation's wait is measured on.
/// </summary>
internal static class Pacing
{
    /// <summary>How far each step moves the hosts' clocks at least.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Moves the hosts' clocks on a step at a time until <paramref name="done"/> holds, checked before each step. A step is
    /// <see cref="Step"/>, or the real time since the last one when that is longer.
    /// </summary>
    /// <remarks>
    /// Leases and the reconciliation's wait end by the server's clock, which runs in real time, and a host renews its
    /// leases by its own. On a slow machine fixed steps would leave the hosts' clocks behind the server's, and a lease of a
    /// few seconds would end before its holder renewed it.
    /// </remarks>
    public static Task HostsUntilAsync(IReadOnlyList<RedisHost> hosts, Func<Task<bool>> done, string what)
    {
        var last = Stopwatch.GetTimestamp();
        return Polling.UntilAsync(
            async () =>
            {
                if (await done())
                {
                    return true;
                }

                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(last, now);
                var step = elapsed > Step ? elapsed : Step;
                last = now;
                foreach (var host in hosts)
                {
                    host.Clock.Advance(step);
                }

                await Task.Delay(20, TestContext.Current.CancellationToken);
                return false;
            },
            what);
    }

    /// <inheritdoc cref="HostsUntilAsync(IReadOnlyList{RedisHost}, Func{Task{bool}}, string)"/>
    public static Task HostsUntilAsync(IReadOnlyList<RedisHost> hosts, Func<bool> done, string what) =>
        HostsUntilAsync(hosts, () => Task.FromResult(done()), what);

    /// <summary>
    /// Runs <paramref name="action"/> while moving the hosts' clocks on as
    /// <see cref="HostsUntilAsync(IReadOnlyList{RedisHost}, Func{bool}, string)"/> does, until it ends; its result.
    /// </summary>
    /// <remarks>
    /// For the test's own work that takes real time, such as starting another host or flushing, while a host holds a lease
    /// of a few seconds: the lease ends by the server's clock whatever the test does, and the host renews it only as its own
    /// clock passes.
    /// </remarks>
    public static async Task<T> HostsWhileAsync<T>(IReadOnlyList<RedisHost> hosts, Func<Task<T>> action, string what)
    {
        var running = Task.Run(action, TestContext.Current.CancellationToken);
        await HostsUntilAsync(hosts, () => running.IsCompleted, what);
        return await running;
    }

    /// <inheritdoc cref="HostsWhileAsync{T}(IReadOnlyList{RedisHost}, Func{Task{T}}, string)"/>
    public static Task HostsWhileAsync(IReadOnlyList<RedisHost> hosts, Func<Task> action, string what) =>
        HostsWhileAsync(
            hosts,
            async () =>
            {
                await action();
                return true;
            },
            what);

    /// <summary>
    /// Moves the hosts' clocks on, running <paramref name="check"/> before each step, until the server's clock reaches
    /// <paramref name="microseconds"/>.
    /// </summary>
    public static Task HostsUntilServerTimeAsync(RedisServer server, IReadOnlyList<RedisHost> hosts, long microseconds, Func<Task> check) =>
        HostsUntilAsync(
            hosts,
            async () =>
            {
                await check();
                return await server.ServerMicrosecondsAsync() >= microseconds;
            },
            "the server's clock passed the time");

    /// <summary>
    /// Waits in real time until the server's clock reaches <paramref name="microseconds"/>, so a call that reads TIME after
    /// it is at least that late.
    /// </summary>
    public static async Task ServerTimeAsync(RedisServer server, long microseconds)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await server.ServerMicrosecondsAsync() < microseconds)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the server's clock reaches the time within 30 seconds");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
