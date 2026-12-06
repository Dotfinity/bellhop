using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// The throttle settings on the PostgreSQL store: what each write answers, what the read shows and in which order, the
/// arguments refused, a row only while something is set, and which changes wake the waiting nodes.
/// </summary>
public sealed class ThrottleSettingsStoreTests(PostgresServer server)
{
    private static readonly RateLimit _tenPerMinute = new(10, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> InvalidKeys => new("", " ", " k", "k ", "k\u0001ey", "k\tey", new string('k', NewJob.MaxThrottleKeyLength + 1));

    /// <summary>
    /// A key's settings before a write, the write, and whether it may admit claims the settings before refused. A rate
    /// limit is written as its limit, its window in milliseconds and its kind (see <see cref="Limit"/>).
    /// </summary>
    public static TheoryData<string, int?, string?, int?, string?, bool> Changes => new()
    {
        { "a Max set on a key without one", null, null, 2, null, true },
        { "a Max raised", 2, null, 3, null, true },
        { "a Max lowered", 3, null, 2, null, false },
        { "a Max of 1 set on a key without one", null, null, 1, null, false },
        { "a Max removed", 2, null, null, null, false },
        { "a Max of 1 removed", 1, null, null, null, false },
        { "a Max of 3 removed beside a rate limit", 3, "10 60000 Fixed", null, "10 60000 Fixed", false },
        { "a rate limit set on a key without one", null, null, null, "10 60000 Fixed", false },
        { "a rate limit removed", null, "10 60000 Fixed", null, null, true },
        { "a rate limit raised", null, "10 60000 Fixed", null, "11 60000 Fixed", true },
        { "a rate limit's window shortened", null, "10 60000 Fixed", null, "10 59000 Fixed", true },
        { "a rate limit's window kind changed", null, "10 60000 Fixed", null, "10 60000 Sliding", true },
        { "a rate limit lowered", null, "10 60000 Fixed", null, "9 60000 Fixed", false },
        { "a rate limit's window lengthened", null, "10 60000 Fixed", null, "10 120000 Fixed", false },
        { "a Max raised beside a rate limit", 1, "10 60000 Fixed", 2, "10 60000 Fixed", true },
        { "a Max lowered beside a rate limit", 2, "10 60000 Fixed", 1, "10 60000 Fixed", false },
    };

    private static RateLimit? Limit(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var parts = text.Split(' ');
        return new RateLimit(
            int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromMilliseconds(int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)),
            Enum.Parse<RateLimitWindow>(parts[2]));
    }

    private static Task<long> RowsAsync(TestDatabase db) => db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttles");

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task SettingAMax_AnswersWhetherItChanged_AndTheKeyHasSettingsOnlyWhileOneIsSet()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = db.CreateStore();

        (await store.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct)).Should().BeFalse("the key had no Max");
        (await store.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct)).Should().BeTrue();
        (await other.SetConcurrencyKeyMaxAsync("tenant:7", 3, Ct)).Should().BeFalse("it already was 3, for every node");
        (await other.GetThrottlesAsync(Ct)).Should().BeEquivalentTo([new ThrottleSettings { Key = "tenant:7", ConcurrencyKeyMax = 3 }]);

        (await store.SetConcurrencyKeyMaxAsync("tenant:7", 1, Ct)).Should().BeTrue();
        (await store.GetThrottlesAsync(Ct)).Should().BeEquivalentTo([new ThrottleSettings { Key = "tenant:7", ConcurrencyKeyMax = 1 }]);

        (await store.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct)).Should().BeTrue();
        (await store.SetConcurrencyKeyMaxAsync("tenant:7", null, Ct)).Should().BeFalse();
        (await store.GetThrottlesAsync(Ct)).Should().BeEmpty();
        (await RowsAsync(db)).Should().Be(0, "a key with nothing set keeps no row");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task SettingARateLimit_AnswersWhetherItChanged_AndKeepsTheKeysMaxBesideIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var sliding = new RateLimit(5, TimeSpan.FromMilliseconds(1500), RateLimitWindow.Sliding);

        (await store.SetRateLimitAsync("api", null, Ct)).Should().BeFalse();
        (await store.SetRateLimitAsync("api", _tenPerMinute, Ct)).Should().BeTrue();
        (await store.SetRateLimitAsync("api", new RateLimit(10, TimeSpan.FromSeconds(60), RateLimitWindow.Fixed), Ct)).Should().BeFalse("an equal limit is no change");
        (await store.SetConcurrencyKeyMaxAsync("api", 4, Ct)).Should().BeTrue();
        (await store.SetRateLimitAsync("api", sliding, Ct)).Should().BeTrue();

        (await store.GetThrottlesAsync(Ct)).Should().BeEquivalentTo([new ThrottleSettings { Key = "api", ConcurrencyKeyMax = 4, RateLimit = sliding }]);
        var read = (await store.GetThrottlesAsync(Ct)).Single().RateLimit!;
        (read.Limit, read.Window, read.Kind).Should().Be((5, TimeSpan.FromMilliseconds(1500), RateLimitWindow.Sliding));

        (await store.SetConcurrencyKeyMaxAsync("api", null, Ct)).Should().BeTrue();
        (await store.GetThrottlesAsync(Ct)).Should().BeEquivalentTo([new ThrottleSettings { Key = "api", RateLimit = sliding }], "removing the Max keeps the rate limit");
        (await store.SetRateLimitAsync("api", null, Ct)).Should().BeTrue();
        (await store.GetThrottlesAsync(Ct)).Should().BeEmpty();
        (await RowsAsync(db)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task TheSettings_AreReadInOrdinalOrderOfTheirKeys()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        string[] keys = ["b", "", "B", "\U0001F600", "a", "é", "a:1", "A"];
        foreach (var key in keys)
        {
            await store.SetConcurrencyKeyMaxAsync(key, 2, Ct);
        }

        (await store.GetThrottlesAsync(Ct)).Select(s => s.Key).Should().Equal(keys.Order(StringComparer.Ordinal),
            "ordinal order compares UTF-16 code units, so a surrogate pair comes before U+E000");
    }

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task AKeyNoStoreCanKeep_IsRefused_AndNothingIsStored(string key)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await FluentActions.Awaiting(() => store.SetConcurrencyKeyMaxAsync(key, 2, Ct)).Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(key));
        await FluentActions.Awaiting(() => store.SetRateLimitAsync(key, _tenPerMinute, Ct)).Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(key));

        (await RowsAsync(db)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task ANullKey_AMaxBelowOne_OrACancelledCall_IsRefused_AndALongestKeyIsKept()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.SetConcurrencyKeyMaxAsync(null!, 2, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.SetRateLimitAsync(null!, _tenPerMinute, Ct)).Should().ThrowAsync<ArgumentNullException>();
        (await FluentActions.Awaiting(() => store.SetConcurrencyKeyMaxAsync("k", 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>())
            .WithParameterName("max");
        await FluentActions.Awaiting(() => store.SetConcurrencyKeyMaxAsync("k", -1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.SetConcurrencyKeyMaxAsync("k", 2, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.SetRateLimitAsync("k", _tenPerMinute, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetThrottlesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await RowsAsync(db)).Should().Be(0);

        var longest = new string('k', NewJob.MaxThrottleKeyLength - 1) + "é";
        (await store.SetConcurrencyKeyMaxAsync(longest, int.MaxValue, Ct)).Should().BeTrue();
        (await store.GetThrottlesAsync(Ct)).Should().BeEquivalentTo([new ThrottleSettings { Key = longest, ConcurrencyKeyMax = int.MaxValue }]);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-37")]
    public async Task AChangeThatMayAdmitMoreClaims_WakesTheWaitingNodes_AndOneThatCannotDoesNot(
        string change, int? maxBefore, string? limitBefore, int? maxAfter, string? limitAfter, bool notifies)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetConcurrencyKeyMaxAsync("k", maxBefore, Ct);
        await store.SetRateLimitAsync("k", Limit(limitBefore), Ct);
        await using var channel = await ChannelListener.StartAsync(db);
        await channel.NotificationsSinceLastReadAsync();

        var changed = (await store.SetConcurrencyKeyMaxAsync("k", maxAfter, Ct)) | (await store.SetRateLimitAsync("k", Limit(limitAfter), Ct));

        changed.Should().BeTrue();
        var notifications = await channel.NotificationsSinceLastReadAsync();
        if (notifies)
        {
            notifications.Should().BeGreaterThan(0, $"{change} may admit a claim it refused");
        }
        else
        {
            notifications.Should().Be(0, $"{change} admits no claim it refused");
        }
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-37")]
    public async Task AWriteThatChangesNothing_DoesNotNotify()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetConcurrencyKeyMaxAsync("k", 2, Ct);
        await store.SetRateLimitAsync("k", _tenPerMinute, Ct);
        await using var channel = await ChannelListener.StartAsync(db);
        await channel.NotificationsSinceLastReadAsync();

        (await store.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().BeFalse();
        (await store.SetRateLimitAsync("k", _tenPerMinute, Ct)).Should().BeFalse();
        (await store.SetConcurrencyKeyMaxAsync("none", null, Ct)).Should().BeFalse();

        (await channel.NotificationsSinceLastReadAsync()).Should().Be(0);
    }
}
