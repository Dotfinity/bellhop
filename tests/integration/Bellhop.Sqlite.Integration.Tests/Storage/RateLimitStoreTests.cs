using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// Rate limits on the SQLite store's claim, whose windows are worked out in SQL over UTC ticks from the store's clock:
/// a fixed window starts at a whole number of windows since the Unix epoch, before the epoch too, and a sliding one
/// holds the starts later than the window's length ago. The clock is moved to each window's edges a tick at a time.
/// </summary>
public sealed class RateLimitStoreTests
{
    private const string _key = "api";

    private static readonly DateTimeOffset _afterEpoch = new DateTimeOffset(2026, 3, 1, 12, 34, 56, TimeSpan.Zero).AddTicks(7_891_234);

    private static readonly DateTimeOffset _beforeEpoch = new DateTimeOffset(1969, 12, 31, 23, 59, 58, TimeSpan.Zero).AddTicks(1_234_567);

    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    private static readonly JobClaim _claim = new("worker", ["default"], ["PlainJob"], TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    [InlineData(3_600_000L, false)]
    [InlineData(1_500L, false)]
    [InlineData(2_592_000_000L, false)]
    [InlineData(3_600_000L, true)]
    [InlineData(7_000L, true)]
    public async Task AFixedWindow_CountsAStartAtItsFirstTickUntilItsLastTick_AndAdmitsAgainAtTheNextWindowsFirstTick(long windowMilliseconds, bool beforeEpoch)
    {
        var limit = new RateLimit(1, TimeSpan.FromMilliseconds(windowMilliseconds), RateLimitWindow.Fixed);
        var first = limit.WindowStart(beforeEpoch ? _beforeEpoch : _afterEpoch);
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(first);
        var (store, second) = await LimitedStoreAsync(db, clock, limit);

        var opening = await store.ClaimJobAsync(_claim, Ct);
        clock.SetUtcNow(first + limit.Window - _tick);
        var lastTick = await store.ClaimJobAsync(_claim, Ct);
        clock.SetUtcNow(first + limit.Window);
        var nextWindow = await store.ClaimJobAsync(_claim, Ct);

        opening.Should().NotBeNull("the window's first claim is within the limit");
        lastTick.Should().BeNull("the start at the window's first tick still counts at its last tick");
        nextWindow!.Job.Id.Should().Be(second, "the next window starts with no starts in it");
    }

    [Theory]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    [InlineData(3_600_000L)]
    [InlineData(1L)]
    public async Task ASlidingWindow_CountsAStartUntilTheWindowsLengthHasPassed_AndAdmitsOnTheTickItHas(long windowMilliseconds)
    {
        var limit = new RateLimit(1, TimeSpan.FromMilliseconds(windowMilliseconds), RateLimitWindow.Sliding);
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_afterEpoch);
        var (store, second) = await LimitedStoreAsync(db, clock, limit);

        var opening = await store.ClaimJobAsync(_claim, Ct);
        clock.SetUtcNow(_afterEpoch + limit.Window - _tick);
        var justInside = await store.ClaimJobAsync(_claim, Ct);
        clock.SetUtcNow(_afterEpoch + limit.Window);
        var justOutside = await store.ClaimJobAsync(_claim, Ct);

        opening.Should().NotBeNull();
        justInside.Should().BeNull("a start less than the window's length ago lies in the window");
        justOutside!.Job.Id.Should().Be(second, "a start the window's length ago lies outside it");
    }

    // A migrated store with a rate limit of one start on the key and two jobs waiting with it; returns the second job.
    private static async Task<(SqliteJobStore Store, JobId Second)> LimitedStoreAsync(SqliteTestDatabase db, FakeTimeProvider clock, RateLimit limit)
    {
        var store = db.CreateStore(clock: clock);
        await store.MigrateAsync(Ct);
        await store.SetRateLimitAsync(_key, limit, Ct);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", rateLimitKey: _key), "client", Ct);
        var second = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", rateLimitKey: _key), "client", Ct)).JobId;
        return (store, second);
    }
}
