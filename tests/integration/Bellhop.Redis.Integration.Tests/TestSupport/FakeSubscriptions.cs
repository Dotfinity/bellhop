using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A multiplexer, as an application lends it to a store, that has no server: its subscriber keeps the handlers it is
/// given per channel, as the client does (a SUBSCRIBE adds the handler before it is sent and keeps it when the send fails;
/// an UNSUBSCRIBE takes it off first, and a channel the handler is not on is left alone), and it counts the handlers on
/// its connection events. A test can make the next SUBSCRIBE of a channel fail or wait for it.
/// </summary>
internal sealed class FakeSubscriptions
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Delegate>> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Func<Task>>> _next = new(StringComparer.Ordinal);
    private readonly List<string> _operations = [];
    private readonly List<Delegate> _failedHandlers = [];
    private readonly List<Delegate> _restoredHandlers = [];

    public FakeSubscriptions()
    {
        Multiplexer = Proxy<IConnectionMultiplexer, MultiplexerProxy>(this);
        Subscriber = Proxy<ISubscriber, SubscriberProxy>(this);
    }

    public IConnectionMultiplexer Multiplexer { get; }

    public ISubscriber Subscriber { get; }

    /// <summary>Runs in the attach of a ConnectionFailed handler, on the thread that attaches it.</summary>
    public Action? OnConnectionFailedAttached { get; set; }

    /// <summary>Every SUBSCRIBE and UNSUBSCRIBE in order, as "SUBSCRIBE channel".</summary>
    public IReadOnlyList<string> Operations
    {
        get
        {
            lock (_gate)
            {
                return [.. _operations];
            }
        }
    }

    public int ConnectionFailedHandlers
    {
        get
        {
            lock (_gate)
            {
                return _failedHandlers.Count;
            }
        }
    }

    public int ConnectionRestoredHandlers
    {
        get
        {
            lock (_gate)
            {
                return _restoredHandlers.Count;
            }
        }
    }

    /// <summary>The handlers on <paramref name="channel"/>; each one is called per message.</summary>
    public int Handlers(string channel)
    {
        lock (_gate)
        {
            return _handlers.TryGetValue(channel, out var handlers) ? handlers.Count : 0;
        }
    }

    /// <summary>The handlers on every channel.</summary>
    public int AllHandlers()
    {
        lock (_gate)
        {
            return _handlers.Values.Sum(h => h.Count);
        }
    }

    /// <summary>The next SUBSCRIBE of <paramref name="channel"/> fails with <paramref name="exception"/>.</summary>
    public void FailNextSubscribe(string channel, Exception exception) => Next(channel, () => Task.FromException(exception));

    /// <summary>The next SUBSCRIBE of <paramref name="channel"/> completes as <paramref name="until"/> does.</summary>
    public void HoldNextSubscribe(string channel, Task until) => Next(channel, () => until);

    private void Next(string channel, Func<Task> outcome)
    {
        lock (_gate)
        {
            if (!_next.TryGetValue(channel, out var queue))
            {
                _next[channel] = queue = new Queue<Func<Task>>();
            }

            queue.Enqueue(outcome);
        }
    }

    private Task Subscribe(RedisChannel channel, Delegate handler)
    {
        var name = channel.ToString();
        Func<Task>? outcome = null;
        lock (_gate)
        {
            _operations.Add("SUBSCRIBE " + name);
            if (!_handlers.TryGetValue(name, out var handlers))
            {
                _handlers[name] = handlers = [];
            }

            handlers.Add(handler);
            if (_next.TryGetValue(name, out var queue) && queue.Count > 0)
            {
                outcome = queue.Dequeue();
            }
        }

        return outcome?.Invoke() ?? Task.CompletedTask;
    }

    private Task Unsubscribe(RedisChannel channel, Delegate? handler)
    {
        var name = channel.ToString();
        lock (_gate)
        {
            _operations.Add("UNSUBSCRIBE " + name);
            if (_handlers.TryGetValue(name, out var handlers) && handler is not null)
            {
                handlers.Remove(handler);
            }
        }

        return Task.CompletedTask;
    }

    private object? OnMultiplexer(MethodInfo method, object?[]? args)
    {
        switch (method.Name)
        {
            case nameof(IConnectionMultiplexer.GetSubscriber):
                return Subscriber;
            case "add_ConnectionFailed":
                lock (_gate)
                {
                    _failedHandlers.Add((Delegate)args![0]!);
                }

                OnConnectionFailedAttached?.Invoke();
                return null;
            case "remove_ConnectionFailed":
                lock (_gate)
                {
                    _failedHandlers.Remove((Delegate)args![0]!);
                }

                return null;
            case "add_ConnectionRestored":
                lock (_gate)
                {
                    _restoredHandlers.Add((Delegate)args![0]!);
                }

                return null;
            case "remove_ConnectionRestored":
                lock (_gate)
                {
                    _restoredHandlers.Remove((Delegate)args![0]!);
                }

                return null;
            default:
                throw new NotSupportedException($"The fake multiplexer has no {method.Name}.");
        }
    }

    private object? OnSubscriber(MethodInfo method, object?[]? args) => method.Name switch
    {
        nameof(ISubscriber.SubscribeAsync) when args is [RedisChannel channel, Delegate handler, ..] => Subscribe(channel, handler),
        nameof(ISubscriber.UnsubscribeAsync) when args is [RedisChannel channel, var handler, ..] => Unsubscribe(channel, handler as Delegate),
        _ => throw new NotSupportedException($"The fake subscriber has no {method.Name} of these arguments."),
    };

    private static T Proxy<T, TProxy>(FakeSubscriptions owner)
        where TProxy : FakeProxy
    {
        var proxy = DispatchProxy.Create<T, TProxy>();
        ((FakeProxy)(object)proxy!).Owner = owner;
        return proxy;
    }

    /// <summary>Hands every call to its owner.</summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy types from these at run time.
    internal abstract class FakeProxy : DispatchProxy
    {
        public FakeSubscriptions Owner { get; set; } = null!;
    }

    internal class MultiplexerProxy : FakeProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Owner.OnMultiplexer(targetMethod!, args);
    }

    internal class SubscriberProxy : FakeProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Owner.OnSubscriber(targetMethod!, args);
    }
#pragma warning restore CA1852
}
