using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.ClaimByIdThrottleStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Claiming one given job, which Inline execution does for the job its enqueue just created, on the in-memory store. The
/// throttle cases are the conformance suite's <see cref="ClaimByIdConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ClaimByIdStoreTests : ClaimByIdConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static NewJob Plain(string queue = "default", int priority = 0) => new("PlainJob", "{}", queue, priority);

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_TakesTheGivenJob_PastOlderAndHigherPriorityOnes_AsAClaimWouldTakeIt()
    {
        var clock = new ManualClock(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var older = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var urgent = (await store.CreateJobAsync(Plain(priority: 5), "client", Ct)).JobId;
        var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        clock.Now += TimeSpan.FromSeconds(3);

        var claimed = (await store.ClaimJobByIdAsync(given, "inline-node", _lease, Ct)).Claimed!;

        claimed.Job.Id.Should().Be(given);
        (claimed.Job.State, claimed.Job.Attempt, claimed.Job.LeaseOwner, claimed.Job.LeaseExpiresAt)
            .Should().Be((JobState.Processing, 1, "inline-node", JobNode.Start + TimeSpan.FromSeconds(63)));
        store.Job(given).Should().BeEquivalentTo(claimed.Job, "the store holds what the claim answered");
        store.History(given)[^1].Should().BeEquivalentTo(
            new { From = (JobState?)JobState.Enqueued, To = JobState.Processing, Node = "inline-node", Reason = JobTransitionReason.Claimed });
        (await store.EndRunAsync(given, claimed.LeaseToken, "inline-node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("the token is the claim's");

        var next = new JobClaim("worker", ["default"], ["PlainJob"], _lease);
        (await store.ClaimJobAsync(next, Ct))!.Job.Id.Should().Be(urgent, "the jobs it passed are left waiting in their order");
        var last = (await store.ClaimJobAsync(next, Ct))!;
        last.Job.Id.Should().Be(older);
        last.LeaseToken.Should().NotBe(claimed.LeaseToken, "a store never issues a lease token twice");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_ClaimsNothing_ForAJobThatIsNotEnqueued_OrUnknown()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var scheduled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromMinutes(1)), "client", Ct)).JobId;
        var processing = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobByIdAsync(processing, "node", _lease, Ct)).Claimed!;
        var succeeded = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var done = (await store.ClaimJobByIdAsync(succeeded, "node", _lease, Ct)).Claimed!;
        await store.EndRunAsync(succeeded, done.LeaseToken, "node", RunOutcome.Succeeded(), Ct);

        (await store.ClaimJobByIdAsync(scheduled, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a scheduled job is not due");
        (await store.ClaimJobByIdAsync(processing, "other", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a job has one lease owner at a time");
        (await store.ClaimJobByIdAsync(succeeded, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (await store.ClaimJobByIdAsync(new JobId("9999999999999999999"), "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (store.Job(scheduled).State, store.Job(processing).LeaseOwner, store.Job(succeeded).State)
            .Should().Be((JobState.Scheduled, "node", JobState.Succeeded), "nothing changed");
        store.Job(processing).Attempt.Should().Be(claimed.Job.Attempt);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    public async Task ClaimById_IsHeldBack_ByMaintenance_APausedQueue_AndAFullConcurrencyLimit()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var first = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
        var second = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;

        await store.SetMaintenanceAsync(true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "nothing is claimed during maintenance");
        await store.SetMaintenanceAsync(false, Ct);

        await store.SetQueuePausedAsync("limited", true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue is paused");
        await store.SetQueuePausedAsync("limited", false, Ct);

        await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct);
        (await store.ClaimJobByIdAsync(first, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        (await store.ClaimJobByIdAsync(second, "node", _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue already runs as many jobs as its limit");
        store.Job(second).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimsRacingForOneJob_ClaimItOnce()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        for (var round = 0; round < 20; round++)
        {
            var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;

            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.ClaimJobByIdAsync(given, $"node-{i}", _lease, Ct), Ct)));

            claims.Should().ContainSingle(c => c.Outcome == JobClaimByIdOutcome.Claimed, $"round {round}: a job has one lease owner at a time");
        }
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_RejectsInvalidArguments_AndHonoursCancellation()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(null!, "node", _lease, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, null!, _lease, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "bad\nnode", _lease, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.Zero, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.MaxValue, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", _lease, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        store.Job(id).State.Should().Be(JobState.Enqueued, "no failed call changed the job");
    }
}
