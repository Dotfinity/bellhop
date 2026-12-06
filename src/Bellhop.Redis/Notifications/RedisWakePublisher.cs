using Bellhop.Redis.Keys;
using Bellhop.Redis.Server;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Notifications;

/// <summary>
/// Publishes Redis wake-ups for a store that keeps its jobs elsewhere: on the namespace's wake channel when work entered
/// Enqueued, and on the controls channel when a change of the processing controls or throttles may admit claims.
/// </summary>
/// <remarks>
/// <para>
/// A request never waits for its publish and never fails: the publish runs on the thread pool. Each channel has at most
/// one PUBLISH in flight; requests that arrive meanwhile are served by one more PUBLISH once it ends, as a receiver only
/// learns that work may have arrived, however many signals say so.
/// </para>
/// <para>
/// A failed publish is not tried again, as the nodes it would have woken find the work at their next poll. The first
/// failure of an outage is logged (4330), and so is the first publish that succeeds after it (4331). Disposal stops the
/// publishes in flight and waits for them to end, so none runs against a connection disposed after it. Thread-safe.
/// </para>
/// </remarks>
internal sealed class RedisWakePublisher : IAsyncDisposable, IDisposable
{
    // Receivers ignore it; the Redis store's scripts publish the same.
    private const string _message = "1";

    private readonly RedisConnection _connection;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lane _wake;
    private readonly Lane _controls;
    private bool _failing;
    private bool _disposed;

    /// <summary>Creates the publisher. Does no I/O: the first publish connects.</summary>
    /// <param name="connection">The connection; the publisher never disposes it.</param>
    /// <param name="keys">Names the namespace's wake channel and the controls channel.</param>
    /// <param name="logger">Logs the failures and the recovery.</param>
    public RedisWakePublisher(RedisConnection connection, RedisKeys keys, ILogger logger)
    {
        _connection = connection;
        _logger = logger;
        _wake = new Lane(keys.NamespaceChannel);
        _controls = new Lane(keys.ControlsChannel);
    }

    /// <summary>Publishes on the namespace's wake channel: work entered Enqueued.</summary>
    public void PublishWake() => Publish(_wake);

    /// <summary>Publishes on the controls channel: a change of the processing controls or throttles may admit claims.</summary>
    public void PublishControls() => Publish(_controls);

    /// <summary>Stops the publishes in flight and waits for them to end; later requests publish nothing. Never fails.</summary>
    public async ValueTask DisposeAsync()
    {
        if (BeginDisposeAsync() is { } running)
        {
            await running.ConfigureAwait(false);
            _stopping.Dispose();
        }
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (BeginDisposeAsync() is { } running)
        {
            // The publishes run on the thread pool and end at once when stopped, so blocking needs no other thread.
#pragma warning disable VSTHRD002 // Dispose is synchronous.
            running.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            _stopping.Dispose();
        }
    }

    private Task? BeginDisposeAsync()
    {
        Task running;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            running = Task.WhenAll(_wake.Running, _controls.Running);
        }

        _stopping.Cancel();
        return running;
    }

    private void Publish(Lane lane)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (lane.Busy)
            {
                lane.Again = true;
                return;
            }

            lane.Busy = true;
            lane.Running = Task.Run(() => RunAsync(lane), CancellationToken.None);
        }
    }

    /// <summary>Publishes on the lane's channel, and again while requests arrived during the publish. Never fails.</summary>
    private async Task RunAsync(Lane lane)
    {
        do
        {
            try
            {
                await PublishOnceAsync(lane.Channel).ConfigureAwait(false);
            }
#pragma warning disable RCS1075 // The comment below says why the failure is dropped.
            catch (Exception)
#pragma warning restore RCS1075
            {
                // Only a logger that throws gets here, and no caller waits to be told. The run goes on to TakeAgain, which
                // serves a request made meanwhile or releases the lane: a lane left busy would take every later request as
                // served, and one released without TakeAgain would drop the request made while the log line was written.
            }
        }
        while (TakeAgain(lane));
    }

    private bool TakeAgain(Lane lane)
    {
        lock (_gate)
        {
            if (lane.Again && !_disposed)
            {
                lane.Again = false;
                return true;
            }

            lane.Again = false;
            lane.Busy = false;
            return false;
        }
    }

    private async Task PublishOnceAsync(RedisChannel channel)
    {
        try
        {
            var multiplexer = await _connection.GetMultiplexerAsync(_stopping.Token).ConfigureAwait(false);
            var publish = multiplexer.GetSubscriber().PublishAsync(channel, _message);

            // Abandoned when the publisher is disposed during it; its failure then reaches no one.
            _ = publish.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            await publish.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Failed(exception);
            return;
        }

        Succeeded();
    }

    private void Failed(Exception exception)
    {
        lock (_gate)
        {
            // A publish stopped by the disposal is no outage.
            if (_disposed || _failing)
            {
                return;
            }

            _failing = true;
        }

        RedisLog.WakeupNotPublished(_logger, exception);
    }

    private void Succeeded()
    {
        lock (_gate)
        {
            if (!_failing)
            {
                return;
            }

            _failing = false;
        }

        RedisLog.WakeupsPublishedAgain(_logger);
    }

    /// <summary>One channel's publishing; guarded by the publisher's gate.</summary>
    private sealed class Lane(RedisChannel channel)
    {
        public RedisChannel Channel { get; } = channel;

        /// <summary>Whether a PUBLISH, or the run of them that serves the requests made during it, is in flight.</summary>
        public bool Busy { get; set; }

        /// <summary>Whether a request arrived while <see cref="Busy"/>, so one more PUBLISH follows.</summary>
        public bool Again { get; set; }

        public Task Running { get; set; } = Task.CompletedTask;
    }
}
