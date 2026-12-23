using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The store handing back a job whose node is shutting down: the job is enqueued again at once with the attempt taken
/// back, and the run that held it is fenced from then on.
/// </summary>
public sealed class ReleaseStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "SCN-115")]
    public async Task Release_OfAHeldJob_EnqueuesItAgainWithTheAttemptTakenBack_AndRecordsShutdownByTheReleasingNode()
    {
        var (store, clock, id, a) = await ClaimedAsync();
        clock.Now = ConformanceTime.Start.AddSeconds(31);

        var released = await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.HandedBack, Ct) is not null;

        released.Should().BeTrue();
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be((JobState.Enqueued, 0, (string?)null, (DateTimeOffset?)null));
        var shutdown = store.History(id)[^1];
        (shutdown.From, shutdown.To, shutdown.Reason, shutdown.Node, shutdown.At, shutdown.Failure).Should().Be(
            (JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, "node-a", clock.Now, (JobFailure?)null));

        var b = await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct);

        b.Should().NotBeNull("the job can be claimed at once, though node A's lease would not have ended yet");
        (b!.Job.Id, b.Job.Attempt, b.Job.LeaseOwner).Should().Be((id, 1, "node-b"), "the interrupted attempt was not counted");
        clock.Now.Should().BeBefore(a.Job.LeaseExpiresAt!.Value);
    }

    [Theory]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-133")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Release_AtTheLastAttempt_StillTakesTheAttemptBack_AndEnqueuesTheJob_NotDeadLettered(int maxAttempts)
    {
        var (store, clock, id, claimed) = await ClaimedAsync(maxAttempts);
        for (var attempt = 1; attempt < maxAttempts; attempt++)
        {
            clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
            await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct))!;
        }

        claimed.Job.Attempt.Should().Be(maxAttempts);

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().NotBeNull();

        var job = store.Job(id);
        (job.State, job.Attempt).Should().Be((JobState.Enqueued, maxAttempts - 1));
        var again = await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct);
        again!.Job.Attempt.Should().Be(maxAttempts, "the last attempt runs again in full");
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-128")]
    public async Task Release_UnderAnotherToken_OrOfAJobNoLongerProcessing_OrUnknown_IsRefused_AndChangesNothing()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        var before = Shape(store, id);

        (await store.EndRunAsync(id, "not-the-token", "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull();
        (await store.EndRunAsync(new JobId("unknown"), claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull();
        Shape(store, id).Should().Be(before);

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var succeeded = Shape(store, id);
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull("a succeeded job is not processing");
        Shape(store, id).Should().Be(succeeded);
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    public async Task ReleaseRepeated_AfterItWasApplied_IsRefused_AndChangesNothing()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().NotBeNull();
        var released = Shape(store, id);

        var again = await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct) is not null;

        again.Should().BeFalse("a call whose answer was lost may be repeated");
        Shape(store, id).Should().Be(released);
        released.Attempt.Should().Be(0, "the attempt was taken back once");
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    public async Task AHandBack_OfAJobWhoseCancellationWasRequested_EndsItCancelled_AndCountsTheAttempt()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();

        var ended = await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct);

        ended!.State.Should().Be(JobState.Cancelled, "the cancellation, not a new attempt, decides how the job ends");
        (store.Job(id).State, store.Job(id).Attempt).Should().Be((JobState.Cancelled, claimed.Job.Attempt));
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-115")]
    public async Task StaleRun_AfterItsJobWasReleasedAndClaimedElsewhere_CannotRenewSucceedFailOrRelease_AndTheJobIsUnchanged()
    {
        var (store, _, id, a) = await ClaimedAsync();
        await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.HandedBack, Ct);
        var b = (await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct))!;
        var before = Shape(store, id);

        (await store.RenewLeaseAsync(id, a.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().BeNull();
        (await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.Failed(Failure(), TimeSpan.FromSeconds(10), JobTransitionReason.Failed), Ct))
            .Should().BeNull();
        (await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().BeNull();

        Shape(store, id).Should().Be(before, "a stale run's writes change nothing");
        (before.State, before.LeaseOwner, before.Attempt).Should().Be((JobState.Processing, "node-b", 1));
        (await store.EndRunAsync(id, b.LeaseToken, "node-b", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("the current run still ends the job");
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-128")]
    public async Task ReleaseByARunThatLostItsLease_AfterRecoveryAndAClaimElsewhere_IsRefused_AndChangesNothing()
    {
        var (store, clock, id, a) = await ClaimedAsync();
        clock.Now = a.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct);
        var before = Shape(store, id);

        var released = await store.EndRunAsync(id, a.LeaseToken, "node-a", RunOutcome.HandedBack, Ct) is not null;

        released.Should().BeFalse("node A's run no longer holds the job's lease");
        Shape(store, id).Should().Be(before);
        (before.State, before.LeaseOwner, before.Attempt).Should().Be((JobState.Processing, "node-b", 2));
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-123")]
    public async Task ReleasedJob_WaitsBehindTheJobsOfItsPriorityAlreadyEnqueued()
    {
        var (store, _, releasedId, claimed) = await ClaimedAsync();
        var waiting = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var urgent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 5), "client", Ct)).JobId;
        await store.EndRunAsync(releasedId, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct);
        var claim = new JobClaim("node-b", ["default"], ["PlainJob"], _lease);

        var order = new List<JobId>();
        while (await store.ClaimJobAsync(claim, Ct) is { } next)
        {
            order.Add(next.Job.Id);
        }

        order.Should().Equal(urgent, waiting, releasedId);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task Release_RejectsAMissingArgument_OrAnInvalidNode_AndHonoursCancellation()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var before = Shape(store, id);

        await FluentActions.Awaiting(() => store.EndRunAsync(null!, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, null!, "node-a", RunOutcome.HandedBack, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, claimed.LeaseToken, null!, RunOutcome.HandedBack, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, claimed.LeaseToken, " ", RunOutcome.HandedBack, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        Shape(store, id).Should().Be(before);
    }

    private static async Task<(InMemoryJobStore Store, ManualClock Clock, JobId Id, ClaimedJob Claim)> ClaimedAsync(int maxAttempts = 5)
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: maxAttempts), "client", Ct)).JobId;
        var claimed = await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct);
        return (store, clock, id, claimed!);
    }

    private static JobFailure Failure() => new("System.InvalidOperationException", "the run failed", "at Run()");

    private static JobShape Shape(IJobStore store, JobId id)
    {
        var job = store.Job(id);
        return new JobShape(job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt, job.RetryAt, store.History(id).Count);
    }

    private sealed record JobShape(
        JobState State, int Attempt, string? LeaseOwner, DateTimeOffset? LeaseExpiresAt, DateTimeOffset? RetryAt, int Transitions);
}
