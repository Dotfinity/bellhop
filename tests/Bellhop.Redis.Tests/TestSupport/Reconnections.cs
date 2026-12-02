using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>Drops a client's connections from the server's side and waits for a store to answer again on new ones.</summary>
internal static class Reconnections
{
    /// <summary>Kills every connection of the client named <paramref name="clientName"/>, as a network failure would end it.</summary>
    public static async Task KillAsync(IServer admin, string clientName)
    {
        var clients = (await admin.ClientListAsync()).Where(c => c.Name == clientName).ToList();
        clients.Should().NotBeEmpty($"the client {clientName} is connected");
        foreach (var client in clients)
        {
            await admin.ExecuteAsync("CLIENT", "KILL", "ID", client.Id);
        }
    }

    /// <summary>
    /// Kills the client's connections and waits until <paramref name="multiplexer"/> has raised the loss and the
    /// restoration of its interactive connection, and the change of configuration it raises after a reconnection when it
    /// does within a second, so every handler the store added before has run. The client raises them on other threads, in
    /// no fixed order, and may raise them after a first call went through on the new connection; waiting for them makes
    /// the store's first call meet a connection that changes no more.
    /// </summary>
    public static async Task KillAndReconnectAsync(IServer admin, string clientName, IConnectionMultiplexer multiplexer)
    {
        var ct = TestContext.Current.CancellationToken;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFailed(object? sender, ConnectionFailedEventArgs e)
        {
            if (e.ConnectionType == ConnectionType.Interactive)
            {
                failed.TrySetResult();
            }
        }

        void OnRestored(object? sender, ConnectionFailedEventArgs e)
        {
            if (e.ConnectionType == ConnectionType.Interactive)
            {
                restored.TrySetResult();
            }
        }

        void OnConfigured(object? sender, EndPointEventArgs e) => configured.TrySetResult();

        multiplexer.ConnectionFailed += OnFailed;
        multiplexer.ConnectionRestored += OnRestored;
        multiplexer.ConfigurationChanged += OnConfigured;
        try
        {
            await KillAsync(admin, clientName);
            await Task.WhenAll(failed.Task, restored.Task).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await Task.WhenAny(configured.Task, Task.Delay(TimeSpan.FromSeconds(1), ct));
        }
        finally
        {
            multiplexer.ConnectionFailed -= OnFailed;
            multiplexer.ConnectionRestored -= OnRestored;
            multiplexer.ConfigurationChanged -= OnConfigured;
        }
    }

    /// <summary>The client name a connection string gives its connections.</summary>
    public static string ClientName(string connectionString) => ConfigurationOptions.Parse(connectionString).ClientName!;

    /// <summary>Waits until the store has seen its connection change and is Connecting.</summary>
    public static Task UntilConnectingAsync(RedisJobStore store) =>
        Polling.UntilAsync(() => Task.FromResult(store.Readiness.State == RedisStoreState.Connecting), "the store saw its connection change");

    /// <summary>Calls the store until it answers, as it reconnects and checks the server again.</summary>
    public static Task UntilAnsweredAsync(RedisJobStore store) =>
        Polling.UntilAsync(
            async () =>
            {
                try
                {
                    await store.GetSchemaAsync(TestContext.Current.CancellationToken);
                    return true;
                }
                catch (Exception exception) when (exception is RedisConnectionException or RedisTimeoutException)
                {
                    return false;
                }
            },
            "the store answered again");
}
