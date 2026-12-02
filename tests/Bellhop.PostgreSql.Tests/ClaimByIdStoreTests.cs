using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using Npgsql;
using static Bellhop.Storage.Conformance.Checks.ClaimByIdThrottleStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// Claiming one given job, which Inline execution does for the job its enqueue just created, on the PostgreSQL store. The
/// throttle cases are shared with the in-memory store, see <see cref="Tests.TestSupport.ClaimByIdThrottleStoreChecks"/>,
/// each on a database of its own; the races and a row another session locked are this store's own.
/// </summary>
public sealed class ClaimByIdStoreTests(PostgresServer server)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RaceDeadline = TimeSpan.FromSeconds(60);

    public static TheoryData<string> EveryControl => new(Controls);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Plain(string queue = "default", int priority = 0) => new("PlainJob", "{}", queue, priority);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_TakesTheGivenJob_PastOlderAndHigherPriorityOnes_AsAClaimWouldTakeIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var older = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var urgent = (await store.CreateJobAsync(Plain(priority: 5), "client", Ct)).JobId;
        var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;

        var claimed = (await store.ClaimJobByIdAsync(given, "inline-node", Lease, Ct)).Claimed!;

        var stored = (await store.GetJobAsync(given, Ct))!;
        claimed.Job.Should().BeEquivalentTo(stored, "the claim returns the job as it stored it");
        (stored.State, stored.Attempt, stored.LeaseOwner).Should().Be((JobState.Processing, 1, "inline-node"));
        var claim = (await store.GetJobHistoryAsync(given, Ct))![^1];
        (claim.From, claim.To, claim.Reason, claim.Node).Should().Be((JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, "inline-node"));
        stored.LeaseExpiresAt.Should().Be(claim.At + Lease);
        (await store.MarkJobSucceededAsync(given, claimed.LeaseToken, "inline-node", null, Ct)).Should().NotBeNull("the token is the claim's");

        var next = new JobClaim("worker", ["default"], ["PlainJob"], Lease);
        (await store.ClaimJobAsync(next, Ct))!.Job.Id.Should().Be(urgent, "the jobs it passed are left waiting in their order");
        var last = (await store.ClaimJobAsync(next, Ct))!;
        last.Job.Id.Should().Be(older);
        last.LeaseToken.Should().NotBe(claimed.LeaseToken, "a store never issues a lease token twice");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_ClaimsNothing_ForAJobThatIsNotEnqueued_OrUnknown()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var scheduled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(1)), "client", Ct)).JobId;
        var processing = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        (await store.ClaimJobByIdAsync(processing, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);

        (await store.ClaimJobByIdAsync(scheduled, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a scheduled job is not due");
        (await store.ClaimJobByIdAsync(processing, "other", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a job has one lease owner at a time");
        (await store.ClaimJobByIdAsync(new JobId("9999999999999999999"), "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (await store.ClaimJobByIdAsync(new JobId("not-an-id"), "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "no id of this store looks like it");
        ((await store.GetJobAsync(scheduled, Ct))!.State, (await store.GetJobAsync(processing, Ct))!.LeaseOwner)
            .Should().Be((JobState.Scheduled, "node"), "nothing changed");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    public async Task ClaimById_IsHeldBack_ByMaintenance_APausedQueue_AndAFullConcurrencyLimit()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
        var second = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;

        await store.SetMaintenanceAsync(true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "nothing is claimed during maintenance");
        await store.SetMaintenanceAsync(false, Ct);

        await store.SetQueuePausedAsync("limited", true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue is paused");
        await store.SetQueuePausedAsync("limited", false, Ct);

        await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        (await store.ClaimJobByIdAsync(second, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue already runs as many jobs as its limit");
        (await store.GetJobAsync(second, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "REQ-161")]
    public async Task ClaimsRacingForOneJob_OrForOneSlotOfALimitedQueue_ClaimOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct);
        for (var round = 0; round < 5; round++)
        {
            var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.ClaimJobByIdAsync(given, $"node-{i}", Lease, Ct), Ct)));
            claims.Should().ContainSingle(c => c.Outcome == JobClaimByIdOutcome.Claimed, $"round {round}: a job has one lease owner at a time");

            var first = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
            var second = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
            var byId = Task.Run(async () => (await store.ClaimJobByIdAsync(first, "inline", Lease, Ct)).Claimed, Ct);
            var next = Task.Run(() => store.ClaimJobAsync(new JobClaim("worker", ["limited"], ["PlainJob"], Lease), Ct), Ct);
            var won = (await Task.WhenAll(byId, next)).Where(c => c != null).ToList();
            won.Should().ContainSingle($"round {round}: the queue's one slot is taken once");
            await store.MarkJobSucceededAsync(won[0]!.Job.Id, won[0]!.LeaseToken, won[0]!.Job.LeaseOwner!, null, Ct);
            var left = won[0]!.Job.Id == first ? second : first;
            var leftover = (await store.ClaimJobByIdAsync(left, "inline", Lease, Ct)).Claimed!;
            await store.MarkJobSucceededAsync(left, leftover.LeaseToken, "inline", null, Ct);
        }
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_RefusesALeasePastTheLatestTime_AndChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;

        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.MaxValue, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.Zero, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.ClaimJobByIdAsync(id, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-134")]
    public Task ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChanges() =>
        RunAsync(ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChangesAsync);

    [Theory]
    [MemberData(nameof(EveryControl))]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public Task TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJob(string control) =>
        RunAsync(s => TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJobAsync(s, control));

    [Theory]
    [MemberData(nameof(EveryControl))]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public Task ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBefore(string control) =>
        RunAsync(s => ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBeforeAsync(s, control));

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public Task AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeld() =>
        RunAsync(AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeldAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-137")]
    public Task AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBack() =>
        RunAsync(AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBackAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public Task AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindow() =>
        RunAsync(AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindowAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-109")]
    public Task AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStart() =>
        RunAsync(AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStartAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-109")]
    public Task AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStart() =>
        RunAsync(AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStartAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-112")]
    public Task ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimit() =>
        RunAsync(ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimitAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-134")]
    public async Task AClaimByIdRacingAWorkersClaim_ForAKeyWithMaxOne_LetsExactlyOneOfThemHoldTheKey_EveryRound()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var inline = await db.CreateMigratedStoreAsync();
        await using var worker = db.CreateStore();
        var claim = new JobClaim("worker", ["default"], ["PlainJob"], Lease);
        var won = (ById: 0, Worker: 0);
        var random = new Random(146);

        await RoundsAsync(60, async round =>
        {
            var first = (await inline.CreateJobAsync(new NewJob("PlainJob", "{}", "default", concurrencyKey: "k"), "client", Ct)).JobId;
            var given = (await inline.CreateJobAsync(new NewJob("PlainJob", "{}", "default", concurrencyKey: "k"), "client", Ct)).JobId;

            var (byId, taken) = await RaceAsync(inline, worker, given, claim, random);

            (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing} AND concurrency_key = 'k'"))
                .Should().Be(1, $"round {round}: one of the two claims holds the key, and its Max is 1");
            if (byId.Outcome == JobClaimByIdOutcome.Claimed)
            {
                taken.Should().BeNull($"round {round}: the claim by id holds the key, so the worker's claim passes over the first job");
                won.ById++;
                await EndAsync(inline, byId.Claimed!, first);
            }
            else
            {
                byId.Outcome.Should().Be(JobClaimByIdOutcome.ConcurrencyKeyHeld, $"round {round}: the worker's claim holds the key");
                taken!.Job.Id.Should().Be(first, $"round {round}");
                won.Worker++;
                await EndAsync(worker, taken, given);
            }
        });

        TestContext.Current.TestOutputHelper?.WriteLine($"the claim by id won {won.ById} rounds, the worker's claim {won.Worker}");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public async Task AClaimByIdRacingAWorkersClaim_ForARatesOneStart_LetsExactlyOneOfThemStart_AndRecordsOneStart_EveryRound()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var inline = await db.CreateMigratedStoreAsync();
        await using var worker = db.CreateStore();
        await inline.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromDays(30), RateLimitWindow.Fixed), Ct);
        var claim = new JobClaim("worker", ["default"], ["PlainJob"], Lease);
        var won = (ById: 0, Worker: 0);
        var random = new Random(146);

        await RoundsAsync(60, async round =>
        {
            await db.ExecuteAsync("DELETE FROM bellhop.throttle_starts");
            var first = (await inline.CreateJobAsync(new NewJob("PlainJob", "{}", "default", rateLimitKey: "api"), "client", Ct)).JobId;
            var given = (await inline.CreateJobAsync(new NewJob("PlainJob", "{}", "default", rateLimitKey: "api"), "client", Ct)).JobId;

            var (byId, taken) = await RaceAsync(inline, worker, given, claim, random);

            (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing} AND rate_limit_key = 'api'"))
                .Should().Be(1, $"round {round}: one of the two claims takes api's one start");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(1, $"round {round}: only the claim that won records a start");
            if (byId.Outcome == JobClaimByIdOutcome.Claimed)
            {
                taken.Should().BeNull($"round {round}: the claim by id took the start, so the worker's claim passes over the first job");
                won.ById++;
                await EndAsync(inline, byId.Claimed!, first);
            }
            else
            {
                byId.Outcome.Should().Be(JobClaimByIdOutcome.RateLimitReached, $"round {round}: the worker's claim took the start");
                taken!.Job.Id.Should().Be(first, $"round {round}");
                won.Worker++;
                await EndAsync(worker, taken, given);
            }
        });

        TestContext.Current.TestOutputHelper?.WriteLine($"the claim by id won {won.ById} rounds, the worker's claim {won.Worker}");
    }

    [Theory]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-146")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJobAnotherSessionHasLocked_AnswersNotEnqueued_WithoutWaiting_AndIsClaimedOnceTheLockIsReleased(bool throttled)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromDays(30), RateLimitWindow.Fixed), Ct);
        var id = (await store.CreateJobAsync(
            throttled ? new NewJob("PlainJob", "{}", "default", concurrencyKey: "k", rateLimitKey: "api") : Plain(), "client", Ct)).JobId;
        await using var session = await db.OpenAsync();
        await using var locking = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(id)} FOR UPDATE", session, locking))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        // The claim gets the lock's timeout: a claim that waited for the row would fail it rather than answer.
        await using var impatient = new PostgreSqlJobStore(
            new NpgsqlConnectionStringBuilder(db.ConnectionString) { Options = "-c lock_timeout=2000" }.ConnectionString,
            new PostgreSqlStoreOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var answer = await impatient.ClaimJobByIdAsync(id, "inline", Lease, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        answer.Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "another session holds the job, and a claim by id does not wait for it");
        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.Attempt).Should().Be((JobState.Enqueued, 0), "nothing changed");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(0, "a refusal records no start");
        await locking.RollbackAsync(Ct);
        (await impatient.ClaimJobByIdAsync(id, "inline", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "the lock is gone");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(throttled ? 1 : 0);
    }

    private async Task RunAsync(Func<ContinuationStore, Task> check)
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await check(s);
    }

    /// <summary>Runs the rounds one after another, failing the test if they are not all done by the deadline.</summary>
    private static async Task RoundsAsync(int rounds, Func<int, Task> round)
    {
        async Task AllAsync()
        {
            for (var i = 0; i < rounds; i++)
            {
                await round(i);
            }
        }

        await AllAsync().WaitAsync(RaceDeadline, Ct);
    }

    /// <summary>
    /// The claim by id and the worker's claim, each on a store of its own, let go at once and then held at random, the
    /// claim by id up to four milliseconds and the worker's up to two: the worker's claim takes longer to reach the
    /// database, so without the jitter the claim by id would win nearly every round.
    /// </summary>
    private static async Task<(JobClaimById ById, ClaimedJob? Taken)> RaceAsync(
        PostgreSqlJobStore inline, PostgreSqlJobStore worker, JobId given, JobClaim claim, Random random)
    {
        var (byIdJitter, workerJitter) = (TimeSpan.FromTicks(random.Next(40_000)), TimeSpan.FromTicks(random.Next(20_000)));
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var byId = Task.Run(
            async () =>
            {
                await go.Task;
                Spin(byIdJitter);
                return await inline.ClaimJobByIdAsync(given, "inline", Lease, Ct);
            },
            Ct);
        var taken = Task.Run(
            async () =>
            {
                await go.Task;
                Spin(workerJitter);
                return await worker.ClaimJobAsync(claim, Ct);
            },
            Ct);
        go.SetResult();
        return (await byId, await taken);
    }

    private static void Spin(TimeSpan time)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < time)
        {
            Thread.SpinWait(10);
        }
    }

    /// <summary>Ends the round: the winner succeeds and the job left waiting is cancelled, so the next round starts clean.</summary>
    private static async Task EndAsync(PostgreSqlJobStore winnersStore, ClaimedJob winner, JobId waiting)
    {
        (await winnersStore.MarkJobSucceededAsync(winner.Job.Id, winner.LeaseToken, winner.Job.LeaseOwner!, null, Ct)).Should().NotBeNull();
        (await winnersStore.CancelJobAsync(waiting, "operator", Ct))!.Changed.Should().BeTrue();
    }
}
