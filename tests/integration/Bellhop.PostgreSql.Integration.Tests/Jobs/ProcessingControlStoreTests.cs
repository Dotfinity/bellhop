using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Queue pauses, concurrency limits and the maintenance pause on the PostgreSQL store, the claims they hold back, claims
/// racing on one store, and the scheduling lag.
/// </summary>
public sealed class ProcessingControlStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(params string[] queues) => new("runner", queues, ["PlainJob"], _lease);

    private static NewJob Plain(string queue) => new("PlainJob", "{}", queue);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "INV-113")]
    public async Task PausedQueue_IsSkipped_ForTheNextQueue_UntilItIsResumed()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = (await store.CreateJobAsync(Plain("first"), "client", Ct)).JobId;
        var second = (await store.CreateJobAsync(Plain("second"), "client", Ct)).JobId;

        (await store.SetQueuePausedAsync("first", true, Ct)).Should().BeTrue();
        (await store.SetQueuePausedAsync("first", true, Ct)).Should().BeFalse("it already was paused");

        (await store.GetProcessingControlsAsync(Ct)).Queues.Should().BeEquivalentTo([new QueueSettings { Name = "first", IsPaused = true }]);
        (await store.ClaimJobAsync(Claim("first", "second"), Ct))!.Job.Id.Should().Be(second);
        (await store.ClaimJobAsync(Claim("first", "second"), Ct)).Should().BeNull("the only job left is in the paused queue");
        (await store.GetJobAsync(first, Ct))!.State.Should().Be(JobState.Enqueued, "a pause changes no job");

        (await store.SetQueuePausedAsync("first", false, Ct)).Should().BeTrue();

        (await store.GetProcessingControlsAsync(Ct)).Queues.Should().BeEmpty("a queue neither paused nor limited has no settings");
        (await store.ClaimJobAsync(Claim("first", "second"), Ct))!.Job.Id.Should().Be(first);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-110")]
    public async Task QueueAtItsConcurrencyLimit_AdmitsNoClaim_UntilAJobOfItEnds_AndRemovingTheLimitLeavesNoSettings()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var i = 0; i < 3; i++)
        {
            await store.CreateJobAsync(Plain("limited"), "client", Ct);
        }

        var other = (await store.CreateJobAsync(Plain("other"), "client", Ct)).JobId;

        (await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct)).Should().BeTrue();
        (await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct)).Should().BeFalse();
        (await store.SetQueuePausedAsync("limited", false, Ct)).Should().BeFalse("it was not paused");

        var running = (await store.ClaimJobAsync(Claim("limited", "other"), Ct))!;
        running.Job.Queue.Should().Be("limited");
        (await store.ClaimJobAsync(Claim("limited", "other"), Ct))!.Job.Id.Should().Be(other, "the limited queue is full, so the next queue is searched");
        (await store.ClaimJobAsync(Claim("limited"), Ct)).Should().BeNull();
        (await store.GetProcessingControlsAsync(Ct)).Queues.Should().BeEquivalentTo([new QueueSettings { Name = "limited", ConcurrencyLimit = 1 }]);

        await store.EndRunAsync(running.Job.Id, running.LeaseToken, "runner", RunOutcome.Succeeded(), Ct);
        (await store.ClaimJobAsync(Claim("limited"), Ct)).Should().NotBeNull("a slot is free again");

        (await store.SetQueueConcurrencyLimitAsync("limited", null, Ct)).Should().BeTrue();
        (await store.SetQueueConcurrencyLimitAsync("limited", null, Ct)).Should().BeFalse();
        (await store.GetProcessingControlsAsync(Ct)).Queues.Should().BeEmpty();
        (await store.ClaimJobAsync(Claim("limited"), Ct)).Should().NotBeNull("without a limit, the queue admits another claim");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-162")]
    [Trait("Req", "REQ-46")]
    public async Task MaintenancePause_StopsEveryClaim_AndLeavesNoLag_UntilItEnds()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain("default"), "client", Ct)).JobId;
        await db.MoveBackAsync(id, "enqueued_at", 60);

        (await store.SetMaintenanceAsync(true, Ct)).Should().BeTrue();
        (await store.SetMaintenanceAsync(true, Ct)).Should().BeFalse();

        (await store.GetProcessingControlsAsync(Ct)).MaintenanceOn.Should().BeTrue();
        (await store.ClaimJobAsync(Claim("default"), Ct)).Should().BeNull();
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.Zero);

        (await store.SetMaintenanceAsync(false, Ct)).Should().BeTrue();

        (await store.GetSchedulingLagAsync(Ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(60));
        (await store.ClaimJobAsync(Claim("default"), Ct))!.Job.Id.Should().Be(id);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-46")]
    public async Task Lag_IsTheLongestWaitOfAnEnqueuedJob_OutsidePausedQueues()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.Zero, "no job waits");
        var longest = (await store.CreateJobAsync(Plain("paused"), "client", Ct)).JobId;
        var waiting = (await store.CreateJobAsync(Plain("default"), "client", Ct)).JobId;
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(1)), "client", Ct);
        await db.MoveBackAsync(longest, "enqueued_at", 600);
        await db.MoveBackAsync(waiting, "enqueued_at", 60);

        (await store.GetSchedulingLagAsync(Ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(600)).And.BeLessThan(TimeSpan.FromSeconds(660));

        await store.SetQueuePausedAsync("paused", true, Ct);

        (await store.GetSchedulingLagAsync(Ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(60)).And.BeLessThan(TimeSpan.FromSeconds(120));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-103")]
    public async Task ClaimsRacingOnOneStore_ClaimEachJobOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 20; i++)
        {
            ids.Add((await store.CreateJobAsync(Plain("default"), "client", Ct)).JobId);
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => store.ClaimJobAsync(Claim("default"), Ct), Ct)));

        var claimed = claims.OfType<ClaimedJob>().ToList();
        claimed.Select(c => c.Job.Id).Should().BeEquivalentTo(ids, "each job is claimed by exactly one caller");
        claimed.Select(c => c.LeaseToken).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-110")]
    public async Task ClaimsRacingForALimitedQueue_NeverTakeMoreSlotsThanItsLimit()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var i = 0; i < 12; i++)
        {
            await store.CreateJobAsync(Plain("limited"), "client", Ct);
        }

        await store.SetQueueConcurrencyLimitAsync("limited", 2, Ct);

        var claims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.ClaimJobAsync(Claim("limited"), Ct), Ct)));

        claims.OfType<ClaimedJob>().Should().HaveCount(2);
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing}")).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepths_CountTheEnqueuedJobsOfEachQueue_PausedQueuesIncluded_ButNoJobThatIsNotEnqueued()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.GetQueueDepthsAsync(Ct)).Should().BeEmpty();
        foreach (var queue in new[] { "mail", "mail", "reports", "paused" })
        {
            await store.CreateJobAsync(Plain(queue), "client", Ct);
        }

        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "later", delay: TimeSpan.FromHours(1)), "client", Ct);
        await store.SetQueuePausedAsync("paused", true, Ct);
        await store.ClaimJobAsync(Claim("reports"), Ct);

        (await store.GetQueueDepthsAsync(Ct)).Should().BeEquivalentTo(new Dictionary<string, long> { ["mail"] = 2, ["paused"] = 1 });
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "NFR-55")]
    public async Task Claim_SaysHowLongTheJobHadWaitedSinceItWasEnqueued_ByTheDatabaseClock()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain("default"), "client", Ct)).JobId;
        await db.MoveBackAsync(id, "enqueued_at", 90);

        var claimed = (await store.ClaimJobAsync(Claim("default"), Ct))!;

        claimed.Waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(90)).And.BeLessThan(TimeSpan.FromSeconds(150));
    }
}
