using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// What ends a store's waits for work: messages on the wake channels of the queues it has claimed from, or of its
/// namespace until its first claim, and on the controls channel, received with SUBSCRIBE on the multiplexer's
/// subscription connection.
/// </summary>
/// <remarks>
/// <para>
/// The first wait subscribes; until then nothing is received. News that arrives while no call waits is kept for the next
/// wait, which then completes at once; so is the first subscription and every return of a lost one, as work may have
/// arrived while nothing listened.
/// </para>
/// <para>
/// A failed subscription leaves the waits waiting, which the caller's polling bounds, and the next wait tries again.
/// StackExchange.Redis subscribes again by itself when its subscription connection returns; the loss and the return are
/// logged.
/// </para>
/// </remarks>
internal sealed class RedisWakeups : IAsyncDisposable, IDisposable
{
    private readonly RedisConnection _connection;
    private readonly RedisKeys _keys;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _queues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);
    private readonly List<TaskCompletionSource> _waiters = [];
    private readonly Action<RedisChannel, RedisValue> _handler;
    private Task? _subscribing;
    private ISubscriber? _subscriber;
    private IConnectionMultiplexer? _multiplexer;
    private bool _namespaceSubscribed;
    private bool _pending;
    private bool _disposed;

    public RedisWakeups(RedisConnection connection, RedisKeys keys, ILogger logger)
    {
        _connection = connection;
        _keys = keys;
        _logger = logger;
        _handler = (_, _) => Wake();
    }

    /// <summary>Notes the queues a claim searched, so later waits end on their wake channels.</summary>
    public void Claimed(IReadOnlyList<string> queues)
    {
        List<string>? subscribe = null;
        var leaveNamespace = false;
        ISubscriber? subscriber;
        lock (_gate)
        {
            foreach (var queue in queues)
            {
                _queues.Add(queue);
            }

            subscriber = _subscriber;
            if (subscriber is null)
            {
                return;
            }

            subscribe = Unsubscribed();
            leaveNamespace = subscribe.Count > 0 && _namespaceSubscribed;
            _namespaceSubscribed &= !leaveNamespace;
        }

        _ = ChangeSubscriptionsAsync(subscriber, subscribe, leaveNamespace);
    }

    /// <summary>Completes when work may have arrived since the last wait completed; never fails but for <paramref name="ct"/>.</summary>
    public Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscribing ??= Task.Run(SubscribeAsync, CancellationToken.None);
            if (_pending)
            {
                _pending = false;
                return Task.CompletedTask;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(waiter);
        }

        return WaitAsync(waiter, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (TakeForDispose() is not { } subscriber)
        {
            return;
        }

        try
        {
            foreach (var channel in subscriber.Channels)
            {
                await subscriber.Subscriber.UnsubscribeAsync(channel, _handler).ConfigureAwait(false);
            }
        }
        catch (RedisException exception)
        {
            RedisLog.WakeupsNotUnsubscribed(_logger, exception);
        }
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (TakeForDispose() is not { } subscriber)
        {
            return;
        }

        try
        {
            foreach (var channel in subscriber.Channels)
            {
                subscriber.Subscriber.Unsubscribe(channel, _handler);
            }
        }
        catch (RedisException exception)
        {
            RedisLog.WakeupsNotUnsubscribed(_logger, exception);
        }
    }

    /// <summary>
    /// Marks the wake-ups disposed and cancels the waits; returns the channels to take the handler off, when the
    /// multiplexer is the application's and so keeps running.
    /// </summary>
    private (ISubscriber Subscriber, List<RedisChannel> Channels)? TakeForDispose()
    {
        ISubscriber? subscriber;
        IConnectionMultiplexer? multiplexer;
        List<RedisChannel> channels;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            subscriber = _subscriber;
            multiplexer = _multiplexer;
            channels = [_keys.ControlsChannel, .. _subscribed.Select(_keys.QueueChannel)];
            if (_namespaceSubscribed)
            {
                channels.Add(_keys.NamespaceChannel);
            }

            foreach (var waiter in _waiters)
            {
                waiter.TrySetCanceled();
            }

            _waiters.Clear();
        }

        if (multiplexer is not null)
        {
            multiplexer.ConnectionFailed -= OnConnectionFailed;
            multiplexer.ConnectionRestored -= OnConnectionRestored;
        }

        return subscriber is null || _connection.OwnsMultiplexer ? null : (subscriber, channels);
    }

    private async Task WaitAsync(TaskCompletionSource waiter, CancellationToken ct)
    {
        try
        {
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    private async Task SubscribeAsync()
    {
        try
        {
            var multiplexer = await _connection.GetMultiplexerAsync(CancellationToken.None).ConfigureAwait(false);
            var subscriber = multiplexer.GetSubscriber();
            await subscriber.SubscribeAsync(_keys.ControlsChannel, _handler).ConfigureAwait(false);
            List<string> subscribe;
            bool joinNamespace;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _subscriber = subscriber;
                _multiplexer = multiplexer;
                subscribe = Unsubscribed();
                joinNamespace = _queues.Count == 0;
                _namespaceSubscribed = joinNamespace;
            }

            multiplexer.ConnectionFailed += OnConnectionFailed;
            multiplexer.ConnectionRestored += OnConnectionRestored;
            if (joinNamespace)
            {
                await subscriber.SubscribeAsync(_keys.NamespaceChannel, _handler).ConfigureAwait(false);
            }

            foreach (var queue in subscribe)
            {
                await subscriber.SubscribeAsync(_keys.QueueChannel(queue), _handler).ConfigureAwait(false);
            }

            // Work may have arrived before anything listened.
            Wake();
        }
        catch (Exception exception) when (exception is RedisException or ObjectDisposedException or TimeoutException)
        {
            RedisLog.WakeupsNotSubscribed(_logger, exception);
            lock (_gate)
            {
                _subscriber = null;
                _subscribing = null;
                _subscribed.Clear();
            }
        }
    }

    private async Task ChangeSubscriptionsAsync(ISubscriber subscriber, List<string> subscribe, bool leaveNamespace)
    {
        try
        {
            foreach (var queue in subscribe)
            {
                await subscriber.SubscribeAsync(_keys.QueueChannel(queue), _handler).ConfigureAwait(false);
            }

            if (leaveNamespace)
            {
                await subscriber.UnsubscribeAsync(_keys.NamespaceChannel, _handler).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is RedisException or ObjectDisposedException or TimeoutException)
        {
            // The queues stay noted, and the store's polling finds their work meanwhile.
            RedisLog.WakeupsNotSubscribed(_logger, exception);
        }
    }

    /// <summary>The noted queues not yet subscribed to, marked subscribed; under the gate.</summary>
    private List<string> Unsubscribed()
    {
        var subscribe = _queues.Where(q => !_subscribed.Contains(q)).ToList();
        _subscribed.UnionWith(subscribe);
        return subscribe;
    }

    private void Wake()
    {
        lock (_gate)
        {
            if (_waiters.Count == 0)
            {
                _pending = true;
                return;
            }

            foreach (var waiter in _waiters)
            {
                waiter.TrySetResult();
            }

            _waiters.Clear();
        }
    }

    private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs e)
    {
        if (e.ConnectionType == ConnectionType.Subscription)
        {
            RedisLog.WakeupsLost(_logger, e.FailureType.ToString(), e.Exception);
        }
    }

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        if (e.ConnectionType == ConnectionType.Subscription)
        {
            RedisLog.WakeupsRestored(_logger);

            // Messages sent while the connection was down are lost: the next claim looks for their work.
            Wake();
        }
    }
}
