using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Signals the test publishes itself on the channels nodes with Redis notifications listen to, from a connection of
/// its own: the message nodes send, bursts of duplicates, ids of jobs that do not exist, and arbitrary bytes. A node
/// must treat each as no more than "work may have arrived".
/// </summary>
internal static class InjectedSignals
{
    /// <summary>The kinds of signal <see cref="PublishAsync"/> chooses among.</summary>
    public const int Kinds = 5;

    /// <summary>Publishes <paramref name="count"/> signals of kinds <paramref name="random"/> picks; returns them, described.</summary>
    /// <param name="publisher">The connection that publishes, which is no node's.</param>
    /// <param name="prefix">The nodes' prefix.</param>
    /// <param name="random">Picks each signal.</param>
    /// <param name="count">How many signals; a burst of duplicates counts as one.</param>
    public static async Task<IReadOnlyList<string>> PublishAsync(IConnectionMultiplexer publisher, string prefix, Random random, int count)
    {
        var subscriber = publisher.GetSubscriber();
        var wake = RedisChannel.Literal(NotificationCommands.WakeChannel(prefix));
        var controls = RedisChannel.Literal(NotificationCommands.ControlsChannel(prefix));
        var sent = new List<string>();
        for (var i = 0; i < count; i++)
        {
            switch (random.Next(Kinds))
            {
                case 0:
                    await subscriber.PublishAsync(wake, "1");
                    sent.Add("wake");
                    break;
                case 1:
                    await subscriber.PublishAsync(controls, "1");
                    sent.Add("controls");
                    break;
                case 2:
                    var unknown = random.NextInt64(1_000_000_000_000, long.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await subscriber.PublishAsync(wake, unknown);
                    sent.Add("unknown job " + unknown);
                    break;
                case 3:
                    var bytes = new byte[random.Next(0, 48)];
                    random.NextBytes(bytes);
                    await subscriber.PublishAsync(random.Next(2) == 0 ? wake : controls, bytes);
                    sent.Add($"{bytes.Length} random bytes");
                    break;
                default:
                    var burst = random.Next(2, 20);
                    await Task.WhenAll(Enumerable.Range(0, burst).Select(_ => subscriber.PublishAsync(wake, "1")));
                    sent.Add($"{burst} duplicates");
                    break;
            }
        }

        return sent;
    }
}
