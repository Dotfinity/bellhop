using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A subscriber that subscribes as asked but never hands a message to the handler it was given: every message published
/// to its channels is lost on the way, as a wake-up lost in the network is.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class DeafSubscriber : DispatchProxy
#pragma warning restore CA1852
{
    private static readonly Action<RedisChannel, RedisValue> _nobody = (_, _) => { };

    private ISubscriber _target = null!;

    public static ISubscriber Wrap(ISubscriber target)
    {
        var proxy = Create<ISubscriber, DeafSubscriber>();
        ((DeafSubscriber)(object)proxy)._target = target;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name is nameof(ISubscriber.Subscribe) or nameof(ISubscriber.SubscribeAsync) && args is not null)
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] is Action<RedisChannel, RedisValue>)
                {
                    args[i] = _nobody;
                }
            }
        }

        return HookedMultiplexer.Forward(_target, targetMethod, args);
    }
}
