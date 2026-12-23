using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Storage;

/// <summary>The store operations a worker uses, on the in-memory store, and the options that shape them.</summary>
public sealed class ClaimStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-123")]
    public async Task Claim_SearchesTheQueuesInOrder_TakesTheOldestJobItCanRun_AndNeverAScheduledOne()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var scheduled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "first", delay: TimeSpan.FromMinutes(1)), "client", Ct)).JobId;
        var other = (await store.CreateJobAsync(new NewJob("other", "{}", "first"), "client", Ct)).JobId;
        var oldSecond = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "second"), "client", Ct)).JobId;
        var newFirst = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "first"), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["first", "second"], ["PlainJob"], _lease);

        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(newFirst, "the first queue in the claim's order comes first");
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(oldSecond);
        (await store.ClaimJobAsync(claim, Ct)).Should().BeNull("a scheduled job, and one the node has no handler for, are not claimed");
        (store.Job(scheduled).State, store.Job(other).State).Should().Be((JobState.Scheduled, JobState.Enqueued));
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-189")]
    public async Task ClaimedJob_CarriesTheMaxAttemptsRetryDelaysAndTimeoutItWasCreatedWith()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var created = new NewJob(
            "PlainJob",
            "{}",
            "default",
            maxAttempts: 3,
            retryDelays: [TimeSpan.FromSeconds(7)],
            timeout: TimeSpan.FromHours(1));
        var id = (await store.CreateJobAsync(created, "client", Ct)).JobId;

        var claimed = (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["PlainJob"], _lease), Ct))!.Job;

        claimed.Id.Should().Be(id);
        (claimed.MaxAttempts, claimed.Timeout).Should().Be((3, TimeSpan.FromHours(1)), "not the defaults a JobInfo falls back to");
        claimed.RetryDelays.Should().Equal(TimeSpan.FromSeconds(7));
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "REQ-127")]
    public async Task WorkerOperations_RejectInvalidArguments_AndHonourCancellation()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = new JobId("j1");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.ClaimJobAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RenewLeaseAsync(id, "t", TimeSpan.Zero, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RenewLeaseAsync(id, null!, _lease, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, "t", "bad\nnode", RunOutcome.Succeeded(), Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CreateJobAsync(new NewJob("a", "{}", "default"), "", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ClaimJobAsync(new JobClaim("n", ["default"], ["a"], _lease), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RenewLeaseAsync(id, "t", _lease, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, "t", "n", RunOutcome.Succeeded(), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetJobHistoryAsync(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await store.RenewLeaseAsync(id, "t", _lease, Ct)).Should().BeNull("there is no such job");
        (await store.EndRunAsync(id, "t", "n", RunOutcome.Succeeded(), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    public async Task SuccessOfAJobThatIsNotProcessing_IsRefused_AndRepeatingASuccessChangesNothing()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await store.EndRunAsync(id, "0000000000000000001", "node", RunOutcome.Succeeded(), Ct)).Should().BeNull("the job is enqueued, not processing");
        var claimed = (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["PlainJob"], _lease), Ct))!;

        (await store.EndRunAsync(id, claimed.LeaseToken, "node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.EndRunAsync(id, claimed.LeaseToken, "node", RunOutcome.Succeeded(), Ct)).Should().BeNull("it already succeeded");
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().BeNull();
        store.History(id).Should().HaveCount(3);
        var job = store.Job(id);
        (job.State, job.LeaseOwner, job.LeaseExpiresAt, job.Attempt).Should().Be((JobState.Succeeded, (string?)null, (DateTimeOffset?)null, 1));
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public void JobClaim_AcceptsOnlyWhatEveryStoreCanKeep_AndCopiesItsLists()
    {
        var queues = new List<string> { "default" };
        var names = new List<string> { "PlainJob" };
        var claim = new JobClaim("node", queues, names, _lease);
        queues.Add("later");
        names.Add("later");

        (claim.Queues.Count, claim.Names.Count).Should().Be((1, 1));
        FluentActions.Invoking(() => new JobClaim("node", [], names, _lease)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobClaim("node", queues, [], _lease)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobClaim("node", ["bad\u0000queue"], names, _lease)).Should().Throw<ArgumentException>()
            .Which.Message.Should().NotContain("bad");
        FluentActions.Invoking(() => new JobClaim(" node", queues, names, _lease)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobClaim(new string('n', JobTransition.MaxNodeLength + 1), queues, names, _lease)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobClaim("node", queues, names, TimeSpan.Zero)).Should().Throw<ArgumentOutOfRangeException>();

        var job = new JobInfo { Id = new JobId("j1"), Name = "PlainJob", State = JobState.Processing, Queue = "default", Payload = "{}", CreatedAt = JobNode.Start };
        new ClaimedJob(job, "token", TimeSpan.Zero).ToString().Should().Be("ClaimedJob j1", "printing a claim shows neither its payload nor its token");
        FluentActions.Invoking(() => new ClaimedJob(job, "", TimeSpan.Zero)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new ClaimedJob(job, new string('t', ClaimedJob.MaxLeaseTokenLength + 1), TimeSpan.Zero)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new ClaimedJob(job, "token", TimeSpan.FromTicks(-1))).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public void NodeId_IsTheMachineTheProcessAndAnInstance_AndAlwaysOneEveryStoreCanKeep()
    {
        var node = new NodeIdentity("web-7f9c", 4312, Guid.Parse("3fa85f64-5717-4562-b3fc-2c963f66afa6"));
        node.Id.Should().Be("web-7f9c:4312:3fa85f64");

        new NodeIdentity("we\u0000ird nameé", 1, Guid.Empty).Id.Should().Be("we-ird-name-:1:00000000");
        new NodeIdentity(new string('m', 500), 1, Guid.Empty).Id.Length.Should().BeLessThanOrEqualTo(JobTransition.MaxNodeLength);
        new NodeIdentity("", 1, Guid.Empty).Id.Should().Be("node:1:00000000");
        new NodeIdentity().Id.Should().NotBe(new NodeIdentity().Id, "two instances in one process differ");
        JobTransition.FindNodeProblem(new NodeIdentity().Id).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-102")]
    public void LeaseDuration_DefaultsToSixtySeconds_AndBindsFromConfiguration()
    {
        new BellhopOptions().LeaseDuration.Should().Be(TimeSpan.FromSeconds(60));
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = "00:00:30" });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.LeaseDuration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [Trait("Req", "REQ-102")]
    [Trait("Req", "REQ-9")]
    [InlineData("00:00:00", "Bellhop:LeaseDuration is 00:00:00; it must be at least 1 second.*")]
    [InlineData("00:00:00.5000000", "Bellhop:LeaseDuration is 00:00:00.5000000; it must be at least 1 second.*")]
    [InlineData("2", "Bellhop:LeaseDuration is 2.00:00:00; it must be at most 1 day. A bare number is read as days*")]
    public async Task LeaseDurationOutOfRange_FailsTheStart_NamingTheOptionAndTheFix(string value, string message)
    {
        using var node = TestNode.Create(
            b => b.AddWorker(),
            configuration: new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = value });

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<OptionsValidationException>().Which.Message.Should().Match(message);
    }
}
