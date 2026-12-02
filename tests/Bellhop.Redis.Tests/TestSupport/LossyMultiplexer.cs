using System.Collections.Concurrent;
using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The application's multiplexer, as a node borrows it, whose subscriber loses the messages the test chooses on the way
/// to the node's handlers, as wake-ups lost in the network are. Everything else goes to the real multiplexer.
/// </summary>
/// <remarks>A <see cref="DispatchProxy"/>, which forwards each call through reflection; for tests only.</remarks>
#pragma warning disable CA1852 // DispatchProxy derives the proxy types from these at run time.
internal class LossyMultiplexer : DispatchProxy
{
    // One stand-in per handler, so an UNSUBSCRIBE of the handler takes off the stand-in its SUBSCRIBE put on.
    private readonly ConcurrentDictionary<Action<RedisChannel, RedisValue>, Action<RedisChannel, RedisValue>> _standIns = new();
    private IConnectionMultiplexer _target = null!;
    private Func<bool> _drop = null!;

    /// <summary>Wraps <paramref name="target"/>; a message is lost when <paramref name="drop"/>, asked once per message, says so.</summary>
    public static IConnectionMultiplexer Wrap(IConnectionMultiplexer target, Func<bool> drop)
    {
        var proxy = Create<IConnectionMultiplexer, LossyMultiplexer>();
        var lossy = (LossyMultiplexer)(object)proxy;
        lossy._target = target;
        lossy._drop = drop;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = HookedMultiplexer.Forward(_target, targetMethod!, args);
        return targetMethod!.Name == nameof(IConnectionMultiplexer.GetSubscriber) ? LossySubscriber.Wrap((ISubscriber)result!, _drop, _standIns) : result;
    }

    internal class LossySubscriber : DispatchProxy
    {
        private ISubscriber _target = null!;
        private Func<bool> _drop = null!;
        private ConcurrentDictionary<Action<RedisChannel, RedisValue>, Action<RedisChannel, RedisValue>> _standIns = null!;

        public static ISubscriber Wrap(
            ISubscriber target, Func<bool> drop, ConcurrentDictionary<Action<RedisChannel, RedisValue>, Action<RedisChannel, RedisValue>> standIns)
        {
            var proxy = Create<ISubscriber, LossySubscriber>();
            var lossy = (LossySubscriber)(object)proxy;
            lossy._target = target;
            lossy._drop = drop;
            lossy._standIns = standIns;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is nameof(ISubscriber.Subscribe) or nameof(ISubscriber.SubscribeAsync)
                or nameof(ISubscriber.Unsubscribe) or nameof(ISubscriber.UnsubscribeAsync) && args is not null)
            {
                for (var i = 0; i < args!.Length; i++)
                {
                    if (args[i] is Action<RedisChannel, RedisValue> handler)
                    {
                        var drop = _drop;
                        args[i] = _standIns.GetOrAdd(handler, h => (channel, message) =>
                        {
                            if (!drop())
                            {
                                h(channel, message);
                            }
                        });
                    }
                }
            }

            return HookedMultiplexer.Forward(_target, targetMethod, args);
        }
    }
}
#pragma warning restore CA1852
