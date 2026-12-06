using Bellhop.Jobs;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// The wait for work with UseRedisNotifications: it ends on a wake-up another node's write published, or on the wrapped
/// store's own news, whichever comes first; news that arrives between waits ends the next one at once, and only that
/// one; the token ends it, and a failure of the wrapped store's wait reaches the caller. While Redis cannot be reached
/// only the wrapped store's news and the token end it, so the node's polling paces it. The capabilities are the wrapped
/// store's with PushNotifications.
/// </summary>
public sealed class NotificationWaitTests(RedisServer server) : RedisTest(server)
{
    // Only bounds a wait on what is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(15);

    // How long a wait that must not end is watched; news on Redis arrives in milliseconds.
    private static readonly TimeSpan _watched = TimeSpan.FromMilliseconds(300);

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task AWait_EndsOnTheWakeupAnotherNodesWritePublished_RoundAfterRound()
    {
        var inner = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var writer = Wrap(inner);
        var waiter = Wrap(inner);
        await waiter.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);

        for (var round = 0; round < 3; round++)
        {
            var wait = waiter.WaitForWorkAsync(Ct);
            await Task.Delay(_watched, Ct);
            wait.IsCompleted.Should().BeFalse("nothing was written in round {0} yet, and the in-memory store pushes nothing", round);

            await writer.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "node-a", Ct);

            await wait.WaitAsync(_within, Ct);
        }
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task TheFirstWait_SubscribesToTheNamespacesWakeChannelAndTheControlsChannel_AndEndsAtOnce()
    {
        var store = Wrap(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)), "orders");

        var lines = await CallRecording.RecordAsync(Scope, () => store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct));

        lines.Where(l => l.Line.Command == "SUBSCRIBE").SelectMany(l => l.Line.Arguments.Skip(1))
            .Where(c => c != RecordingChecks.ConfigurationChannel)
            .Should().BeEquivalentTo(
                [NotificationCommands.WakeChannel(Scope.Prefix, "orders"), NotificationCommands.ControlsChannel(Scope.Prefix)],
                "work may have arrived before anything listened, so the first wait ends once both are subscribed");
        NotificationCommands.Violations(lines, IsScopes, Scope.Prefix, "orders").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task AWait_EndsOnTheWrappedStoresOwnNews()
    {
        var news = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var store = Wrap(inner);
        await store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);
        script.WaitForWork = ct => news.Task.WaitAsync(ct);

        var wait = store.WaitForWorkAsync(Ct);
        await Task.Delay(_watched, Ct);
        wait.IsCompleted.Should().BeFalse("neither Redis nor the wrapped store has news");
        news.SetResult();

        await wait.WaitAsync(_within, Ct);
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task NewsThatArrivesBetweenWaits_EndsTheNextWaitAtOnce_AndOnlyThatOne()
    {
        var inner = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var writer = Wrap(inner);
        var waiter = Wrap(inner);
        await waiter.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);
        var before = (await Scope.AllRecordedAsync()).Count;

        await writer.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "node-a", Ct);
        await Polling.UntilAsync(
            async () => (await Scope.AllRecordedAsync()).Skip(before).Any(l => l.Line.Command == "PUBLISH"), "the write published", _within);
        await Task.Delay(_watched, Ct);

        await waiter.WaitForWorkAsync(Ct).WaitAsync(TimeSpan.FromSeconds(1), Ct);
        var next = waiter.WaitForWorkAsync(Ct);
        await Task.Delay(_watched, Ct);
        next.IsCompleted.Should().BeFalse("the news ended one wait; nothing new arrived since");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task AWaitWithACancelledToken_Throws_AndSubscribesToNothing()
    {
        var store = Wrap(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var lines = await CallRecording.RecordAsync(
            Scope, () => FluentActions.Awaiting(() => store.WaitForWorkAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>());

        lines.Should().BeEmpty("a wait that never began sends nothing");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task CancellingAWait_EndsIt_AndTheWrappedStoresWaitWithIt()
    {
        var innerWaitEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var store = Wrap(inner);
        await store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);
        script.WaitForWork = async ct =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                innerWaitEnded.TrySetResult(ct.IsCancellationRequested);
            }
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var wait = store.WaitForWorkAsync(stop.Token);
        await stop.CancelAsync();

        await FluentActions.Awaiting(() => wait.WaitAsync(_within, Ct)).Should().ThrowAsync<OperationCanceledException>();
        (await innerWaitEnded.Task.WaitAsync(_within, Ct)).Should().BeTrue("the wrapped store's wait was cancelled, not left running");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailureOfTheWrappedStoresWait_ReachesTheCaller(bool throwsAtOnce)
    {
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var store = Wrap(inner);
        await store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct);
        var failure = new InvalidOperationException("The wrapped store's wait failed.");
        script.WaitForWork = throwsAtOnce ? _ => throw failure : _ => Task.FromException(failure);

        var thrown = await FluentActions.Awaiting(() => store.WaitForWorkAsync(Ct).WaitAsync(_within, Ct)).Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Should().BeSameAs(failure);
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task WhileRedisCannotBeReached_AWaitEndsOnlyOnTheWrappedStoresNewsOrTheToken()
    {
        using var closed = ClosedPort.Reserve();
        var logs = new CapturingLoggerProvider();
        var news = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var store = new RedisNotifyingJobStore(
            inner,
            ownsInner: false,
            RedisConnection.ForNotifications($"127.0.0.1:{closed.Port},connectTimeout=500,password={SecretScan.CanaryPassword}"),
            new RedisNotificationOptions { KeyPrefix = Scope.Prefix },
            StoreNamespace.Default,
            new Microsoft.Extensions.Logging.LoggerFactory([logs]));
        script.WaitForWork = ct => news.Task.WaitAsync(ct);

        var wait = store.WaitForWorkAsync(Ct);
        await Polling.UntilAsync(() => Task.FromResult(logs.Entries.Any(e => e.EventId.Name == "WakeupsNotSubscribed")), "the subscription failed", _within);
        await Task.Delay(_watched, Ct);
        wait.IsCompleted.Should().BeFalse("no subscription means no news from Redis, which is no reason to claim");
        news.SetResult();

        await wait.WaitAsync(_within, Ct);
        logs.Entries.Should().NotContain(e => e.Exception != null && e.Exception.ToString().Contains(SecretScan.CanaryPassword, StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData(StoreCapabilities.None)]
    [InlineData(StoreCapabilities.TransactionalEnqueue | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces)]
    [InlineData(StoreCapabilities.PushNotifications)]
    public async Task Capabilities_AreTheWrappedStoresWithPushNotifications_AndNeedNoRedis(StoreCapabilities wrapped)
    {
        using var closed = ClosedPort.Reserve();
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var store = new RedisNotifyingJobStore(
            inner,
            ownsInner: false,
            RedisConnection.ForNotifications($"127.0.0.1:{closed.Port}"),
            new RedisNotificationOptions(),
            StoreNamespace.Default,
            NullLoggerFactory.Instance);

        script.Answer(nameof(IJobStore.GetCapabilitiesAsync), wrapped);
        var first = await store.GetCapabilitiesAsync(Ct);
        script.Answer(nameof(IJobStore.GetCapabilitiesAsync), wrapped);
        var second = await store.GetCapabilitiesAsync(Ct);

        first.Should().Be(wrapped | StoreCapabilities.PushNotifications);
        second.Should().Be(first, "Redis being out of reach changes nothing the node reads at its start");
    }

    private bool IsScopes(string name) => name.StartsWith(Scope.Stem + "-", StringComparison.Ordinal);

    private RedisNotifyingJobStore Wrap(IJobStore inner, string namespaceName = StoreNamespace.Default) =>
        Scope.Own(new RedisNotifyingJobStore(
            inner,
            ownsInner: false,
            RedisConnection.ForNotifications(Scope.ConnectionString()),
            new RedisNotificationOptions { KeyPrefix = Scope.Prefix },
            namespaceName,
            NullLoggerFactory.Instance));
}
