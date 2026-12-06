using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Tests.TestSupport;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// How the store's wake-ups change their subscriptions when a SUBSCRIBE fails, when a claim and the first subscription
/// overlap, and when the store is disposed during the first subscription: every channel ends with one handler or none,
/// and the connection events with one handler each or none.
/// </summary>
public sealed class RedisWakeupsTests : IDisposable
{
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RedisKeys _keys = new(RedisKeyPrefix.Default, "default");
    private readonly FakeSubscriptions _fake = new();
    private readonly CapturingLoggerProvider _logs = new();

    private string Controls => _keys.ControlsChannelName;

    private string Namespace => _keys.NamespaceChannelName;

    private string Mail => _keys.QueueChannelName("mail");

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AFirstSubscriptionThatFailsAfterTheControlsChannel_IsUndone_AndTheNextWaitSubscribesOnce()
    {
        _fake.FailNextSubscribe(Namespace, new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test closed it.", null, CommandStatus.Unknown));
        await using var wakeups = Create();

        var waits = await WaitUntilRetriedAsync(wakeups, Namespace);

        await Task.WhenAll(waits).WaitAsync(_within, Ct);
        _fake.Handlers(Controls).Should().Be(1, "the failed try took its handler off again");
        _fake.Handlers(Namespace).Should().Be(1);
        _fake.ConnectionFailedHandlers.Should().Be(1);
        _fake.ConnectionRestoredHandlers.Should().Be(1);
        NotSubscribedLogs().Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AFirstSubscriptionThatFailsWithAnUnexpectedException_IsLogged_AndTheNextWaitSubscribes()
    {
        _fake.FailNextSubscribe(Controls, new InvalidOperationException("The test's subscriber failed."));
        await using var wakeups = Create();

        var waits = await WaitUntilRetriedAsync(wakeups, Controls);

        await Task.WhenAll(waits).WaitAsync(_within, Ct);
        _fake.Handlers(Controls).Should().Be(1);
        NotSubscribedLogs().Should().ContainSingle().Which.Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    [Trait("Req", "REQ-517")]
    public async Task AFirstSubscriptionThatKeepsFailing_IsLoggedOnce_UntilOneSucceeds_AndTheNextFailureAgain()
    {
        var failure = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "The test's Redis is down.", null, CommandStatus.Unknown);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _fake.FailNextSubscribe(Controls, failure);
        }

        await using var wakeups = Create();

        var waits = await WaitUntilRetriedAsync(wakeups, Controls, subscribes: 4);

        await Task.WhenAll(waits).WaitAsync(_within, Ct);
        NotSubscribedLogs().Should().ContainSingle("a failure is logged once per outage, not at every wait that tries again");
        _fake.FailNextSubscribe(Mail, failure);
        wakeups.Claimed(["mail"]);
        await Polling.UntilAsync(() => Task.FromResult(NotSubscribedLogs().Count == 2), "the failure after a subscription succeeded was logged", _within);
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AQueueWhoseSubscriptionFailed_IsSubscribedByTheNextClaim_AndTheNamespaceIsKeptUntilThen()
    {
        await using var wakeups = Create();
        await wakeups.WaitAsync(Ct).WaitAsync(_within, Ct);
        _fake.FailNextSubscribe(Mail, new RedisTimeoutException(CommandFlags.None, "The test timed it out.", CommandStatus.Sent));

        wakeups.Claimed(["mail"]);
        await Polling.UntilAsync(() => Task.FromResult(NotSubscribedLogs().Count == 1), "the failed subscription was logged", _within);
        await Polling.UntilAsync(
            () =>
            {
                wakeups.Claimed(["mail"]);
                return Task.FromResult(_fake.Handlers(Mail) == 1 && _fake.Handlers(Namespace) == 0);
            },
            "a later claim subscribed to the queue and left the namespace",
            _within);

        var operations = _fake.Operations.ToList();
        operations.Count(o => o == "SUBSCRIBE " + Mail).Should().Be(2);
        operations.IndexOf("UNSUBSCRIBE " + Namespace).Should().BeGreaterThan(
            operations.LastIndexOf("SUBSCRIBE " + Mail), "the namespace's channel woke the node until the queue's was subscribed");
        _fake.Handlers(Controls).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AClaimDuringTheFirstSubscription_EndsWithItsQueueSubscribed_AndTheNamespaceLeft()
    {
        await using var wakeups = Create();
        _fake.OnConnectionFailedAttached = () => wakeups.Claimed(["mail"]);

        await wakeups.WaitAsync(Ct).WaitAsync(_within, Ct);

        await Polling.UntilAsync(
            () => Task.FromResult(_fake.Handlers(Mail) == 1 && _fake.Handlers(Namespace) == 0),
            "the claim's queue was subscribed and the namespace left",
            _within);
        _fake.Handlers(Controls).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task DisposingDuringTheFirstSubscription_WaitsForIt_AndLeavesNothingOnTheApplicationsMultiplexer()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.HoldNextSubscribe(Controls, held.Task);
        var wakeups = Create();
        var waiting = wakeups.WaitAsync(Ct);
        await Polling.UntilAsync(() => Task.FromResult(_fake.Handlers(Controls) == 1), "the first subscription sent its first SUBSCRIBE", _within);

        var disposing = wakeups.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        disposing.IsCompleted.Should().BeFalse("the first subscription is still running");
        held.SetResult();
        await disposing.WaitAsync(_within, Ct);

        _fake.AllHandlers().Should().Be(0);
        _fake.ConnectionFailedHandlers.Should().Be(0);
        _fake.ConnectionRestoredHandlers.Should().Be(0);
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task Disposing_TakesEveryHandlerOffTheApplicationsMultiplexer()
    {
        var wakeups = Create();
        await wakeups.WaitAsync(Ct).WaitAsync(_within, Ct);
        wakeups.Claimed(["mail"]);
        await Polling.UntilAsync(() => Task.FromResult(_fake.Handlers(Mail) == 1), "the claim's queue was subscribed", _within);

        wakeups.Dispose();

        _fake.AllHandlers().Should().Be(0);
        _fake.ConnectionFailedHandlers.Should().Be(0);
        _fake.ConnectionRestoredHandlers.Should().Be(0);
    }

    public void Dispose() => _logs.Dispose();

    private RedisWakeups Create() => new(new RedisConnection(_fake.Multiplexer), _keys, _logs.CreateLogger("Bellhop.Redis"));

    private List<LogEntry> NotSubscribedLogs() => [.. _logs.Entries.Where(e => e.EventId.Id == 4304)];

    /// <summary>
    /// Waits, and waits again until the <paramref name="subscribes"/>th SUBSCRIBE of <paramref name="failing"/>, whose
    /// first ones fail, was sent; returns the waits.
    /// </summary>
    private async Task<List<Task>> WaitUntilRetriedAsync(RedisWakeups wakeups, string failing, int subscribes = 2)
    {
        List<Task> waits = [];
        await Polling.UntilAsync(
            () =>
            {
                if (_fake.Operations.Count(o => o == "SUBSCRIBE " + failing) == subscribes)
                {
                    return Task.FromResult(true);
                }

                waits.Add(wakeups.WaitAsync(Ct));
                return Task.FromResult(false);
            },
            $"a wait subscribed to {failing} again",
            _within);
        return waits;
    }
}
