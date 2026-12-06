using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// The publishes of Redis notifications, through the store that sends them: writes made while a PUBLISH is in flight are
/// served by one more PUBLISH after it, never by none and never by one each; a store call never waits for its PUBLISH,
/// even on a Redis that does not answer; a failed PUBLISH is logged once per outage, and the first one that succeeds
/// after it once; and disposal does not wait for a PUBLISH that hangs.
/// </summary>
public sealed class RedisWakePublisherTests : IDisposable
{
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(10);

    // How long a PUBLISH that must not come is waited for; one that comes is sent on the thread pool at once.
    private static readonly TimeSpan _quiet = TimeSpan.FromMilliseconds(200);

    private static readonly string _wakeChannel = NotificationCommands.WakeChannel(RedisKeyPrefix.Default);

    private readonly FakePublishes _redis = new();
    private readonly InMemoryJobStore _inner = new(new FakeTimeProvider(ConformanceTime.Start));
    private readonly CapturingLoggerProvider _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WritesWhileAPublishIsInFlight_AreServedByOneMorePublish_AndALaterWriteByAnother()
    {
        await using var store = Wrap(new RedisConnection(_redis.Multiplexer));
        _redis.Hold();
        await CreateAsync(store);
        await UntilAsync(() => _redis.Count(_wakeChannel) == 1, "the first write's PUBLISH is in flight");

        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => CreateAsync(store)));
        await Task.Delay(_quiet, Ct);
        _redis.Count(_wakeChannel).Should().Be(1, "at most one PUBLISH is in flight per channel");
        _redis.Release();

        await UntilAsync(() => _redis.Count(_wakeChannel) == 2, "the writes made meanwhile published once");
        await Task.Delay(_quiet, Ct);
        _redis.Count(_wakeChannel).Should().Be(2, "one more PUBLISH serves every write made while the first was in flight");
        await CreateAsync(store);
        await UntilAsync(() => _redis.Count(_wakeChannel) == 3, "a write made once the channel was idle published");
        (await JobsAsync()).Should().Be(52, "every write reached the store");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task TheLastOfManyConcurrentWrites_IsAlwaysFollowedByAPublish()
    {
        await using var store = Wrap(new RedisConnection(_redis.Multiplexer));

        for (var round = 1; round <= 20; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CreateAsync(store), Ct)));
            var after = _redis.Count(_wakeChannel);
            await CreateAsync(store);
            await UntilAsync(() => _redis.Count(_wakeChannel) > after, $"the last write of round {round} was followed by a PUBLISH");
        }
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task AStoreCall_DoesNotWaitForItsPublish_WhichHangs()
    {
        await using var store = Wrap(new RedisConnection(_redis.Multiplexer));
        _redis.Hold();

        var id = await CreateAsync(store).WaitAsync(_within, Ct);
        await CreateAsync(store).WaitAsync(_within, Ct);

        (await _inner.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "the job is stored whatever becomes of its PUBLISH");
        await UntilAsync(() => _redis.Count(_wakeChannel) == 1, "the first write's PUBLISH is in flight");
        await Task.Delay(_quiet, Ct);
        _redis.Count(_wakeChannel).Should().Be(1, "the first PUBLISH is still in flight, though both calls returned");
        _redis.Release();
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task AStoreCall_DoesNotWaitForARedisThatNeverAnswers_NorDoesTheStoresDisposal()
    {
        using var silent = new SilentServer();
        var store = Wrap(RedisConnection.ForNotifications($"127.0.0.1:{silent.Port},connectTimeout=60000,password={SecretScan.CanaryPassword}"));

        var id = await CreateAsync(store).WaitAsync(_within, Ct);
        await UntilAsync(() => silent.Accepted > 0, "the PUBLISH's connect reached the server, which never answers");
        await CreateAsync(store).WaitAsync(_within, Ct);

        (await _inner.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        await store.DisposeAsync().AsTask().WaitAsync(_within, Ct);
        _logs.Entries.Should().NotContain(e => e.EventId.Id == 4330, "a PUBLISH stopped by the disposal is no outage");
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task AFailedPublish_IsLoggedOncePerOutage_AndTheFirstPublishAfterIt_Once()
    {
        await using var store = Wrap(new RedisConnection(_redis.Multiplexer));
        var failure = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "The test's Redis is down.", null, CommandStatus.Unknown);

        _redis.Fail(failure);
        for (var write = 1; write <= 3; write++)
        {
            await CreateAsync(store);
            await UntilAsync(() => _redis.Count(_wakeChannel) == write, $"write {write} tried its PUBLISH");
        }

        await UntilAsync(() => Logged(4330).Count == 1, "the outage was logged");
        _redis.Fail(null);
        for (var write = 4; write <= 5; write++)
        {
            await CreateAsync(store);
            await UntilAsync(() => _redis.Count(_wakeChannel) == write, $"write {write} published");
        }

        _redis.Fail(failure);
        await CreateAsync(store);
        await UntilAsync(() => Logged(4330).Count == 2, "the second outage was logged");
        await Task.Delay(_quiet, Ct);

        Logged(4330).Should().HaveCount(2, "once per outage, not once per failed PUBLISH");
        var outage = Logged(4330)[0];
        outage.EventId.Name.Should().Be("WakeupNotPublished");
        outage.Level.Should().Be(LogLevel.Warning);
        outage.Exception.Should().BeSameAs(failure);
        Logged(4331).Should().ContainSingle("once, at the first PUBLISH that succeeded after the outage")
            .Which.Should().Match<LogEntry>(e => e.EventId.Name == "WakeupsPublishedAgain" && e.Level == LogLevel.Information);
        _logs.Entries.Select(e => e.EventId.Id).Where(i => i is 4330 or 4331).Should().Equal([4330, 4331, 4330]);
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task AFailingPublish_NeverFailsTheStoreCall()
    {
        await using var store = Wrap(new RedisConnection(_redis.Multiplexer));
        _redis.Fail(new InvalidOperationException("The test's client failed."));

        var id = await CreateAsync(store);
        await UntilAsync(() => Logged(4330).Count == 1, "the failure was logged");

        (await _inner.GetJobAsync(id, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task Disposal_DoesNotWaitForAPublishThatHangs_AndLogsNoOutage()
    {
        var store = Wrap(new RedisConnection(_redis.Multiplexer));
        _redis.Hold();
        await CreateAsync(store);
        await UntilAsync(() => _redis.Count(_wakeChannel) == 1, "the PUBLISH is in flight");

        await store.DisposeAsync().AsTask().WaitAsync(_within, Ct);

        Logged(4330).Should().BeEmpty("a PUBLISH stopped by the disposal is no outage");
        _redis.Release();
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    public async Task ALoggerThatThrows_NeitherStopsLaterPublishes_NorFailsTheDisposal()
    {
        using var logger = new ThrowingLoggerProvider();
        var store = new RedisNotifyingJobStore(
            _inner, ownsInner: false, new RedisConnection(_redis.Multiplexer), new RedisNotificationOptions(), StoreNamespace.Default,
            new LoggerFactory([logger]));
        _redis.Fail(new InvalidOperationException("The test's client failed."));
        await CreateAsync(store);
        await logger.Entered.WaitAsync(_within, Ct);
        _redis.Count(_wakeChannel).Should().Be(1, "the failed PUBLISH was tried, and its log line is being written");

        // Made while the failed PUBLISH's log line is still being written, so the lane is busy and takes it as one more.
        _redis.Fail(null);
        await CreateAsync(store);
        logger.Release();
        await UntilAsync(() => _redis.Count(_wakeChannel) == 2, "the write made while the log line threw published once it had thrown");
        await CreateAsync(store);
        await UntilAsync(() => _redis.Count(_wakeChannel) == 3, "the recovery's log line threw too, and the next write still published");

        await FluentActions.Awaiting(() => store.DisposeAsync().AsTask().WaitAsync(_within, Ct)).Should().NotThrowAsync();
    }

    public void Dispose() => _logs.Dispose();

    private RedisNotifyingJobStore Wrap(RedisConnection connection) =>
        new(_inner, ownsInner: false, connection, new RedisNotificationOptions(), StoreNamespace.Default, new LoggerFactory([_logs]));

    private static async Task<JobId> CreateAsync(IJobStore store) =>
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "node-a", Ct)).JobId;

    private async Task<int> JobsAsync() => (int)(await _inner.GetQueueDepthsAsync(Ct)).GetValueOrDefault("default");

    private List<LogEntry> Logged(int id) => [.. _logs.Entries.Where(e => e.EventId.Id == id)];

    private static Task UntilAsync(Func<bool> condition, string what) => Polling.UntilAsync(() => Task.FromResult(condition()), what, _within);

    /// <summary>
    /// Loggers that are enabled at every level and throw on every line, as a broken logging provider does. The first line
    /// is held until <see cref="Release"/>, so a test can act while it is being written.
    /// </summary>
    private sealed class ThrowingLoggerProvider : ILoggerProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        /// <summary>Completes when the first line is being written.</summary>
        public Task Entered => _entered.Task;

        public void Release() => _released.Set();

        public ILogger CreateLogger(string categoryName) => new ThrowingLogger(this);

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
        }

        private sealed class ThrowingLogger(ThrowingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (provider._entered.TrySetResult())
                {
                    provider._released.Wait(_within);
                }

                throw new InvalidOperationException("The test's logger failed.");
            }
        }
    }
}
