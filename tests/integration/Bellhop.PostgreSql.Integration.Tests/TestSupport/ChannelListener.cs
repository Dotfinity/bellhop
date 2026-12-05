using System.Collections.Concurrent;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A test session listening on the default schema's notification channel, outside every store, to see exactly which
/// writes notify. PostgreSQL delivers notifications in commit order, so a marker the test sends after a write arrives
/// after every notification that write sent: what came before the marker is what the writes since the last read sent.
/// </summary>
internal sealed class ChannelListener : IAsyncDisposable
{
    private readonly TestDatabase _db;
    private readonly NpgsqlConnection _connection;
    private readonly ConcurrentQueue<string> _payloads = new();

    private ChannelListener(TestDatabase db, NpgsqlConnection connection)
    {
        _db = db;
        _connection = connection;
        _connection.Notification += (_, e) => _payloads.Enqueue(e.Payload);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ChannelListener> StartAsync(TestDatabase db)
    {
        var connection = await db.OpenAsync();
        await using (var command = new NpgsqlCommand("LISTEN \"bellhop\"", connection))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        return new ChannelListener(db, connection);
    }

    /// <summary>How many notifications the writes committed since the last call sent, read up to a marker.</summary>
    public async Task<int> NotificationsSinceLastReadAsync()
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        await _db.ExecuteAsync($"SELECT pg_notify('bellhop', '{marker}')");
        var count = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            while (_payloads.TryDequeue(out var payload))
            {
                if (payload == marker)
                {
                    return count;
                }

                count++;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The test's marker notification did not arrive.");
            }

            await _connection.WaitAsync(TimeSpan.FromMilliseconds(100), Ct);
        }
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
