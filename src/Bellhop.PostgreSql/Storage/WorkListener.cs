using Bellhop.PostgreSql.Schema;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Bellhop.PostgreSql.Storage;

/// <summary>
/// Listens on the schema's notification channel on a connection of its own, and wakes the callers of
/// <see cref="WaitAsync"/> when a store write made work available.
/// </summary>
/// <remarks>
/// <para>
/// The connection is opened by the first wait and kept open. When it is lost, the loss is logged once and the next wait
/// tries to connect again, so attempts follow the pace of the node's polls and need no clock here. The first connect
/// wakes the waiters once, since work may have arrived before anything listened.
/// </para>
/// <para>
/// News that arrives while nothing waits is kept for the next wait, which then returns at once.
/// </para>
/// </remarks>
internal sealed class WorkListener : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _schema;
    private readonly string _listen;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly List<TaskCompletionSource> _waiters = [];
    private readonly CancellationTokenSource _disposing = new();
    private Task? _listening;
    private TaskCompletionSource? _retry;
    private bool _pending;
    private bool _disposed;

    /// <param name="dataSource">Opens the listening connection; one that is not pooled, since it is held for good.</param>
    /// <param name="schema">The schema whose channel to listen on: its name, which needs no quoting.</param>
    /// <param name="logger">Logs the connection's loss and return.</param>
    public WorkListener(NpgsqlDataSource dataSource, string schema, ILogger logger)
    {
        _dataSource = dataSource;
        _schema = schema;
        _listen = $"LISTEN {SchemaName.Quote(schema)}";
        _logger = logger;
    }

    /// <summary>Completes when work may have arrived since the last wait completed; never fails but for <paramref name="ct"/>.</summary>
    public Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _listening ??= Task.Run(ListenAsync, CancellationToken.None);
            _retry?.TrySetResult();
            if (_pending)
            {
                _pending = false;
                return Task.CompletedTask;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(waiter);
        }

        return WaitCoreAsync(waiter, ct);
    }

    public async ValueTask DisposeAsync()
    {
        Task? listening;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            listening = _listening;
            _retry?.TrySetResult();
        }

        await _disposing.CancelAsync().ConfigureAwait(false);
        if (listening is not null)
        {
            await listening.ConfigureAwait(false);
        }

        _disposing.Dispose();
    }

    private async Task WaitCoreAsync(TaskCompletionSource waiter, CancellationToken ct)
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

    private async Task ListenAsync()
    {
        var stopping = _disposing.Token;
        var lost = false;
        var connected = false;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(stopping).ConfigureAwait(false);
                connection.Notification += (_, _) => Wake();
                await using (var command = new NpgsqlCommand(_listen, connection))
                {
                    await command.ExecuteNonQueryAsync(stopping).ConfigureAwait(false);
                }

                // The first connect wakes the waiters, as work may have arrived before anything listened. One after a loss
                // does not: the nodes polled meanwhile, and a connection that keeps dropping must not make them claim
                // without pause.
                if (lost)
                {
                    lost = false;
                    PostgreSqlLog.NotificationsRestored(_logger, _schema);
                }
                else if (!connected)
                {
                    Wake();
                }

                connected = true;
                while (true)
                {
                    await connection.WaitAsync(stopping).ConfigureAwait(false);
                }
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                // Disposal ends the wait, however Npgsql reports it.
                return;
            }
            catch (Exception exception)
            {
                // Any failure of the connection: the nodes poll until a later wait connects again.
                if (!lost)
                {
                    lost = true;
                    PostgreSqlLog.NotificationsLost(_logger, _schema, exception);
                }
            }

            await WaitForRetryAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits for the next <see cref="WaitAsync"/>, or the store's disposal, before connecting again.</summary>
    private Task WaitForRetryAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _retry.Task;
        }
    }
}
