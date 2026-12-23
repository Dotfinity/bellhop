using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// Rate limits on the PostgreSQL store's claim, judged by database time: fixed windows aligned to the Unix epoch and
/// sliding ones, a start recorded at every claim, the latest Limit starts kept, and limits replaced or removed. Time is
/// moved by moving the recorded starts back, never by waiting.
/// </summary>
public sealed class RateLimitStoreTests(PostgresServer server)
{
    private const string _key = "api";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _month = TimeSpan.FromDays(30);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    // The start of the 30-day fixed window holding the database's time now, as the claim works it out.
    private static readonly string _monthWindowStart =
        $"timestamptz 'epoch' + floor(extract(epoch FROM statement_timestamp()) / {_month.TotalSeconds}) * interval '{_month.TotalSeconds} seconds'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], _lease);

    private static NewJob Limited(int priority = 0, string? key = _key, int maxAttempts = 5) =>
        new("PlainJob", "{}", "default", priority, maxAttempts: maxAttempts, rateLimitKey: key);

    private static async Task<JobId> CreateAsync(PostgreSqlJobStore store, NewJob job) => (await store.CreateJobAsync(job, "client", Ct)).JobId;

    private static Task<long> StartsAsync(TestDatabase db, string key = _key) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.throttle_starts WHERE key = '{key}'");

    private static Task MoveStartsBackAsync(TestDatabase db, string interval) =>
        db.ExecuteAsync($"UPDATE bellhop.throttle_starts SET started_at = started_at - interval '{interval}'");

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task AFixedWindow_AdmitsLimitStarts_ThenSkipsTheKeyForTheNextJob_UntilTheNextWindow()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(2, _month, RateLimitWindow.Fixed), Ct);
        await CreateAsync(store, Limited(priority: 10));
        await CreateAsync(store, Limited(priority: 10));
        var third = await CreateAsync(store, Limited(priority: 10));
        var unlimited = await CreateAsync(store, Limited(key: null));

        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(unlimited, "the rate limit is used up for this window, so the job after the third is claimed");
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull();

        var waiting = (await store.GetJobAsync(third, Ct))!;
        (waiting.State, waiting.Attempt, waiting.RetryAt).Should().Be((JobState.Enqueued, 0, (DateTimeOffset?)null), "a job waiting for its rate limit is left as it is");
        (await StartsAsync(db)).Should().Be(2);

        await MoveStartsBackAsync(db, "30 days");

        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(third, "the starts lie in the window before, so the next window admits it");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task AFixedWindow_StartsAtTheMultipleOfItsLengthSinceTheEpoch_SoAStartThereCounts_AndOneJustBeforeDoesNot()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(1, _month, RateLimitWindow.Fixed), Ct);
        await CreateAsync(store, Limited());
        var second = await CreateAsync(store, Limited());
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();

        await db.ExecuteAsync($"UPDATE bellhop.throttle_starts SET started_at = {_monthWindowStart}");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a start at the window's first instant lies in it");

        await db.ExecuteAsync($"UPDATE bellhop.throttle_starts SET started_at = {_monthWindowStart} - interval '1 microsecond'");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(second, "a start a microsecond before the window's first instant lies in the window before");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task ASlidingWindow_IsBlockedByAStartJustInsideItsLength_AndAdmitsWhenTheStartIsJustOutside()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Sliding), Ct);
        await CreateAsync(store, Limited());
        var second = await CreateAsync(store, Limited());
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();

        await db.ExecuteAsync($"UPDATE bellhop.throttle_starts SET started_at = {_monthWindowStart} - interval '1 hour'");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("a start more than the window's length ago lies outside it");
        await CreateAsync(store, Limited());
        await db.ExecuteAsync("DELETE FROM bellhop.throttle_starts");
        await db.ExecuteAsync("INSERT INTO bellhop.throttle_starts (key, started_at) VALUES ('api', statement_timestamp() - interval '1 hour' + interval '5 seconds')");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a start less than the window's length ago lies in the window");

        await db.ExecuteAsync("UPDATE bellhop.throttle_starts SET started_at = statement_timestamp() - interval '1 hour'");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("a start the window's length ago or more lies outside it");
        (await store.GetJobAsync(second, Ct))!.State.Should().Be(JobState.Processing);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task EveryClaimOfARateLimitedJob_RecordsAStart_ARetrysAndALeaseRecoverysIncluded()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(10, _month, RateLimitWindow.Fixed), Ct);
        var job = await CreateAsync(store, Limited());

        var first = (await store.ClaimJobAsync(Claim(), Ct))!;
        (await StartsAsync(db)).Should().Be(1);
        (await store.EndRunAsync(job, first.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        await db.MoveBackAsync(job, "retry_at", 10);
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().Equal(job);
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Attempt.Should().Be(2);
        (await StartsAsync(db)).Should().Be(2, "the retry's claim is a start like the first");

        await db.MoveBackAsync(job, "lease_expires_at", 120);
        (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Select(j => j.Id).Should().Equal(job);
        (await store.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Attempt.Should().Be(3);
        (await StartsAsync(db)).Should().Be(3, "the recovered job's claim is a start too");

        await store.SetRateLimitAsync(_key, new RateLimit(3, _month, RateLimitWindow.Fixed), Ct);
        await CreateAsync(store, Limited());
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("one job's three starts use up a limit of three");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task EachKeyKeepsOnlyItsLatestLimitStarts_PrunedAtEachRecordedStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(2, _month, RateLimitWindow.Fixed), Ct);
        await store.SetRateLimitAsync("other", new RateLimit(5, _month, RateLimitWindow.Fixed), Ct);
        for (var i = 0; i < 5; i++)
        {
            await CreateAsync(store, Limited());
        }

        await CreateAsync(store, Limited(key: "other"));
        await store.ClaimJobAsync(Claim(), Ct);
        await store.ClaimJobAsync(Claim(), Ct);
        await MoveStartsBackAsync(db, "30 days");
        await db.ExecuteAsync("UPDATE bellhop.throttle_starts SET started_at = started_at - interval '1 day' WHERE id = (SELECT min(id) FROM bellhop.throttle_starts)");
        var kept = await db.ScalarAsync<long>("SELECT max(id) FROM bellhop.throttle_starts");

        await store.ClaimJobAsync(Claim(), Ct);

        (await StartsAsync(db)).Should().Be(2);
        (await db.ScalarAsync<long>("SELECT min(id) FROM bellhop.throttle_starts WHERE key = 'api'")).Should().Be(kept, "the oldest start is pruned, the later one kept");

        (await store.ClaimJobAsync(Claim(), Ct))!.Job.RateLimitKey.Should().Be(_key, "one of the two kept starts lies in this window");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts WHERE key = 'api' AND started_at >= now() - interval '1 day'")).Should().Be(2,
            "the two starts of this window are the latest two");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.RateLimitKey.Should().Be("other", "api is used up, other is not");
        (await StartsAsync(db, "other")).Should().Be(1, "each key is pruned on its own");

        await store.SetRateLimitAsync(_key, new RateLimit(1, _month, RateLimitWindow.Fixed), Ct);
        await MoveStartsBackAsync(db, "30 days");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.RateLimitKey.Should().Be(_key);
        (await StartsAsync(db)).Should().Be(1, "the latest Limit at the start decides how many are kept");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task RemovingARateLimit_ForgetsItsStarts_AndOneSetAgainCountsTheStartsFromThenOn()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var limit = new RateLimit(1, _month, RateLimitWindow.Fixed);
        await store.SetRateLimitAsync(_key, limit, Ct);
        for (var i = 0; i < 4; i++)
        {
            await CreateAsync(store, Limited());
        }

        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();

        (await store.SetRateLimitAsync(_key, null, Ct)).Should().BeTrue();
        (await StartsAsync(db)).Should().Be(0, "a removed rate limit's starts are forgotten");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("the key is no longer rate-limited");
        (await StartsAsync(db)).Should().Be(0, "no start is recorded for a key without a rate limit");

        (await store.SetRateLimitAsync(_key, limit, Ct)).Should().BeTrue();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("the limit counts the starts from when it was set, and there were none");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        (await StartsAsync(db)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task ReplacingARateLimit_KeepsItsStarts_StopsNoRunningJob_AndJudgesTheNextClaimByTheNewLimit()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(3, _month, RateLimitWindow.Fixed), Ct);
        for (var i = 0; i < 6; i++)
        {
            await CreateAsync(store, Limited());
        }

        var running = new[] { (await store.ClaimJobAsync(Claim(), Ct))!, (await store.ClaimJobAsync(Claim("node-b"), Ct))! };

        (await store.SetRateLimitAsync(_key, new RateLimit(2, _month, RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        (await StartsAsync(db)).Should().Be(2, "a replaced limit keeps the starts");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("two starts use up the new limit of two, though the old one allowed a third");

        (await store.SetRateLimitAsync(_key, new RateLimit(4, _month, RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("four starts lie in the new window");

        foreach (var job in running)
        {
            (await store.GetJobAsync(job.Job.Id, Ct))!.State.Should().Be(JobState.Processing, "a changed limit stops no running job");
            (await store.EndRunAsync(job.Job.Id, job.LeaseToken, job.Job.LeaseOwner!, RunOutcome.Succeeded(), Ct)).Should().NotBeNull("its claim is untouched");
        }
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task AKeysMaxAndRateLimit_ApplyOnlyToTheJobsWithItAsThatKindOfKey()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(1, _month, RateLimitWindow.Fixed), Ct);
        await store.SetRateLimitAsync("unset", null, Ct);
        for (var i = 0; i < 3; i++)
        {
            await CreateAsync(store, new NewJob("PlainJob", "{}", "default", concurrencyKey: _key));
        }

        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("api is a mutex for jobs whose concurrency key it is; its rate limit is not theirs");
        (await StartsAsync(db)).Should().Be(0, "a claim records a start only for its rate-limit key");

        for (var i = 0; i < 3; i++)
        {
            await CreateAsync(store, Limited(key: "unset", priority: 1));
        }

        for (var i = 0; i < 3; i++)
        {
            (await store.ClaimJobAsync(Claim(), Ct))!.Job.RateLimitKey.Should().Be("unset", "a rate-limit key without a rate limit is not limited, and is not a mutex");
        }

        (await StartsAsync(db, "unset")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task AClaimOfAKeyThatKeepsTenTimesTheStarts_TakesFarLessThanAHundredTimesAsLong_SinceEveryClaimOfAJobWithAKeyWaitsForIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync(_key, new RateLimit(1_000_000, _month, RateLimitWindow.Sliding), Ct);
        await CreateAsync(store, Limited(key: null));
        await store.ClaimJobAsync(Claim("warm"), Ct);

        var few = await MedianClaimAsync(db, store, 500);
        var many = await MedianClaimAsync(db, store, 5000);

        TestContext.Current.TestOutputHelper?.WriteLine($"median claim: {few.TotalMilliseconds:F1} ms at 500 kept starts, {many.TotalMilliseconds:F1} ms at 5,000");
        many.Should().BeLessThan((few * 25) + TimeSpan.FromMilliseconds(100),
            "a claim's cost grows with the starts its key keeps, not with their square: it runs under the limits lock that every claim of a job with a key waits for");
    }

    /// <summary>Tops the key's kept starts up to about <paramref name="kept"/>, then times five claims of its jobs: their median.</summary>
    private static async Task<TimeSpan> MedianClaimAsync(TestDatabase db, PostgreSqlJobStore store, int kept)
    {
        await db.ExecuteAsync(
            $"INSERT INTO bellhop.throttle_starts (key, started_at) SELECT 'api', now() - interval '1 hour' - g * interval '1 second' " +
            $"FROM generate_series(1, {kept} - (SELECT count(*) FROM bellhop.throttle_starts)) AS g");
        var times = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            await CreateAsync(store, Limited());
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }

        (await StartsAsync(db)).Should().BeGreaterThanOrEqualTo(kept, "a limit of a million keeps every start");
        return times.Order().ElementAt(2);
    }
}
