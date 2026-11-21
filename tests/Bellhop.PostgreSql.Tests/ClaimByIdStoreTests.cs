using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests;

/// <summary>Claiming one given job, which Inline execution does for the job its enqueue just created, on the PostgreSQL store.</summary>
public sealed class ClaimByIdStoreTests(PostgresServer server)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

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

        var claimed = (await store.ClaimJobByIdAsync(given, "inline-node", Lease, Ct))!;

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
        (await store.ClaimJobByIdAsync(processing, "node", Lease, Ct)).Should().NotBeNull();

        (await store.ClaimJobByIdAsync(scheduled, "node", Lease, Ct)).Should().BeNull("a scheduled job is not due");
        (await store.ClaimJobByIdAsync(processing, "other", Lease, Ct)).Should().BeNull("a job has one lease owner at a time");
        (await store.ClaimJobByIdAsync(new JobId("9999999999999999999"), "node", Lease, Ct)).Should().BeNull();
        (await store.ClaimJobByIdAsync(new JobId("not-an-id"), "node", Lease, Ct)).Should().BeNull("no id of this store looks like it");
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
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Should().BeNull("nothing is claimed during maintenance");
        await store.SetMaintenanceAsync(false, Ct);

        await store.SetQueuePausedAsync("limited", true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Should().BeNull("its queue is paused");
        await store.SetQueuePausedAsync("limited", false, Ct);

        await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Should().NotBeNull();
        (await store.ClaimJobByIdAsync(second, "node", Lease, Ct)).Should().BeNull("its queue already runs as many jobs as its limit");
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
            claims.Should().ContainSingle(c => c != null, $"round {round}: a job has one lease owner at a time");

            var first = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
            var second = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
            var byId = Task.Run(() => store.ClaimJobByIdAsync(first, "inline", Lease, Ct), Ct);
            var next = Task.Run(() => store.ClaimJobAsync(new JobClaim("worker", ["limited"], ["PlainJob"], Lease), Ct), Ct);
            var won = (await Task.WhenAll(byId, next)).Where(c => c != null).ToList();
            won.Should().ContainSingle($"round {round}: the queue's one slot is taken once");
            await store.MarkJobSucceededAsync(won[0]!.Job.Id, won[0]!.LeaseToken, won[0]!.Job.LeaseOwner!, null, Ct);
            var left = won[0]!.Job.Id == first ? second : first;
            var leftover = (await store.ClaimJobByIdAsync(left, "inline", Lease, Ct))!;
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
        (await store.ClaimJobByIdAsync(id, "node", Lease, Ct)).Should().NotBeNull();
    }
}
