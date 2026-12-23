using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// A job's concurrency key, rate-limit key and LongRunning flag on the PostgreSQL store, kept as given on every path that
/// creates a job and read back by every claim: a create, one in the application's transaction, a promotion, a
/// continuation, a chain, an occurrence started at once or after waiting, and a requeue.
/// </summary>
public sealed class ThrottleKeyRoundTripStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromHours(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The path a job is created on, and whether it has a concurrency key, a rate-limit key and the LongRunning flag.</summary>
    public static TheoryData<string, bool> Paths
    {
        get
        {
            var paths = new TheoryData<string, bool>();
            foreach (var path in new[] { "create", "create in the application's transaction", "scheduled create", "continuation", "chain", "started occurrence", "waiting occurrence", "requeue" })
            {
                paths.Add(path, true);
                paths.Add(path, false);
            }

            return paths;
        }
    }

    private static NewJob Job(bool throttled, string queue = "default", TimeSpan? delay = null, JobId? parentId = null, int maxAttempts = 5) =>
        throttled
            ? new("PlainJob", "{}", queue, delay: delay, parentId: parentId, maxAttempts: maxAttempts, concurrencyKey: "tenant:é", rateLimitKey: "api:7", isLongRunning: true)
            : new("PlainJob", "{}", queue, delay: delay, parentId: parentId, maxAttempts: maxAttempts);

    [Theory]
    [MemberData(nameof(Paths))]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-112")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task AJobsThrottles_AreKeptOnEveryPathThatCreatesIt_AndReadBackByItsClaim(string path, bool throttled)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var id = await CreateAsync(db, store, occurrences, path, throttled);

        var stored = (await store.GetJobAsync(id, Ct))!;
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", [stored.Queue], ["PlainJob"], _lease), Ct))!;

        claimed.Job.Id.Should().Be(id, $"the {path} job is the only one enqueued in its queue");
        foreach (var job in new[] { stored, claimed.Job, (await store.GetJobAsync(id, Ct))! })
        {
            (job.ConcurrencyKey, job.RateLimitKey, job.IsLongRunning).Should().Be(
                throttled ? ("tenant:é", "api:7", true) : ((string?)null, (string?)null, false), $"the {path} keeps them as given");
        }
    }

    private static async Task<JobId> CreateAsync(TestDatabase db, PostgreSqlJobStore store, PostgresOccurrences occurrences, string path, bool throttled)
    {
        switch (path)
        {
            case "create":
                return (await store.CreateJobAsync(Job(throttled), "client", Ct)).JobId;
            case "create in the application's transaction":
                await using (var app = await db.OpenAsync())
                {
                    await using var transaction = await app.BeginTransactionAsync(Ct);
                    var created = (await store.CreateJobInTransactionAsync(Job(throttled), transaction, "client", Ct)).JobId;
                    await transaction.CommitAsync(Ct);
                    return created;
                }

            case "scheduled create":
                var scheduled = (await store.CreateJobAsync(Job(throttled, delay: TimeSpan.FromHours(1)), "client", Ct)).JobId;
                await db.MoveBackAsync(scheduled, "scheduled_at", 7200);
                (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().Equal(scheduled);
                return scheduled;
            case "continuation":
                var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "parents"), "client", Ct)).JobId;
                var continuation = (await store.CreateContinuationAsync(Job(throttled, parentId: parent), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
                await SucceedAsync(store, "parents");
                return continuation;
            case "chain":
                var steps = await store.CreateChainAsync([Job(throttled, "first"), Job(throttled)], "client", Ct);
                (await store.GetJobAsync(steps[0].JobId, Ct))!.ConcurrencyKey.Should().Be(throttled ? "tenant:é" : null, "the chain's first step keeps them too");
                await SucceedAsync(store, "first");
                return steps[1].JobId;
            case "started occurrence":
                await occurrences.StoreRecurringAsync("sync", OverlapPolicy.Queue);
                return (await store.CreateOccurrenceAsync(new NewOccurrence("sync", Job(throttled, "sync"), OverlapPolicy.Queue), "trigger", Ct)).Job!.Id;
            case "waiting occurrence":
                return await StartLaterAsync(db, store, occurrences, throttled);
            default:
                var dead = (await store.CreateJobAsync(Job(throttled, maxAttempts: 1), "client", Ct)).JobId;
                var run = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct))!;
                await store.EndRunAsync(dead, run.LeaseToken, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                (await store.RequeueJobAsync(dead, "operator", JobState.DeadLettered, Ct))!.Should().NotBeNull();
                return dead;
        }
    }

    private static async Task<JobId> StartLaterAsync(TestDatabase db, PostgreSqlJobStore store, PostgresOccurrences occurrences, bool throttled)
    {
        await occurrences.StoreRecurringAsync("sync", OverlapPolicy.Queue);
        (await store.CreateOccurrenceAsync(new NewOccurrence("sync", new NewJob("PlainJob", "{}", "earlier"), OverlapPolicy.Queue), "trigger", Ct)).Job.Should().NotBeNull();
        var waiting = await store.CreateOccurrenceAsync(new NewOccurrence("sync", Job(throttled, "sync"), OverlapPolicy.Queue), "trigger", Ct);
        waiting.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "the earlier occurrence's job is unfinished");
        (await ThrottleColumnsAsync(db)).Should().Be(throttled ? "tenant:é|api:7|true" : "||false", "a waiting occurrence keeps its job's throttles");

        await SucceedAsync(store, "earlier");
        var started = (await store.StartWaitingOccurrencesAsync(10, "node-b", Ct)).Should().ContainSingle().Which.Job!;
        (await ThrottleColumnsAsync(db)).Should().Be("||", "a started occurrence keeps nothing of its job");
        return started.Id;
    }

    private static Task<string> ThrottleColumnsAsync(TestDatabase db) =>
        db.ScalarAsync<string>(
            "SELECT concat_ws('|', coalesce(concurrency_key, ''), coalesce(rate_limit_key, ''), coalesce(long_running::text, '')) " +
            "FROM bellhop.recurring_occurrences ORDER BY id DESC LIMIT 1");

    private static async Task SucceedAsync(PostgreSqlJobStore store, string queue)
    {
        var run = (await store.ClaimJobAsync(new JobClaim("node-a", [queue], ["PlainJob"], _lease), Ct))!;
        (await store.EndRunAsync(run.Job.Id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
    }
}
