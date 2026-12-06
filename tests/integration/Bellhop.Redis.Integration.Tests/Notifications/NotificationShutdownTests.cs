using System.Diagnostics;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// A node that shuts down while Redis is down, with Redis notifications on the application's multiplexer, which outlives
/// the store and so has its subscriptions taken off one by one: the store's disposal does not wait for Redis. The outage
/// is of a container of this class's own; the server the other tests share is never stopped.
/// </summary>
public sealed class NotificationShutdownTests(DedicatedRedisServer server) : IClassFixture<DedicatedRedisServer>
{
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task DisposingDuringAnOutage_OnTheApplicationsMultiplexer_DoesNotWaitForRedis()
    {
        if (!server.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}), which it never stops.");
        }

        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync($"{server.ConnectionString},abortConnect=false");
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        script.WaitForWork = ct => Task.Delay(Timeout.Infinite, ct);
        var store = new RedisNotifyingJobStore(
            inner,
            ownsInner: false,
            new RedisConnection(multiplexer),
            new RedisNotificationOptions { KeyPrefix = $"bt-{Guid.NewGuid():N}:" },
            StoreNamespace.Default,
            NullLoggerFactory.Instance);
        await store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);

        await server.StopAsync();
        try
        {
            await Polling.UntilAsync(() => Task.FromResult(!multiplexer.IsConnected), "the client saw the outage", _within);
            var disposing = Stopwatch.StartNew();
            await store.DisposeAsync().AsTask().WaitAsync(_within, Ct);

            disposing.Elapsed.Should().BeLessThan(
                TimeSpan.FromSeconds(2), "taking the subscriptions off a disconnected multiplexer must not wait out the client's timeouts");
        }
        finally
        {
            await server.StartAgainAsync();
        }
    }
}
