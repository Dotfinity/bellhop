using Bellhop.Redis.Keys;
using Bellhop.Redis.Server;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Notifications;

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
/// Every change of the subscriptions (the first subscription, a claim's new queues, the undoing of a failure, the
/// release at dispose) runs as one step of a chain, after the one before has ended, so no change overtakes another. A
/// failed first subscription is undone whole and the next wait tries again; a queue whose subscription failed is tried
/// again by the next claim from it, and the namespace's channel is kept until every claimed queue's is subscribed.
/// Meanwhile the caller's polling bounds the waits. A failed subscription is logged once until one succeeds, so a Redis
/// that is down logs once, not at every wait. StackExchange.Redis subscribes again by itself when its subscription
/// connection returns; the loss and the return are logged.
/// </para>
/// </remarks>
internal sealed class RedisWakeups : IAsyncDisposable, IDisposable
{
    private readonly RedisConnection _connection;
    private readonly RedisKeys _keys;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _queues = new(StringComparer.Ordinal);
    private readonly List<TaskCompletionSource> _waiters = [];
    private readonly Action<RedisChannel, RedisValue> _handler;

    // The queues, and the two flags below, whose channel the handler may be on: set before the SUBSCRIBE is sent (the
    // client adds the handler before it sends one, and keeps it when the send fails) and cleared once it is taken off.
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);
    private bool _controlsSubscribed;
    private bool _namespaceSubscribed;

    private Task _changes = Task.CompletedTask;
    private ISubscriber? _subscriber;
    private IConnectionMultiplexer? _multiplexer;
    private bool _subscribing;
    private bool _changeQueued;
    private bool _pending;
    private bool _disposed;

    // Whether a subscription failed and none has succeeded since; only the first failure of such a run is logged.
    private bool _subscribeFailing;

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
        lock (_gate)
        {
            var unsubscribed = false;
            foreach (var queue in queues)
            {
                _queues.Add(queue);
                unsubscribed |= !_subscribed.Contains(queue);
            }

            // Before the first subscription is queued there is nothing to change: it subscribes to every noted queue.
            if (unsubscribed && _subscribing && !_changeQueued && !_disposed)
            {
                _changeQueued = true;
                _ = ThenAsync(ChangeAsync);
            }
        }
    }

    /// <summary>Completes when work may have arrived since the last wait completed; never fails but for <paramref name="ct"/>.</summary>
    public Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_subscribing)
            {
                _subscribing = true;
                _ = ThenAsync(SubscribeAsync);
            }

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

    /// <summary>
    /// Cancels the waits and takes the handler off every channel, after any change still running; on a multiplexer the
    /// connection owns, which is disposed next, the release goes on after this returns.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (BeginDisposeAsync() is { } release)
        {
            await release.ConfigureAwait(false);
        }
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (BeginDisposeAsync() is { } release)
        {
            // As the subscriber's own synchronous UNSUBSCRIBE would block; no step of the chain needs the caller's thread.
#pragma warning disable VSTHRD002 // Dispose is synchronous.
            release.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }
    }

    /// <summary>
    /// Marks the wake-ups disposed, cancels the waits and queues the release; returns it when the multiplexer is the
    /// application's and so keeps running with whatever is left on it.
    /// </summary>
    private Task? BeginDisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            foreach (var waiter in _waiters)
            {
                waiter.TrySetCanceled();
            }

            _waiters.Clear();
            var release = ThenAsync(ReleaseAsync);
            return _connection.OwnsMultiplexer ? null : release;
        }
    }

    /// <summary>Queues <paramref name="step"/> after every change queued before it; under the gate. A step never fails.</summary>
    private Task ThenAsync(Func<Task> step)
    {
        _changes = _changes
            .ContinueWith(_ => step(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default)
            .Unwrap();
        return _changes;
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

    /// <summary>The first subscription: the controls channel, the connection events, then the noted channels.</summary>
    private async Task SubscribeAsync()
    {
        try
        {
            var multiplexer = await _connection.GetMultiplexerAsync(CancellationToken.None).ConfigureAwait(false);
            var subscriber = multiplexer.GetSubscriber();
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _multiplexer = multiplexer;
                _subscriber = subscriber;
                _controlsSubscribed = true;
            }

            multiplexer.ConnectionFailed += OnConnectionFailed;
            multiplexer.ConnectionRestored += OnConnectionRestored;
            await subscriber.SubscribeAsync(_keys.ControlsChannel, _handler).ConfigureAwait(false);
            await ApplyAsync(subscriber).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
            }

            if (!disposed)
            {
                NotSubscribed(exception);
            }

            // Undone whole, so the next try adds no second handler or event handler.
            await ReleaseAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _subscribing = false;
            }

            return;
        }

        Subscribed();

        // Work may have arrived before anything listened.
        Wake();
    }

    /// <summary>A later change: the channels of the queues claims noted since the last change.</summary>
    private async Task ChangeAsync()
    {
        ISubscriber? subscriber;
        lock (_gate)
        {
            _changeQueued = false;
            subscriber = _disposed ? null : _subscriber;
        }

        if (subscriber is null)
        {
            return;
        }

        try
        {
            await ApplyAsync(subscriber).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The failed queues stay noted and unsubscribed, so the next claim from them tries again.
            NotSubscribed(exception);
            return;
        }

        Subscribed();
    }

    private void NotSubscribed(Exception exception)
    {
        lock (_gate)
        {
            if (_subscribeFailing)
            {
                return;
            }

            _subscribeFailing = true;
        }

        RedisLog.WakeupsNotSubscribed(_logger, exception);
    }

    private void Subscribed()
    {
        lock (_gate)
        {
            _subscribeFailing = false;
        }
    }

    /// <summary>
    /// Subscribes to the noted queues' channels not subscribed yet, then joins the namespace's channel when no queue is
    /// noted, or leaves it once every noted queue's channel is subscribed. A queue whose SUBSCRIBE fails, and the rest,
    /// is left unsubscribed and the failure thrown.
    /// </summary>
    private async Task ApplyAsync(ISubscriber subscriber)
    {
        List<string> subscribe;
        bool joinNamespace;
        lock (_gate)
        {
            subscribe = _queues.Where(q => !_subscribed.Contains(q)).ToList();
            _subscribed.UnionWith(subscribe);
            joinNamespace = _queues.Count == 0;
        }

        for (var i = 0; i < subscribe.Count; i++)
        {
            var channel = _keys.QueueChannel(subscribe[i]);
            try
            {
                await subscriber.SubscribeAsync(channel, _handler).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await UnsubscribeAsync(subscriber, channel).ConfigureAwait(false);
                lock (_gate)
                {
                    _subscribed.ExceptWith(subscribe.Skip(i));
                }

                throw;
            }
        }

        if (joinNamespace && !_namespaceSubscribed)
        {
            _namespaceSubscribed = true;
            await subscriber.SubscribeAsync(_keys.NamespaceChannel, _handler).ConfigureAwait(false);
        }
        else if (!joinNamespace && _namespaceSubscribed)
        {
            // The client takes the handler off before it sends the UNSUBSCRIBE, so it is off even when that fails.
            _namespaceSubscribed = false;
            await UnsubscribeAsync(subscriber, _keys.NamespaceChannel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the handler off every channel it may be on and the event handlers off the multiplexer, and forgets the
    /// subscriber; a disposed store's own multiplexer, disposed with it, takes its subscriptions along. Never fails.
    /// </summary>
    private async Task ReleaseAsync()
    {
        ISubscriber? subscriber;
        IConnectionMultiplexer? multiplexer;
        List<RedisChannel> channels = [];
        bool unsubscribe;
        lock (_gate)
        {
            subscriber = _subscriber;
            multiplexer = _multiplexer;
            _subscriber = null;
            _multiplexer = null;
            if (_controlsSubscribed)
            {
                channels.Add(_keys.ControlsChannel);
            }

            if (_namespaceSubscribed)
            {
                channels.Add(_keys.NamespaceChannel);
            }

            channels.AddRange(_subscribed.Select(_keys.QueueChannel));
            _controlsSubscribed = false;
            _namespaceSubscribed = false;
            _subscribed.Clear();
            unsubscribe = !(_disposed && _connection.OwnsMultiplexer);
        }

        if (multiplexer is not null)
        {
            multiplexer.ConnectionFailed -= OnConnectionFailed;
            multiplexer.ConnectionRestored -= OnConnectionRestored;
        }

        if (subscriber is null || !unsubscribe)
        {
            return;
        }

        foreach (var channel in channels)
        {
            await UnsubscribeAsync(subscriber, channel).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the handler off <paramref name="channel"/>; a failure is logged, not thrown.</summary>
    private async Task UnsubscribeAsync(ISubscriber subscriber, RedisChannel channel)
    {
        try
        {
            await subscriber.UnsubscribeAsync(channel, _handler).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RedisLog.WakeupsNotUnsubscribed(_logger, exception);
        }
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
