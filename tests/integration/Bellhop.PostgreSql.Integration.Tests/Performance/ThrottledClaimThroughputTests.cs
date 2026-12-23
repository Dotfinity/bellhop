using System.Diagnostics;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// How fast worker slots on separate connection pools claim and succeed jobs with throttle keys on the PostgreSQL store,
/// whose claims take the limits lock one at a time: many distinct keys, one key many may hold, one rate-limited key,
/// one mutex, thousands of rate-limited keys, and jobs without a key behind a deep backlog that a held key blocks.
/// Compare with <see cref="ClaimThroughputTests"/>; the assertions only catch a claim that became unusably slow.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ThrottledClaimThroughputTests(PostgresServer server)
{
    private const int _workers = 8;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, int> Cases => new()
    {
        { "distinct concurrency keys", 2000 },
        { "one concurrency key with Max 8", 2000 },
        { "one rate-limited key keeping 50 starts", 2000 },
        { "one mutex key", 500 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task EightWorkers_ClaimAndSucceedJobsWithThrottleKeys_AtAMeasuredRateAndLatency(string keys, int jobs)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var seeder = await db.CreateMigratedStoreAsync();
        await seeder.SetConcurrencyKeyMaxAsync("hot", keys == "one concurrency key with Max 8" ? 8 : null, Ct);
        await seeder.SetRateLimitAsync("api", new RateLimit(50, TimeSpan.FromMilliseconds(1), RateLimitWindow.Sliding), Ct);
        await Task.WhenAll(Enumerable.Range(0, _workers).Select(w => Task.Run(
            async () =>
            {
                for (var i = w; i < jobs; i += _workers)
                {
                    var job = keys switch
                    {
                        "distinct concurrency keys" => new NewJob("PlainJob", "{}", "default", concurrencyKey: $"tenant:{i % 500}"),
                        "one rate-limited key keeping 50 starts" => new NewJob("PlainJob", "{}", "default", rateLimitKey: "api"),
                        _ => new NewJob("PlainJob", "{}", "default", concurrencyKey: "hot"),
                    };
                    await seeder.CreateJobAsync(job, "client", Ct);
                }
            },
            Ct)));

        var perSecond = await MeasureAsync(db, jobs, $"{jobs} jobs with {keys}");
        perSecond.Should().BeGreaterThan(20, "a claim under the limits lock and a success take well under the 50 ms this allows");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task EightWorkers_ClaimJobsOfThreeThousandKeysThatEachHaveARateLimit_AtAMeasuredRateAndLatency()
    {
        const int Keys = 3000;
        const int Jobs = 2000;
        await using var db = await server.CreateDatabaseAsync();
        await using var seeder = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(
            $"INSERT INTO bellhop.throttles (key, rate_limit, window_ticks, sliding) " +
            $"SELECT 'api:' || g, 100, {RateLimit.MaxWindow.Ticks}, g % 2 = 0 FROM generate_series(1, {Keys}) AS g");
        await SeedAsync(db, $"generate_series(1, {Jobs}) AS g", rateLimitKey: $"'api:' || (1 + g % {Keys})");

        var perSecond = await MeasureAsync(db, Jobs, $"{Jobs} jobs over {Keys} keys that each have a rate limit");

        perSecond.Should().BeGreaterThan(10, "a claim that judges every rate-limited key still takes well under the 100 ms this allows");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(Jobs);
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task EightWorkers_ClaimJobsWithoutAKey_BehindTwentyThousandJobsOfAHeldMutexKey_AtAMeasuredRateAndLatency()
    {
        const int Blocked = 20_000;
        const int Jobs = 500;
        await using var db = await server.CreateDatabaseAsync();
        await using var seeder = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, $"generate_series(1, {Blocked + 1}) AS g", concurrencyKey: "'hot'", priority: 10);
        (await seeder.ClaimJobAsync(new JobClaim("holder", ["default"], ["PlainJob"], _lease), Ct))!.Job.ConcurrencyKey.Should().Be("hot");
        await SeedAsync(db, $"generate_series(1, {Jobs}) AS g");
        await db.ExecuteAsync("ANALYZE bellhop.jobs");

        var perSecond = await MeasureAsync(db, Jobs, $"{Jobs} jobs without a key behind {Blocked} blocked jobs of a held mutex key");

        perSecond.Should().BeGreaterThan(5, "a claim that passes over the blocked backlog still takes well under the 200 ms this allows");
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Enqueued} AND concurrency_key = 'hot'")).Should().Be(Blocked,
            "the blocked jobs wait");
    }

    /// <summary>Inserts one enqueued PlainJob per row of <paramref name="rows"/>, with the keys the SQL expressions give.</summary>
    private static Task SeedAsync(TestDatabase db, string rows, string concurrencyKey = "NULL", string rateLimitKey = "NULL", int priority = 0) =>
        db.ExecuteAsync(
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts,
                retry_delay_ticks, timeout_ticks, concurrency_key, rate_limit_key)
            SELECT 'PlainJob', 'default', {priority}, {(int)JobState.Enqueued}, '{"{}"}', now(), now(), nextval('bellhop.enqueue_order'), 5,
                ARRAY[]::bigint[], {TimeSpan.FromMinutes(5).Ticks}, {concurrencyKey}, {rateLimitKey}
            FROM {rows}
            """);

    /// <summary>
    /// Has <see cref="_workers"/> slots on stores of their own claim and succeed until <paramref name="jobs"/> claims
    /// succeeded, and writes the rate and each claim's latency to the test's output; the claims per second.
    /// </summary>
    private static async Task<double> MeasureAsync(TestDatabase db, int jobs, string what)
    {
        var workers = new List<PostgreSqlJobStore>();
        try
        {
            for (var i = 0; i < _workers; i++)
            {
                var worker = db.CreateStore();
                workers.Add(worker);
                await worker.GetUtcNowAsync(Ct);
            }

            var finished = 0;
            var empty = 0;
            var latencies = new List<double>[_workers];
            var total = Stopwatch.StartNew();
            await Task.WhenAll(workers.Select((worker, w) => Task.Run(
                async () =>
                {
                    latencies[w] = [];
                    var node = $"node-{w % 2}";
                    var claim = new JobClaim(node, ["default"], ["PlainJob"], _lease);
                    while (Volatile.Read(ref finished) < jobs)
                    {
                        var started = Stopwatch.GetTimestamp();
                        if (await worker.ClaimJobAsync(claim, Ct) is not { } job)
                        {
                            Interlocked.Increment(ref empty);
                            continue;
                        }

                        latencies[w].Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        (await worker.EndRunAsync(job.Job.Id, job.LeaseToken, node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                        Interlocked.Increment(ref finished);
                    }
                },
                Ct)));
            total.Stop();

            var all = latencies.SelectMany(l => l).Order().ToArray();
            all.Should().HaveCount(jobs, "every job is claimed once");
            var perSecond = jobs / total.Elapsed.TotalSeconds;
            TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{what}, {_workers} workers: {total.Elapsed.TotalMilliseconds:F0} ms, {perSecond:F0} claims/s, {empty} empty claims, " +
                $"claim latency p50 {Percentile(all, 0.50):F2} ms, p95 {Percentile(all, 0.95):F2} ms, p99 {Percentile(all, 0.99):F2} ms, max {all[^1]:F2} ms"));
            return perSecond;
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.DisposeAsync();
            }
        }
    }

    private static double Percentile(double[] sorted, double fraction) => sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(fraction * sorted.Length) - 1)];
}
