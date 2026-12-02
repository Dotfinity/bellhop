using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A multiplexer, as an application lends it, with no server behind it: its subscriber records every PUBLISH the moment
/// it is sent and answers it as the test says: at once by default, held until the test lets it go, or failed. Any other
/// call fails, so a store that reads or writes through it fails the test.
/// </summary>
internal sealed class FakePublishes
{
    private readonly Lock _gate = new();
    private readonly List<(string Channel, string Message)> _published = [];
    private TaskCompletionSource<long>? _held;
    private Exception? _failure;

    public FakePublishes() => Multiplexer = Proxy<IConnectionMultiplexer, MultiplexerProxy>(this);

    public IConnectionMultiplexer Multiplexer { get; }

    /// <summary>Every PUBLISH sent so far, in order.</summary>
    public IReadOnlyList<(string Channel, string Message)> Published
    {
        get
        {
            lock (_gate)
            {
                return [.. _published];
            }
        }
    }

    /// <summary>The PUBLISHes sent so far on <paramref name="channel"/>.</summary>
    public int Count(string channel)
    {
        lock (_gate)
        {
            return _published.Count(p => p.Channel == channel);
        }
    }

    /// <summary>Every PUBLISH sent from now on is answered only once <see cref="Release"/> is called.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _held = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Answers the held PUBLISHes; the next ones are answered at once.</summary>
    public void Release()
    {
        TaskCompletionSource<long>? held;
        lock (_gate)
        {
            held = _held;
            _held = null;
        }

        held?.TrySetResult(1);
    }

    /// <summary>Every PUBLISH sent from now on fails with <paramref name="failure"/>; null lets them succeed again.</summary>
    public void Fail(Exception? failure)
    {
        lock (_gate)
        {
            _failure = failure;
        }
    }

    private Task<long> Publish(RedisChannel channel, RedisValue message)
    {
        lock (_gate)
        {
            _published.Add((channel.ToString(), message.ToString()));
            if (_failure is { } failure)
            {
                return Task.FromException<long>(failure);
            }

            return _held?.Task ?? Task.FromResult(1L);
        }
    }

    private object? OnMultiplexer(MethodInfo method) => method.Name switch
    {
        nameof(IConnectionMultiplexer.GetSubscriber) => Proxy<ISubscriber, SubscriberProxy>(this),
        _ => throw new NotSupportedException($"The fake multiplexer has no {method.Name}: only publishes are expected."),
    };

    private object? OnSubscriber(MethodInfo method, object?[]? args) => method.Name switch
    {
        nameof(ISubscriber.PublishAsync) when args is [RedisChannel channel, RedisValue message, ..] => Publish(channel, message),
        _ => throw new NotSupportedException($"The fake subscriber has no {method.Name}: only publishes are expected."),
    };

    private static T Proxy<T, TProxy>(FakePublishes owner)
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
        public FakePublishes Owner { get; set; } = null!;
    }

    internal class MultiplexerProxy : FakeProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Owner.OnMultiplexer(targetMethod!);
    }

    internal class SubscriberProxy : FakeProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Owner.OnSubscriber(targetMethod!, args);
    }
#pragma warning restore CA1852
}
