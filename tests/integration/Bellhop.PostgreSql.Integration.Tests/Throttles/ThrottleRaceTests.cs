using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// Throttles under concurrency on the PostgreSQL store: the slots of two nodes, each on a connection pool of its own,
/// claim in loops while their jobs succeed, fail, time out, lose their leases and are released at random, and while
/// operators change the limits. <see cref="ThrottleAudit"/> checks every claim and start as it commits; a monitor
/// session samples the processing jobs beside it.
/// </summary>
public sealed class ThrottleRaceTests(PostgresServer server)
{
    private const string _key = "tenant:7";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int?> Maxes => new((int?)null, 3);

    public static TheoryData<RateLimitWindow, int> Windows => new() { { RateLimitWindow.Fixed, 1000 }, { RateLimitWindow.Sliding, 1500 } };

    private static JobClaim Claim(string node) => new(node, ["default"], ["PlainJob"], _lease);

    [Theory]
    [MemberData(nameof(Maxes))]
    [Trait("Req", "INV-108")]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task SlotsOfTwoNodesClaimingJobsWithOneKey_WhileRunsEndAtRandom_NeverHaveMoreThanMaxProcessingAtAnyClaim(int? max)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await ThrottleAudit.InstallAsync(db);
        await store.SetConcurrencyKeyMaxAsync(_key, max, Ct);
        var random = new Random(108);
        for (var i = 0; i < 140; i++)
        {
            var key = (i % 7) switch { < 4 => _key, < 6 => "tenant:8", _ => null };
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", random.Next(4), maxAttempts: 10, concurrencyKey: key), "client", Ct);
        }

        await using var slots = ClaimingSlots.Create(db, nodes: 2, slotsPerNode: 4, seed: max ?? 1);
        await using var monitor = await KeyMonitor.StartAsync(db);

        // Runs of the key wait until a claim has seen the key at its Max, so the slots reach it however slowly a
        // loaded server claims: left to chance, a run often ends before the next claim of the key commits.
        var atMax = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = await slots.RunAsync(
            Claim,
            async (slot, claimed, ct) =>
            {
                if (claimed.Job.ConcurrencyKey == _key)
                {
                    await atMax.Task.WaitAsync(ct);
                }

                await EndAtRandomAsync(db, slot, claimed, ct);
            },
            async () =>
            {
                if (!atMax.Task.IsCompleted && await db.ScalarAsync<bool>(
                    $"SELECT coalesce(max(holders), 0) >= {max ?? 1} FROM audit.key_claims WHERE key = '{_key}'"))
                {
                    atMax.SetResult();
                }

                return atMax.Task.IsCompleted && await UnfinishedAsync(db) == 0;
            },
            _timeout,
            ct => MaintainAsync(store, ct),
            monitor.SampleAsync);

        finished.Should().BeTrue(atMax.Task.IsCompleted ? "every job ends within the time" : "the key's Max of jobs held it at once within the time");
        var claims = await ThrottleAudit.KeyClaimsAsync(db);
        claims.Where(c => c.Holders > c.Max).Should().BeEmpty("no claim makes more jobs with its key processing than the key's Max");
        claims.Should().HaveCount((int)await ClaimTransitionsAsync(db, "concurrency_key IS NOT NULL"), "the audit saw every claim of a job with a key");
        claims.Where(c => c.Key == _key).Max(c => c.Holders).Should().Be(max ?? 1, "the slots kept the key at its Max");
        monitor.Samples.Should().BeGreaterThan(100);
        monitor.MostProcessing(_key).Should().BeLessThanOrEqualTo(max ?? 1);
        monitor.MostProcessing("tenant:8").Should().Be(1);
        (await ClaimingNodesAsync(db, $"concurrency_key = '{_key}'")).Should().Equal("node-a", "node-b");
        (await ReasonsAsync(db)).Should().Contain(
            [JobTransitionReason.Succeeded, JobTransitionReason.Failed, JobTransitionReason.Timeout, JobTransitionReason.AttemptsExhausted, JobTransitionReason.Interrupted],
            "the runs ended in every way while the slots claimed");
        TestContext.Current.TestOutputHelper?.WriteLine($"{claims.Count} claims of jobs with a key audited, {slots.Claims} claims, {slots.EmptyClaims} empty, {monitor.Samples} samples");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-51")]
    [Trait("Req", "TECH-37")]
    public async Task SlotsOfTwoNodesPollingAQueueThatJobsWithOneKeyKeepArrivingIn_NeverHaveTwoOfThemProcessingAtAnyClaim()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var producer = db.CreateStore();
        await ThrottleAudit.InstallAsync(db);
        var produced = 0;
        await using var slots = ClaimingSlots.Create(db, nodes: 2, slotsPerNode: 4, seed: 51);

        var enough = await slots.RunAsync(
            Claim,
            async (slot, claimed, ct) =>
            {
                await Task.Delay(slot.Random.Next(0, 2), ct);
                (await slot.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, slot.Node, RunOutcome.Succeeded(), ct)).Should().NotBeNull();
            },
            // Until the audit holds enough claims of the key for the empty claims to race many arrivals, however slowly a
            // loaded machine produces and claims; under the gate's load the slots claimed about 6 a second.
            () => db.ScalarAsync<bool>($"SELECT count(*) > 120 FROM audit.key_claims WHERE key = '{_key}'"),
            _timeout,
            async ct =>
            {
                // Mostly an empty queue, so most claims find no job with a key to take the limits lock for just before
                // one arrives.
                await producer.CreateJobAsync(new NewJob("PlainJob", "{}", "default", concurrencyKey: _key), "client", ct);
                Interlocked.Increment(ref produced);
                await Task.Delay(6, ct);
            });

        enough.Should().BeTrue("the slots claimed more than 120 arriving jobs of the key within the time");
        var claims = await ThrottleAudit.KeyClaimsAsync(db);
        claims.Where(c => c.Holders > c.Max).Should().BeEmpty("a claim that took no limits lock claims no job with a key");
        claims.Count.Should().BeGreaterThan(120, "the slots claimed the arriving jobs as they came");
        TestContext.Current.TestOutputHelper?.WriteLine($"{produced} jobs produced, {claims.Count} claimed, {slots.EmptyClaims} empty claims");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task SlotsOfTwoNodesClaimingRateLimitedJobs_NeverStartMoreThanTheLimitInAWindowOfDatabaseTime_RetriesIncluded(RateLimitWindow kind, int windowMs)
    {
        const int Limit = 3;
        var window = TimeSpan.FromMilliseconds(windowMs);
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await ThrottleAudit.InstallAsync(db);
        await store.SetRateLimitAsync("api", new RateLimit(Limit, window, kind), Ct);
        await ThrottledJobs.InsertAsync(db, 8, rateLimitKey: "api", maxAttempts: 100);

        var runFor = TimeSpan.FromSeconds(4.5);
        var stopAt = DateTime.UtcNow + runFor;
        await using var slots = ClaimingSlots.Create(db, nodes: 2, slotsPerNode: 3, seed: windowMs);
        var retried = await slots.RunAsync(
            Claim,
            async (slot, claimed, ct) =>
            {
                var retry = slot.Random.Next(100) < 70;
                (retry
                    ? await slot.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, slot.Node, RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), ct)
                    : await slot.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, slot.Node, RunOutcome.Succeeded(), ct)).Should().NotBeNull();
            },
            // The windows admit only about one start more than the 8 jobs in 4.5 seconds, and fewer on a loaded machine,
            // so the run goes on until a retry has started too.
            async () => DateTime.UtcNow > stopAt && await db.ScalarAsync<bool>(
                $"SELECT count(*) > count(DISTINCT job_id) FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed}"),
            runFor + _timeout,
            ct => MaintainAsync(store, ct));

        retried.Should().BeTrue("a retry was promoted and started again within the time");

        var starts = await ThrottleAudit.StartsAsync(db);
        starts.Where(s => s.InWindow > s.RateLimit).Should().BeEmpty("no start finds the limit used up in its window as it commits");
        var windowUs = windowMs * 1000L;
        (kind == RateLimitWindow.Fixed
                ? ThrottleAudit.OverfullFixedWindows(starts, windowUs, Limit).Select(w => w.Starts)
                : ThrottleAudit.OverfullSlidingWindows(starts, windowUs, Limit).Select(w => w.Starts))
            .Should().BeEmpty($"no {kind} window of {windowMs} ms of database time holds more than {Limit} starts");
        starts.Should().HaveCount((int)await ClaimTransitionsAsync(db, "rate_limit_key IS NOT NULL"), "every claim records a start, a retry's included");
        starts.Count.Should().BeGreaterThanOrEqualTo(Limit * 2, "the windows ended and the next ones admitted more starts");
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed}")
            - await db.ScalarAsync<long>($"SELECT count(DISTINCT job_id) FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed}"))
            .Should().BePositive("retries were promoted and started again");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().BeLessThanOrEqualTo(Limit, "the key keeps only its latest Limit starts");
        (await ClaimingNodesAsync(db, "rate_limit_key IS NOT NULL")).Should().Equal("node-a", "node-b");
        TestContext.Current.TestOutputHelper?.WriteLine($"{starts.Count} starts audited, {slots.Claims} claims, {slots.EmptyClaims} empty");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task AMaxLoweredAndRaisedWhileTwoNodesClaim_JudgesEveryLaterClaimByTheNewMax_AndStopsNoRunningJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var operatorStore = db.CreateStore();
        await ThrottleAudit.InstallAsync(db);
        await store.SetConcurrencyKeyMaxAsync(_key, 2, Ct);
        await ThrottledJobs.InsertAsync(db, 20_000, concurrencyKey: _key);

        int?[] maxes = [1, 4, 2, null, 3];
        var changes = 0;
        var lostRuns = 0;
        var runAtLeast = TimeSpan.FromSeconds(4);
        var stopAt = DateTime.UtcNow + runAtLeast;
        await using var slots = ClaimingSlots.Create(db, nodes: 2, slotsPerNode: 4, seed: 158);
        var ran = await slots.RunAsync(
            Claim,
            async (slot, claimed, ct) =>
            {
                await Task.Delay(slot.Random.Next(10, 40), ct);
                if (await slot.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, slot.Node, RunOutcome.Succeeded(), ct) is null)
                {
                    Interlocked.Increment(ref lostRuns);
                }
            },
            // Until claims were made under several Maxes and a raised one let three hold the key at once, however slowly
            // a loaded server lets the slots claim.
            async () => DateTime.UtcNow > stopAt && await db.ScalarAsync<bool>(
                "SELECT count(DISTINCT max) >= 3 AND coalesce(max(holders), 0) >= 3 FROM audit.key_claims"),
            runAtLeast + _timeout + _timeout,
            async ct =>
            {
                await operatorStore.SetConcurrencyKeyMaxAsync(_key, maxes[changes++ % maxes.Length], ct);
                await Task.Delay(150, ct);
            });

        ran.Should().BeTrue("claims were made under several Maxes, three holding the key at once under a raised one");
        var claims = await ThrottleAudit.KeyClaimsAsync(db);
        claims.Where(c => c.Holders > c.Max).Should().BeEmpty("every claim is judged by the Max set when it is made");
        claims.Select(c => c.Max).Distinct().Should().HaveCountGreaterThanOrEqualTo(3, "claims were made under several Maxes");
        claims.Max(c => c.Holders).Should().BeGreaterThanOrEqualTo(3, "a raised Max admits more holders on the next claims");
        lostRuns.Should().Be(0, "a changed Max cancels, releases or restarts no running job");
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE from_state = {(int)JobState.Processing} AND reason <> {(int)JobTransitionReason.Succeeded}"))
            .Should().Be(0, "every run ended as its handler ended it");
        TestContext.Current.TestOutputHelper?.WriteLine($"{claims.Count} claims under {changes} changes of the Max");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task ARateLimitLoweredAndRaisedWhileTwoNodesClaim_JudgesEveryLaterStartByTheNewLimit()
    {
        var window = TimeSpan.FromSeconds(1);
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var operatorStore = db.CreateStore();
        await ThrottleAudit.InstallAsync(db);
        await store.SetRateLimitAsync("api", new RateLimit(2, window, RateLimitWindow.Fixed), Ct);
        await ThrottledJobs.InsertAsync(db, 200, rateLimitKey: "api");

        int[] limits = [1, 5, 2, 4, 3];
        var changes = 0;
        var runFor = TimeSpan.FromSeconds(5);
        var stopAt = DateTime.UtcNow + runFor;
        await using var slots = ClaimingSlots.Create(db, nodes: 2, slotsPerNode: 3, seed: 1580);
        await slots.RunAsync(
            Claim,
            async (slot, claimed, ct) =>
                (await slot.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, slot.Node, RunOutcome.Succeeded(), ct)).Should().NotBeNull("a changed rate limit stops no running job"),
            () => Task.FromResult(DateTime.UtcNow > stopAt),
            runFor + _timeout,
            async ct =>
            {
                await operatorStore.SetRateLimitAsync("api", new RateLimit(limits[changes++ % limits.Length], window, RateLimitWindow.Fixed), ct);
                await Task.Delay(330, ct);
            });

        var starts = await ThrottleAudit.StartsAsync(db);
        starts.Where(s => s.InWindow > s.RateLimit).Should().BeEmpty("every start is judged by the rate limit set when it is made, counting the window's starts before it");
        starts.Select(s => s.RateLimit).Distinct().Should().HaveCountGreaterThanOrEqualTo(3, "starts were made under several limits");
        starts.Should().HaveCount((int)await ClaimTransitionsAsync(db, "rate_limit_key IS NOT NULL"));
        TestContext.Current.TestOutputHelper?.WriteLine($"{starts.Count} starts under {changes} changes of the rate limit");
    }

    /// <summary>Ends the run as a node would at random: a success, a failure or a timeout with a retry, a lost lease, a release or a dead letter.</summary>
    private static async Task EndAtRandomAsync(TestDatabase db, ClaimingSlot slot, ClaimedJob claimed, CancellationToken ct)
    {
        var (id, token, node, store) = (claimed.Job.Id, claimed.LeaseToken, slot.Node, slot.Store);
        await Task.Delay(slot.Random.Next(0, 6), ct);
        switch (slot.Random.Next(100))
        {
            case < 40:
                await store.EndRunAsync(id, token, node, RunOutcome.Succeeded(), ct);
                break;
            case < 60:
                await store.EndRunAsync(id, token, node, RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), ct);
                break;
            case < 70:
                await store.EndRunAsync(id, token, node, RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Timeout), ct);
                break;
            case < 82:
                // The lease runs out while the handler goes on; lease recovery takes the job back, or the handler's end
                // comes first.
                await db.ExecuteAsync($"UPDATE bellhop.jobs SET lease_expires_at = now() - interval '1 second' WHERE id = {PostgresJobs.Number(id)} AND lease_token = '{token}'");
                await Task.Delay(slot.Random.Next(0, 10), ct);
                await store.EndRunAsync(id, token, node, RunOutcome.Succeeded(), ct);
                break;
            case < 92:
                await store.EndRunAsync(id, token, node, RunOutcome.HandedBack, ct);
                break;
            default:
                await store.EndRunAsync(id, token, node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), ct);
                break;
        }
    }

    /// <summary>A pass of promotion and lease recovery, as the worker duties of some node run them.</summary>
    private static async Task MaintainAsync(PostgreSqlJobStore store, CancellationToken ct)
    {
        await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "maintainer", ct);
        await store.RecoverExpiredLeasesAsync(100, "maintainer", ct);
        await Task.Delay(5, ct);
    }

    private static Task<long> UnfinishedAsync(TestDatabase db) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.DeadLettered})");

    private static Task<long> ClaimTransitionsAsync(TestDatabase db, string jobCondition) =>
        db.ScalarAsync<long>(
            $"SELECT count(*) FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id WHERE t.reason = {(int)JobTransitionReason.Claimed} AND j.{jobCondition}");

    private static async Task<IReadOnlyList<string>> ClaimingNodesAsync(TestDatabase db, string jobCondition)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT DISTINCT t.node FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id WHERE t.reason = {(int)JobTransitionReason.Claimed} AND j.{jobCondition} ORDER BY 1",
            connection);
        var nodes = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            nodes.Add(reader.GetString(0));
        }

        return nodes;
    }

    private static async Task<IReadOnlyList<JobTransitionReason>> ReasonsAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT DISTINCT reason FROM bellhop.job_transitions", connection);
        var reasons = new List<JobTransitionReason>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            reasons.Add((JobTransitionReason)reader.GetInt32(0));
        }

        return reasons;
    }

    /// <summary>A session of its own that reads, over and over, how many jobs of each concurrency key are processing.</summary>
    private sealed class KeyMonitor : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly ConcurrentDictionary<string, long> _most = new(StringComparer.Ordinal);
        private int _samples;

        private KeyMonitor(NpgsqlConnection connection) => _connection = connection;

        public int Samples => Volatile.Read(ref _samples);

        public static async Task<KeyMonitor> StartAsync(TestDatabase db) => new(await db.OpenAsync());

        public long MostProcessing(string key) => _most.GetValueOrDefault(key);

        public async Task SampleAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT concurrency_key, count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing} AND concurrency_key IS NOT NULL GROUP BY concurrency_key",
                _connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var (key, count) = (reader.GetString(0), reader.GetInt64(1));
                _most.AddOrUpdate(key, count, (_, most) => Math.Max(most, count));
            }

            Interlocked.Increment(ref _samples);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
