using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// A job's run on the PostgreSQL store: claims, lease renewals, success and failure writes, promotion, lease recovery
/// and the history every change records. Times are the database's own; a test moves a stored time back to let the
/// store's time pass.
/// </summary>
public sealed class JobLifecycleStoreTests(PostgresServer server)
{
    private const string _traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(string node = "runner") => new(node, ["default"], ["PlainJob"], _lease);

    private static NewJob Plain(int maxAttempts = 5) => new("PlainJob", "{}", "default", maxAttempts: maxAttempts);

    private static JobFailure Failure(string message = "it failed") =>
        new("System.InvalidOperationException", message, $"System.InvalidOperationException: {message}\n   at Somewhere()");

    private static Dictionary<string, string> Cursor(string value) => new(StringComparer.Ordinal) { ["cursor"] = value };

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "INV-116")]
    public async Task ClaimedJob_CarriesEveryFieldItWasCreatedWith_AndItsTokenRenewsAndCompletesIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var parent = (await store.CreateJobAsync(new NewJob("Parent", "{}", "other"), "client", Ct)).JobId;
        var id = (await store.CreateJobAsync(
            new NewJob(
                "PlainJob", "{\"To\":\"ada\"}", "default", priority: 4, parentId: parent, traceParent: _traceParent, traceState: "congo=t61rcWkgMzE",
                maxAttempts: 3, retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromTicks(123_456_789)], timeout: TimeSpan.FromMinutes(7)),
            "client",
            Ct)).JobId;

        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;

        var stored = (await store.GetJobAsync(id, Ct))!;
        claimed.Job.Should().BeEquivalentTo(stored, "the claim returns the job as it stored it");
        (stored.Id, stored.Name, stored.Queue, stored.Priority, stored.State, stored.Payload, stored.Attempt, stored.MaxAttempts)
            .Should().Be((id, "PlainJob", "default", 4, JobState.Processing, "{\"To\":\"ada\"}", 1, 3));
        (stored.Timeout, stored.ParentId, stored.TraceParent, stored.TraceState, stored.LeaseOwner, stored.RetryAt)
            .Should().Be((TimeSpan.FromMinutes(7), parent, _traceParent, "congo=t61rcWkgMzE", "runner", (DateTimeOffset?)null));
        stored.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromTicks(123_456_789));
        stored.Parameters.Should().BeEmpty();
        var claim = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (claim.From, claim.To, claim.Reason, claim.Node).Should().Be((JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, "runner"));
        stored.LeaseExpiresAt.Should().Be(claim.At + _lease, "the lease ends a lease duration after the store's time of the claim");

        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().NotBeNull("the claim's token is the job's");
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Succeeded(Cursor("\"done\"")), Ct)).Should().NotBeNull();
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().BeNull("repeating a success changes nothing");

        var done = (await store.GetJobAsync(id, Ct))!;
        (done.State, done.LeaseOwner, done.LeaseExpiresAt, done.Attempt).Should().Be((JobState.Succeeded, (string?)null, (DateTimeOffset?)null, 1));
        done.Parameters.Should().Equal(Cursor("\"done\""));
        (await store.GetJobHistoryAsync(id, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created, "client"),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, "runner"),
            (JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, "runner"));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-117")]
    public async Task FailureWithADelay_MarksTheJobFailed_WithItsFailure_AndPromotionEnqueuesItOnceRetryAtPasses()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        var failure = Failure();

        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(failure, TimeSpan.FromSeconds(10), JobTransitionReason.Failed, Cursor("41")), Ct))
            .Should().NotBeNull();

        var failed = (await store.GetJobAsync(id, Ct))!;
        var marked = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (failed.State, failed.Attempt, failed.LeaseOwner, failed.LeaseExpiresAt).Should().Be((JobState.Failed, 1, (string?)null, (DateTimeOffset?)null));
        failed.RetryAt.Should().Be(marked.At + TimeSpan.FromSeconds(10));
        failed.Parameters.Should().Equal(Cursor("41"));
        (marked.From, marked.To, marked.Reason, marked.Node).Should().Be((JobState.Processing, JobState.Failed, JobTransitionReason.Failed, "runner"));
        marked.Failure.Should().BeEquivalentTo(failure);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a failed job waits for its retryAt");
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().BeEmpty("its retryAt has not passed");

        await db.MoveBackAsync(id, "retry_at", 11);

        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal(id);
        var promoted = (await store.GetJobAsync(id, Ct))!;
        (promoted.State, promoted.RetryAt, promoted.Attempt).Should().Be((JobState.Enqueued, (DateTimeOffset?)null, 1));
        var promotion = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (promotion.From, promotion.To, promotion.Reason, promotion.Node).Should().Be((JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted, "promoter"));
        var again = (await store.ClaimJobAsync(Claim(), Ct))!;
        (again.Job.Id, again.Job.Attempt).Should().Be((id, 2));
        again.Job.Parameters.Should().Equal(Cursor("41"));
        again.LeaseToken.Should().NotBe(claimed.LeaseToken, "a store never issues a token twice");
    }

    [Theory]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "INV-116")]
    [InlineData(JobTransitionReason.AttemptsExhausted)]
    [InlineData(JobTransitionReason.RetryDeclined)]
    [InlineData(JobTransitionReason.PermanentFailure)]
    [InlineData(JobTransitionReason.Timeout)]
    public async Task FailureWithoutADelay_DeadLettersTheJob_WhichPromotionNeverMovesAndNoClaimTakes(JobTransitionReason reason)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;

        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), null, reason), Ct)).Should().NotBeNull();

        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().BeEmpty();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.RetryAt, job.Attempt).Should().Be((JobState.DeadLettered, (DateTimeOffset?)null, 1));
        var marked = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (marked.To, marked.Reason).Should().Be((JobState.DeadLettered, reason));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-117")]
    public async Task CompletionWrites_UnderAnotherToken_ForAJobNotProcessing_OrAnUnknownId_ChangeNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        var unknown = new JobId("0000000000000009999");
        var malformed = new JobId("nobody");

        (await store.EndRunAsync(id, "another-token", "runner", RunOutcome.Failed(Failure(), TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().BeNull();
        (await store.EndRunAsync(id, "another-token", "runner", RunOutcome.Succeeded(), Ct)).Should().BeNull();
        (await store.EndRunAsync(unknown, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().BeNull();
        (await store.EndRunAsync(malformed, claimed.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().BeNull();
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Processing);

        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure("first"), TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure("second"), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().BeNull();
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().BeNull();

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Failed);
        (await store.GetJobHistoryAsync(id, Ct))!.Where(t => t.Failure is not null).Should().ContainSingle().Which.Failure!.Message.Should().Be("first");
        (await store.GetJobAsync(unknown, Ct)).Should().BeNull();
        (await store.GetJobAsync(malformed, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(unknown, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(malformed, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "INV-104")]
    public async Task Renewal_EndsTheLeaseALeaseDurationFromNow_NeverEarlierThanItWas_AndOnlyUnderTheJobsToken()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;

        var longer = await store.RenewLeaseAsync(id, claimed.LeaseToken, TimeSpan.FromHours(1), Ct);
        var shorter = await store.RenewLeaseAsync(id, claimed.LeaseToken, TimeSpan.FromSeconds(1), Ct);

        longer.Should().NotBeNull().And.BeAfter(claimed.Job.LeaseExpiresAt!.Value);
        shorter.Should().Be(longer, "a renewal never moves the lease's end earlier");
        (await store.GetJobAsync(id, Ct))!.LeaseExpiresAt.Should().Be(longer);
        (await store.RenewLeaseAsync(id, "another-token", _lease, Ct)).Should().BeNull();
        (await store.RenewLeaseAsync(new JobId("0000000000000009999"), claimed.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(2, "a renewal records no transition");

        await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Succeeded(), Ct);
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().BeNull("the job is no longer processing");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-117")]
    public async Task ExpiredLease_IsRecovered_AndTheStaleRunCannotRenewSucceedOrFail_AfterTheJobIsClaimedElsewhere()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var stale = (await store.ClaimJobAsync(Claim("lost-node"), Ct))!;
        (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().BeEmpty("the lease lasts");
        await db.MoveBackAsync(id, "lease_expires_at", 120);

        var recovered = await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct);

        recovered.Should().ContainSingle().Which.Should().BeEquivalentTo(await store.GetJobAsync(id, Ct), "it returns the job as it left it");
        (recovered[0].State, recovered[0].Attempt, recovered[0].LeaseOwner, recovered[0].LeaseExpiresAt)
            .Should().Be((JobState.Enqueued, 1, (string?)null, (DateTimeOffset?)null));
        var interrupted = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (interrupted.From, interrupted.To, interrupted.Reason, interrupted.Node, interrupted.Failure)
            .Should().Be((JobState.Processing, JobState.Enqueued, JobTransitionReason.Interrupted, "sweeper", (JobFailure?)null));
        var current = (await store.ClaimJobAsync(Claim("other-node"), Ct))!;
        current.LeaseToken.Should().NotBe(stale.LeaseToken);

        (await store.RenewLeaseAsync(id, stale.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.EndRunAsync(id, stale.LeaseToken, "lost-node", RunOutcome.Succeeded(), Ct)).Should().BeNull();
        (await store.EndRunAsync(id, stale.LeaseToken, "lost-node", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().BeNull();

        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, "other-node", 2));
        (await store.EndRunAsync(id, current.LeaseToken, "other-node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "INV-116")]
    public async Task Recovery_TakesTheLeasesThatEndedFirst_UpToItsCount_DeadLetteringAJobAtItsLastAttempt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await store.CreateJobAsync(Plain(maxAttempts: i == 1 ? 1 : 5), "client", Ct)).JobId);
            await store.ClaimJobAsync(Claim(), Ct);
        }

        await db.MoveBackAsync(ids[0], "lease_expires_at", 100);
        await db.MoveBackAsync(ids[1], "lease_expires_at", 300);
        await db.MoveBackAsync(ids[2], "lease_expires_at", 200);

        (await store.RecoverExpiredLeasesAsync(1, "sweeper", Ct)).Select(j => (j.Id, j.State)).Should().Equal((ids[1], JobState.DeadLettered));
        (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Select(j => j.Id).Should().Equal(ids[2], ids[0]);
        (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().BeEmpty("each job is taken back once");

        (await store.GetJobAsync(ids[3], Ct))!.State.Should().Be(JobState.Processing, "its lease has not ended");
        (await store.GetJobHistoryAsync(ids[1], Ct))![^1].Reason.Should().Be(JobTransitionReason.Interrupted);
        var claimedAgain = new List<JobId>();
        while (await store.ClaimJobAsync(Claim(), Ct) is { } next)
        {
            claimedAgain.Add(next.Job.Id);
        }

        claimedAgain.Should().Equal([ids[2], ids[0]], "a dead-lettered job is never claimed again, and the others wait in the order they were taken back");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-128")]
    public async Task Release_EnqueuesTheJobAtOnceWithTheAttemptTakenBack_AndFencesTheRunThatHeldIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var held = (await store.ClaimJobAsync(Claim("node-a"), Ct))!;
        var waiting = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;

        (await store.EndRunAsync(id, "another-token", "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull();
        (await store.EndRunAsync(new JobId("0000000000000009999"), held.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull();
        (await store.EndRunAsync(id, held.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().NotBeNull();
        (await store.EndRunAsync(id, held.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull("repeating it changes nothing");

        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be((JobState.Enqueued, 0, (string?)null, (DateTimeOffset?)null));
        var shutdown = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (shutdown.From, shutdown.To, shutdown.Reason, shutdown.Node, shutdown.Failure).Should().Be(
            (JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, "node-a", (JobFailure?)null));
        (await store.EndRunAsync(id, held.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().BeNull("the released run is stale");
        (await store.RenewLeaseAsync(id, held.LeaseToken, _lease, Ct)).Should().BeNull();
        var again = (await store.ClaimJobAsync(Claim("node-b"), Ct))!;
        (again.Job.Id, again.Job.Attempt).Should().Be((waiting, 1), "a released job waits behind the jobs of its priority already enqueued");
        (await store.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Attempt.Should().Be(1, "the interrupted attempt was not counted");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-116")]
    public async Task ScheduledJob_IsPromotedOnceItIsDue_RecordingThePromotingNode()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var later = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(2)), "client", Ct)).JobId;
        var sooner = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(1)), "client", Ct)).JobId;

        (await store.GetJobAsync(later, Ct))!.State.Should().Be(JobState.Scheduled);
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().BeEmpty();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a scheduled job is never claimed");
        await db.MoveBackAsync(later, "scheduled_at", 3 * 3600);
        await db.MoveBackAsync(sooner, "scheduled_at", 3 * 3600);

        (await store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal([sooner], "the earliest due job moves first");
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal(later);

        (await store.GetJobHistoryAsync(later, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node)).Should().Equal(
            (null, JobState.Scheduled, JobTransitionReason.Created, "client"),
            (JobState.Scheduled, JobState.Enqueued, JobTransitionReason.Promoted, "promoter"));
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(sooner, "it entered Enqueued first");
    }
}
