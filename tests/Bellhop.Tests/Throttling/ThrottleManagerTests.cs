using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Throttling;

/// <summary>Changing concurrency key Maxes and rate limits at runtime through <see cref="IThrottleManager"/>.</summary>
public sealed class ThrottleManagerTests
{
    private static readonly RateLimit _perMinute = new(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task EachChange_AnswersTrue_AndTheSameChangeAgainAnswersFalse()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var throttles = Throttles(node);

        (await throttles.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct)).Should().BeTrue();
        (await throttles.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct)).Should().BeFalse();
        (await throttles.SetRateLimitAsync("api", _perMinute, Ct)).Should().BeTrue();
        (await throttles.SetRateLimitAsync("api", new RateLimit(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed), Ct)).Should().BeFalse();
        (await throttles.SetRateLimitAsync("api", null, Ct)).Should().BeTrue();
        (await throttles.SetRateLimitAsync("api", null, Ct)).Should().BeFalse();
        (await throttles.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct)).Should().BeTrue();
        (await throttles.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task TheSettings_AreReadOrderedByKey_FromTheStoreEveryNodeShares()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var one = await JobNode.StartAsync(store);
        await using var other = await JobNode.StartAsync(store);

        await Throttles(one).SetConcurrencyKeyMaxAsync("tenant:8", 2, Ct);
        await Throttles(one).SetRateLimitAsync("api", _perMinute, Ct);
        await Throttles(other).SetConcurrencyKeyMaxAsync("api", 4, Ct);
        await Throttles(other).SetConcurrencyKeyMaxAsync("Tenant:7", 1, Ct);

        (await Throttles(other).GetThrottlesAsync(Ct)).Select(s => (s.Key, s.ConcurrencyKeyMax, s.RateLimit)).Should().Equal(
            ("Tenant:7", 1, null), ("api", 4, _perMinute), ("tenant:8", 2, null));
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task EveryChange_IsLoggedWithItsEventId_AndAnUnchangedCallOnlyAtDebug()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var throttles = Throttles(node);

        await throttles.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct);
        await throttles.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct);
        await throttles.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct);
        await throttles.SetRateLimitAsync("api", _perMinute, Ct);
        await throttles.SetRateLimitAsync("api", _perMinute, Ct);
        await throttles.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromSeconds(1.5), RateLimitWindow.Sliding), Ct);
        await throttles.SetRateLimitAsync("api", null, Ct);

        var entries = node.Logs.Entries.Where(e => e.EventId.Id is >= 2210 and <= 2219).ToList();
        entries.Select(e => (e.EventId.Id, e.EventId.Name, e.Level)).Should().Equal(
            (2210, "ConcurrencyKeyMaxSet", LogLevel.Information),
            (2212, "ThrottleUnchanged", LogLevel.Debug),
            (2210, "ConcurrencyKeyMaxSet", LogLevel.Information),
            (2211, "RateLimitSet", LogLevel.Information),
            (2212, "ThrottleUnchanged", LogLevel.Debug),
            (2211, "RateLimitSet", LogLevel.Information),
            (2211, "RateLimitSet", LogLevel.Information));
        entries.Select(e => e.Value("Key")).Should().Equal("tenant:7", "tenant:7", "tenant:7", "api", "api", "api", "api");
        node.Logged("ConcurrencyKeyMaxSet").Select(e => e.Value("Max")).Should().Equal("3", "1 (none set)");
        node.Logged("RateLimitSet").Select(e => e.Value("RateLimit")).Should().Equal(
            "10 starts per 00:01:00 (fixed windows)", "1 start per 00:00:01.5000000 (sliding windows)", "none");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task InvalidArguments_AreRefusedBeforeTheStore_WithoutQuotingAKeyThatMayHoldControlCharacters()
    {
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store);
        var throttles = Throttles(node);

        await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync(null!, 1, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => throttles.SetRateLimitAsync(null!, _perMinute, Ct)).Should().ThrowAsync<ArgumentNullException>();
        foreach (var key in new[] { "", " ", " padded", "padded ", "bad\u0001key", "bad\nkey", new string('k', NewJob.MaxThrottleKeyLength + 1) })
        {
            (await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync(key, 1, Ct)).Should().ThrowAsync<ArgumentException>())
                .Which.ParamName.Should().Be("key");
            var refused = (await FluentActions.Awaiting(() => throttles.SetRateLimitAsync(key, _perMinute, Ct)).Should().ThrowAsync<ArgumentException>()).Which;
            refused.ParamName.Should().Be("key");
            if (key.Length > 1)
            {
                refused.Message.Should().NotContain(key.Trim(), "the key is not echoed");
            }
        }

        await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync("k", 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync("k", -3, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new RateLimit(0, TimeSpan.FromSeconds(1), RateLimitWindow.Fixed)).Should().Throw<ArgumentOutOfRangeException>();

        (await throttles.GetThrottlesAsync(Ct)).Should().BeEmpty("nothing reached the store");
        node.Logged("ThrottleChangeFailed").Should().BeEmpty("a refused argument is the caller's mistake, not a store failure");
        (await throttles.SetConcurrencyKeyMaxAsync(new string('k', NewJob.MaxThrottleKeyLength), 1, Ct)).Should().BeTrue();
        (await throttles.SetConcurrencyKeyMaxAsync("no-job-uses-this-yet", 2, Ct)).Should().BeTrue("a key needs no job to have a Max");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task AFailedStoreCall_IsLoggedWithTheExceptionAndThrown_AndRepeatingItIsSafe()
    {
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store);
        var throttles = Throttles(node);
        store.ControlFailure = new TimeoutException("the store did not answer");

        await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync("tenant:7", 2, Ct)).Should().ThrowAsync<TimeoutException>();
        await FluentActions.Awaiting(() => throttles.SetRateLimitAsync("api", _perMinute, Ct)).Should().ThrowAsync<TimeoutException>();
        await FluentActions.Awaiting(() => throttles.GetThrottlesAsync(Ct)).Should().ThrowAsync<TimeoutException>();

        var failures = node.Logs.Entries.Where(e => e.EventId.Id == 2213).ToList();
        failures.Select(e => (e.EventId.Name, e.Level, e.Exception, e.Value("Action"))).Should().Equal(
            ("ThrottleChangeFailed", LogLevel.Error, store.ControlFailure, "set the Max of concurrency key \"tenant:7\" to 2"),
            ("ThrottleChangeFailed", LogLevel.Error, store.ControlFailure, "set the rate limit of rate-limit key \"api\" to 10 starts per 00:01:00 (fixed windows)"),
            ("ThrottleChangeFailed", LogLevel.Error, store.ControlFailure, "read the throttle settings"));
        node.Logged("ConcurrencyKeyMaxSet").Should().BeEmpty();
        node.Logged("RateLimitSet").Should().BeEmpty();

        store.ControlFailure = null;
        (await throttles.SetConcurrencyKeyMaxAsync("tenant:7", 2, Ct)).Should().BeFalse("the lost call had made the change");
        (await throttles.SetRateLimitAsync("api", _perMinute, Ct)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task ACancelledCall_ThrowsWithoutLoggingAFailure()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var throttles = Throttles(node);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync("k", 2, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => throttles.SetRateLimitAsync("k", _perMinute, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => throttles.GetThrottlesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        node.Logged("ThrottleChangeFailed").Should().BeEmpty();
        (await throttles.GetThrottlesAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task TheThrottleManager_ComesWithTheClientAndTheWorker_AndWorksOnlyOnceTheNodeRuns()
    {
        var node = JobNode.Create(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)), worker: true, claims: false);
        try
        {
            var throttles = Throttles(node);
            await FluentActions.Awaiting(() => throttles.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().ThrowAsync<InvalidOperationException>();
            await FluentActions.Awaiting(() => throttles.SetRateLimitAsync("k", _perMinute, Ct)).Should().ThrowAsync<InvalidOperationException>();
            await FluentActions.Awaiting(() => throttles.GetThrottlesAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();
            await node.Host.StartAsync(Ct);
            (await throttles.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().BeTrue();
        }
        finally
        {
            await node.DisposeAsync();
        }

        await using var client = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        client.Host.Services.GetService<IThrottleManager>().Should().NotBeNull();
    }

    private static IThrottleManager Throttles(JobNode node) => node.Host.Services.GetRequiredService<IThrottleManager>();
}
