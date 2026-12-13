using Bellhop.Jobs;
using Bellhop.Storage;
using Xunit.Sdk;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// The job steps the conformance checks share claim a job by its id and end its run as the node given, leaving the job
/// in the state asked for, and fail the check when the store refuses the step.
/// </summary>
public sealed class ConformanceJobsTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly Dictionary<string, string> _parameters = new() { ["rows"] = "12" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task ClaimById_ClaimsTheEnqueuedJob_AsTheNodeGiven()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var id = await CreateAsync(store);

        var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "node-x", _lease);

        (claimed.Job.Id, claimed.Job.LeaseOwner).Should().Be((id, "node-x"));
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Processing);
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task ClaimById_OfAJobThatIsNotEnqueued_FailsTheCheck()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var id = await CreateAsync(store);
        await ConformanceJobs.ClaimByIdAsync(store, id, "node-x", _lease);

        var again = () => ConformanceJobs.ClaimByIdAsync(store, id, "node-y", _lease);

        (await again.Should().ThrowAsync<XunitException>()).Which.Message.Should().Contain(id.Value);
    }

    [Theory]
    [Trait("Req", "TECH-105")]
    [InlineData(JobState.Processing)]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.DeadLettered)]
    public async Task EndRun_LeavesTheJobInTheStateAsked_AsTheNodeGiven_WithTheParametersGiven(JobState state)
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var id = await CreateAsync(store, state == JobState.DeadLettered ? 1 : 5);
        var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "node-x", _lease);

        await ConformanceJobs.EndRunAsync(store, claimed, state, "node-x", _parameters);

        var job = (await store.GetJobAsync(id, Ct))!;
        job.State.Should().Be(state);
        if (state == JobState.Processing)
        {
            return;
        }

        var ended = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (ended.Node, ended.Failure).Should().Be(("node-x", state == JobState.Succeeded ? null : ConformanceJobs.Failure));
        job.Parameters.Should().BeEquivalentTo(_parameters);
        job.RetryAt.Should().Be(state == JobState.Failed ? clock.GetUtcNow().AddHours(1) : null, "only a failed run is retried, an hour later");
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task EndRun_UnderALeaseThatNoLongerHoldsTheJob_FailsTheCheck()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var id = await CreateAsync(store);
        var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "node-x", _lease);
        await ConformanceJobs.EndRunAsync(store, claimed, JobState.Succeeded, "node-x");

        var again = () => ConformanceJobs.EndRunAsync(store, claimed, JobState.Succeeded, "node-x");

        await again.Should().ThrowAsync<XunitException>();
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task EndRun_ToAStateNoRunEndsIn_Throws()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var id = await CreateAsync(store);
        var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "node-x", _lease);

        var end = () => ConformanceJobs.EndRunAsync(store, claimed, JobState.Enqueued, "node-x");

        await end.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static async Task<JobId> CreateAsync(IJobStore store, int maxAttempts = 5) =>
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: maxAttempts), "client", Ct)).JobId;
}
