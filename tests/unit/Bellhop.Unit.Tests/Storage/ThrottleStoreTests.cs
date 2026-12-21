using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's throttle settings and the throttle guards of its claim: concurrency keys, rate limits and the
/// claiming node's LongRunning limit, each judged in the claim's atomic step.
/// </summary>
public sealed class ThrottleStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private readonly ManualClock _clock = new(ConformanceTime.Start);
    private readonly InMemoryJobStore _memory;

    public ThrottleStoreTests() => _memory = new InMemoryJobStore(_clock);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IJobStore Store => _memory;

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "REQ-123")]
    public async Task AKeyWithNoMax_IsAMutexAcrossNodes_AndItsNextJobIsClaimedOnceTheHolderEnds()
    {
        var j1 = await CreateAsync(concurrencyKey: "tenant:7");
        var j2 = await CreateAsync(concurrencyKey: "tenant:7");

        var first = await ClaimAsync("node-a");
        first!.Job.Id.Should().Be(j1);
        (await ClaimAsync("node-b")).Should().BeNull("j1 holds tenant:7, whose Max is 1 when none is set");
        (await ClaimAsync("node-a")).Should().BeNull();
        AssertUntouched(j2);

        (await Store.MarkJobSucceededAsync(j1, first.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
        var second = await ClaimAsync("node-b");
        (second!.Job.Id, second.Job.Attempt, second.Job.ConcurrencyKey).Should().Be((j2, 1, "tenant:7"), "the wait counted no attempt");
    }

    [Theory]
    [Trait("Req", "INV-108")]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AKeyMax_AdmitsThatManyProcessingAtOnceAcrossNodes_AndNoMore(int max)
    {
        (await Store.SetConcurrencyKeyMaxAsync("tenant:7", max, Ct)).Should().BeTrue();
        var jobs = new List<JobId>();
        for (var i = 0; i <= max; i++)
        {
            jobs.Add(await CreateAsync(concurrencyKey: "tenant:7"));
        }

        for (var i = 0; i < max; i++)
        {
            (await ClaimAsync(i % 2 == 0 ? "node-a" : "node-b"))!.Job.Id.Should().Be(jobs[i]);
        }

        (await ClaimAsync("node-a")).Should().BeNull();
        (await ClaimAsync("node-b")).Should().BeNull();
        AssertUntouched(jobs[^1]);
    }

    [Fact]
    [Trait("Req", "INV-108")]
    public async Task DifferentKeys_AreJudgedEachOnItsOwn()
    {
        await CreateAsync(concurrencyKey: "tenant:7");
        var held = await CreateAsync(concurrencyKey: "tenant:7");
        var other = await CreateAsync(concurrencyKey: "tenant:8");
        var unkeyed = await CreateAsync();
        var otherQueue = await CreateAsync(queue: "other", concurrencyKey: "Tenant:7");

        await ClaimAsync("node-a");
        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(other, "a held tenant:7 does not hold back tenant:8");
        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(unkeyed);
        (await ClaimAsync("node-b", ["default", "other"]))!.Job.Id.Should().Be(otherQueue, "keys are compared ordinally");
        (await ClaimAsync("node-b", ["default", "other"])).Should().BeNull();
        AssertUntouched(held);
    }

    [Fact]
    [Trait("Req", "INV-108")]
    public async Task AKeysHolders_CountInEveryQueueAndUnderEveryName()
    {
        await CreateAsync(queue: "other", concurrencyKey: "k", name: "other-job");
        var waiting = await CreateAsync(concurrencyKey: "k");
        (await Store.ClaimJobAsync(new JobClaim("node-a", ["other"], ["other-job"], _lease), Ct)).Should().NotBeNull();

        (await ClaimAsync("node-b")).Should().BeNull("the key is held by a job of another queue and name");
        AssertUntouched(waiting);
    }

    [Fact]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "INV-110")]
    public async Task ABlockedJob_IsSkippedNotStalledOn_SoTheJobsBehindItAndTheNextQueueAreClaimed()
    {
        await Store.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        await CreateAsync(priority: 9, concurrencyKey: "k");
        await CreateAsync(priority: 9, rateLimitKey: "api");
        (await ClaimAsync("node-a"))!.Job.ConcurrencyKey.Should().Be("k");
        (await ClaimAsync("node-a"))!.Job.RateLimitKey.Should().Be("api");

        var keyBlocked = await CreateAsync(priority: 5, concurrencyKey: "k");
        var rateBlocked = await CreateAsync(priority: 5, rateLimitKey: "api");
        var low = await CreateAsync(priority: -5);
        var lower = await CreateAsync(priority: -5);
        var next = await CreateAsync(queue: "next", priority: 9);
        string[] queues = ["default", "next"];

        (await ClaimAsync("node-b", queues))!.Job.Id.Should().Be(low, "the higher-priority jobs are blocked, not first in line");
        (await ClaimAsync("node-b", queues))!.Job.Id.Should().Be(lower);
        (await ClaimAsync("node-b", queues))!.Job.Id.Should().Be(next, "a queue holding only blocked jobs has nothing claimable");
        (await ClaimAsync("node-b", queues)).Should().BeNull();
        AssertUntouched(keyBlocked);
        AssertUntouched(rateBlocked);
    }

    [Fact]
    [Trait("Req", "REQ-156")]
    public async Task ABlockedJob_StaysEnqueuedWithItsAttemptAndNoRetryAt_HoweverFarTheClockMoves()
    {
        var holder = await CreateAsync(concurrencyKey: "k");
        var waiting = await CreateAsync(concurrencyKey: "k");
        var claimed = await ClaimAsync("node-a");
        (await Store.RenewLeaseAsync(holder, claimed!.LeaseToken, TimeSpan.FromDays(365), Ct)).Should().NotBeNull();

        foreach (var days in new[] { 1, 7, 30, 300 })
        {
            _clock.Now = ConformanceTime.Start.AddDays(days);
            (await Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().BeEmpty();
            (await Store.RecoverExpiredLeasesAsync(100, "node-a", Ct)).Should().BeEmpty();
            (await ClaimAsync("node-b")).Should().BeNull();
            AssertUntouched(waiting);
        }

        (await Store.MarkJobSucceededAsync(holder, claimed.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
        (await ClaimAsync("node-b"))!.Job.Attempt.Should().Be(1, "the claim that ends the wait is its first attempt");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-132")]
    public async Task AHolderWhoseLeaseRanOut_HoldsTheKeyUntilRecoveryMovesIt()
    {
        var j1 = await CreateAsync(concurrencyKey: "k");
        var j2 = await CreateAsync(concurrencyKey: "k");
        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(j1);

        _clock.Now = ConformanceTime.Start + _lease + TimeSpan.FromSeconds(1);
        (await ClaimAsync("node-b")).Should().BeNull("an expired lease still holds until recovery moves the job");

        (await Store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Select(j => j.Id).Should().Equal(j1);
        var next = await ClaimAsync("node-b");
        (next!.Job.Id, next.Job.Attempt).Should().Be((j2, 1), "j1 re-entered Enqueued after j2");
        (await ClaimAsync("node-b")).Should().BeNull("j2 now holds the key");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    public async Task AHolderThatFailsOrIsCancelled_NoLongerHolds()
    {
        var failing = await CreateAsync(concurrencyKey: "k");
        var cancelled = await CreateAsync(concurrencyKey: "k");
        var last = await CreateAsync(concurrencyKey: "k");

        var first = await ClaimAsync("node-a");
        (await Store.MarkJobFailedAsync(
            failing, first!.LeaseToken, "node-a", new JobFailure("E", "m", "s"), TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct))
            .Should().NotBeNull();
        var second = await ClaimAsync("node-a");
        second!.Job.Id.Should().Be(cancelled);
        (await Store.CancelJobAsync(cancelled, "node-a", Ct)).Should().NotBeNull();
        (await Store.MarkJobCancelledAsync(cancelled, second.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();

        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(last);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task AMaxLoweredBelowTheHolders_StopsNone_AndAdmitsNoClaimUntilFewerThanTheNewMaxHold()
    {
        await Store.SetConcurrencyKeyMaxAsync("k", 3, Ct);
        var holders = new List<ClaimedJob>();
        for (var i = 0; i < 3; i++)
        {
            await CreateAsync(concurrencyKey: "k");
        }

        var waiting = await CreateAsync(concurrencyKey: "k");
        for (var i = 0; i < 3; i++)
        {
            holders.Add((await ClaimAsync(i % 2 == 0 ? "node-a" : "node-b"))!);
        }

        (await Store.SetConcurrencyKeyMaxAsync("k", 1, Ct)).Should().BeTrue();
        foreach (var holder in holders)
        {
            var job = Store.Job(holder.Job.Id);
            (job.State, job.LeaseOwner, job.LeaseExpiresAt, Store.History(job.Id).Count)
                .Should().Be((JobState.Processing, holder.Job.LeaseOwner, holder.Job.LeaseExpiresAt, 2), "a lowered Max touches no running job");
            (await Store.RenewLeaseAsync(job.Id, holder.LeaseToken, _lease, Ct)).Should().NotBeNull("its lease is still the holder's");
        }

        for (var i = 0; i < 3; i++)
        {
            (await ClaimAsync("node-a")).Should().BeNull($"{3 - i} jobs hold the key, at least the new Max of 1");
            AssertUntouched(waiting);
            (await Store.MarkJobSucceededAsync(holders[i].Job.Id, holders[i].LeaseToken, holders[i].Job.LeaseOwner!, null, null, Ct)).Should().NotBeNull();
        }

        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(waiting);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task ARaisedMax_JudgesTheNextClaim_AndARemovedOneMakesTheKeyAMutexAgain()
    {
        var jobs = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            jobs.Add(await CreateAsync(concurrencyKey: "k"));
        }

        var holders = new List<ClaimedJob> { (await ClaimAsync("node-a"))! };
        (await ClaimAsync("node-b")).Should().BeNull();

        (await Store.SetConcurrencyKeyMaxAsync("k", 3, Ct)).Should().BeTrue();
        holders.Add((await ClaimAsync("node-b"))!);
        holders.Add((await ClaimAsync("node-a"))!);
        holders.Select(h => h.Job.Id).Should().Equal(jobs.Take(3));
        (await ClaimAsync("node-b")).Should().BeNull();

        (await Store.SetConcurrencyKeyMaxAsync("k", null, Ct)).Should().BeTrue();
        foreach (var holder in holders)
        {
            (await ClaimAsync("node-a")).Should().BeNull("with no Max the key admits one at a time, and one still holds it");
            (await Store.MarkJobSucceededAsync(holder.Job.Id, holder.LeaseToken, holder.Job.LeaseOwner!, null, null, Ct)).Should().NotBeNull();
        }

        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(jobs[3]);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    public async Task AFixedWindow_AdmitsNStarts_ThenNoneUntilTheNextWindow_WhichStartsAtAMultipleOfItsLengthAfterTheEpoch()
    {
        // 7 seconds does not divide the start's offset from the epoch, so an epoch-aligned window ends at a time no
        // window counted from the first start would.
        var window = TimeSpan.FromSeconds(7);
        var nextWindow = DateTimeOffset.UnixEpoch + (((ConformanceTime.Start - DateTimeOffset.UnixEpoch).Ticks / window.Ticks) + 1) * window;
        _clock.Now = nextWindow - TimeSpan.FromSeconds(4);
        await Store.SetRateLimitAsync("api", new RateLimit(2, window, RateLimitWindow.Fixed), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        await ClaimAndSucceedAsync(jobs[0]);
        _clock.Now = nextWindow - TimeSpan.FromSeconds(2);
        await ClaimAndSucceedAsync(jobs[1]);
        (await ClaimAsync("node-b")).Should().BeNull("two starts were made in this window, on any node");

        _clock.Now = nextWindow - TimeSpan.FromTicks(1);
        (await ClaimAsync("node-b")).Should().BeNull("the window has not ended");
        AssertUntouched(jobs[2]);

        _clock.Now = nextWindow;
        await ClaimAndSucceedAsync(jobs[2]);
        _clock.Now = nextWindow + window - TimeSpan.FromTicks(1);
        await ClaimAndSucceedAsync(jobs[3]);
        (await ClaimAsync("node-a")).Should().BeNull();
        _clock.Now = nextWindow + window;
        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(jobs[4]);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    public async Task ASlidingWindow_AdmitsNoStartWhileNStartsLieWithinTheWindowsLengthBeforeIt()
    {
        var window = TimeSpan.FromSeconds(10);
        var t0 = ConformanceTime.Start.AddMilliseconds(123);
        _clock.Now = t0;
        await Store.SetRateLimitAsync("api", new RateLimit(2, window, RateLimitWindow.Sliding), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        await ClaimAndSucceedAsync(jobs[0]);
        _clock.Now = t0 + TimeSpan.FromSeconds(3);
        await ClaimAndSucceedAsync(jobs[1]);

        _clock.Now = t0 + window - TimeSpan.FromTicks(1);
        (await ClaimAsync("node-b")).Should().BeNull("both starts lie within the last 10 seconds");
        _clock.Now = t0 + window;
        await ClaimAndSucceedAsync(jobs[2]);

        _clock.Now = t0 + TimeSpan.FromSeconds(3) + window - TimeSpan.FromTicks(1);
        (await ClaimAsync("node-b")).Should().BeNull("the starts at +3 s and +10 s lie within the window");
        _clock.Now = t0 + TimeSpan.FromSeconds(3) + window;
        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(jobs[3]);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-130")]
    public async Task ARetrysStart_CountsAgainstTheWindowLikeAFirstStart()
    {
        await Store.SetRateLimitAsync("api", new RateLimit(2, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        var retried = await CreateAsync(rateLimitKey: "api");
        var other = await CreateAsync(rateLimitKey: "api");

        var first = await ClaimAsync("node-a");
        first!.Job.Id.Should().Be(retried);
        (await Store.MarkJobFailedAsync(
            retried, first.LeaseToken, "node-a", new JobFailure("E", "m", "s"), TimeSpan.Zero, JobTransitionReason.Failed, null, Ct))
            .Should().NotBeNull();
        (await Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().Equal(retried);

        // The retry re-entered Enqueued after other, so other's claim is the second start.
        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(other);
        (await ClaimAsync("node-b")).Should().BeNull("the first attempt and the other job used up the window");
        Store.Job(retried).Attempt.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-130")]
    public async Task ARetriedJobsSecondStart_IsTheOneTheWindowBlocks()
    {
        await Store.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        var job = await CreateAsync(rateLimitKey: "api");
        var first = await ClaimAsync("node-a");
        (await Store.MarkJobFailedAsync(
            job, first!.LeaseToken, "node-a", new JobFailure("E", "m", "s"), TimeSpan.Zero, JobTransitionReason.Failed, null, Ct))
            .Should().NotBeNull();
        await Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct);

        (await ClaimAsync("node-a")).Should().BeNull("its first attempt was the window's one start");
        AssertUntouched(job, attempt: 1);
        _clock.Now = ConformanceTime.Start.AddHours(1);
        (await ClaimAsync("node-a"))!.Job.Attempt.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-132")]
    public async Task ARecoveredJobsRestart_CountsAgainstTheWindowLikeAFirstStart()
    {
        await Store.SetRateLimitAsync("api", new RateLimit(2, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        var recovered = await CreateAsync(rateLimitKey: "api");
        var other = await CreateAsync(rateLimitKey: "api");
        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(recovered);

        _clock.Now = ConformanceTime.Start + _lease + TimeSpan.FromSeconds(1);
        (await Store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Select(j => j.Id).Should().Equal(recovered);
        (await ClaimAsync("node-b"))!.Job.Id.Should().Be(other);
        (await ClaimAsync("node-b")).Should().BeNull("the first start and other's used up the window");
        AssertUntouched(recovered, attempt: 1);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    public async Task AnNLoweredMidWindow_KeepsTheStartsMade_AndJudgesLaterStartsByTheNewN()
    {
        var hour = TimeSpan.FromHours(1);
        await Store.SetRateLimitAsync("api", new RateLimit(3, hour, RateLimitWindow.Fixed), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 6; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        await ClaimAndSucceedAsync(jobs[0]);
        await ClaimAndSucceedAsync(jobs[1]);

        (await Store.SetRateLimitAsync("api", new RateLimit(2, hour, RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        (await ClaimAsync("node-a")).Should().BeNull("the two starts already made count against the new N of 2");
        Store.Job(jobs[0]).State.Should().Be(JobState.Succeeded, "no start is undone");

        (await Store.SetRateLimitAsync("api", new RateLimit(4, hour, RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        await ClaimAndSucceedAsync(jobs[2]);
        await ClaimAndSucceedAsync(jobs[3]);
        (await ClaimAsync("node-a")).Should().BeNull("four starts lie in the window");
        AssertUntouched(jobs[4]);
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    public async Task RemovingARateLimit_ForgetsItsStarts_AndOneSetAgainCountsOnlyTheStartsFromThen()
    {
        var limit = new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed);
        await Store.SetRateLimitAsync("api", limit, Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 6; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        await ClaimAndSucceedAsync(jobs[0]);
        (await ClaimAsync("node-a")).Should().BeNull();

        (await Store.SetRateLimitAsync("api", null, Ct)).Should().BeTrue();
        await ClaimAndSucceedAsync(jobs[1]);
        await ClaimAndSucceedAsync(jobs[2]);
        await ClaimAndSucceedAsync(jobs[3]);

        (await Store.SetRateLimitAsync("api", limit, Ct)).Should().BeTrue();
        await ClaimAndSucceedAsync(jobs[4]);
        (await ClaimAsync("node-a")).Should().BeNull("the start just made is the window's one");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    public async Task ARateLimitReplacedByAnotherWindow_JudgesTheStartsKept_WhichAreTheLatestLimitOfThem()
    {
        var second = TimeSpan.FromSeconds(1);
        await Store.SetRateLimitAsync("api", new RateLimit(2, second, RateLimitWindow.Sliding), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 6; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        for (var i = 0; i < 4; i++)
        {
            _clock.Now = ConformanceTime.Start + (i * second);
            await ClaimAndSucceedAsync(jobs[i]);
        }

        // Four starts lie in the last hour, but the store kept only the latest two, the old Limit's worth.
        (await Store.SetRateLimitAsync("api", new RateLimit(3, TimeSpan.FromHours(1), RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        await ClaimAndSucceedAsync(jobs[4]);
        (await ClaimAsync("node-a")).Should().BeNull("the two starts kept and the new one make the new Limit of 3");
    }

    [Fact]
    [Trait("Req", "INV-109")]
    public async Task AKeyWithNoRateLimit_IsNotLimited_AndRecordsNoStart()
    {
        var jobs = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            jobs.Add(await CreateAsync(rateLimitKey: "api"));
        }

        for (var i = 0; i < 3; i++)
        {
            await ClaimAndSucceedAsync(jobs[i]);
        }

        (await Store.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        await ClaimAndSucceedAsync(jobs[3]);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-108")]
    public async Task OneKeysConcurrencyMaxAndRateLimit_AreIndependent()
    {
        await Store.SetRateLimitAsync("shared", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        await Store.SetConcurrencyKeyMaxAsync("shared", 5, Ct);
        await CreateAsync(rateLimitKey: "shared");
        var keyed = await CreateAsync(concurrencyKey: "shared");
        var keyed2 = await CreateAsync(concurrencyKey: "shared");
        var rated = await CreateAsync(rateLimitKey: "shared");

        await ClaimAsync("node-a");
        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(keyed, "a rate-limited job processing holds no concurrency slot");
        (await ClaimAsync("node-a"))!.Job.Id.Should().Be(keyed2, "concurrency claims record no start");
        (await ClaimAsync("node-a")).Should().BeNull();
        AssertUntouched(rated);
    }

    [Fact]
    [Trait("Req", "INV-112")]
    [Trait("Req", "REQ-123")]
    public async Task ALongRunningLimit_CountsTheClaimingNodesProcessingLongRunningJobs_AndLeavesItsOtherSlotsToOtherJobs()
    {
        var lr1 = await CreateAsync(priority: 9, longRunning: true);
        var lr2 = await CreateAsync(priority: 9, longRunning: true);
        var lr3 = await CreateAsync(priority: 9, longRunning: true);
        var plain = await CreateAsync();

        (await ClaimAsync("node-a", longRunningLimit: 1))!.Job.Id.Should().Be(lr1);
        (await ClaimAsync("node-a", longRunningLimit: 1))!.Job.Id.Should().Be(plain, "node-a has its one LongRunning job");
        (await ClaimAsync("node-a", longRunningLimit: 1)).Should().BeNull();
        AssertUntouched(lr2);

        (await ClaimAsync("node-b", longRunningLimit: 1))!.Job.Id.Should().Be(lr2, "node-b is judged on its own");
        (await ClaimAsync("node-a")).Should().NotBeNull("a claim with no LongRunning limit is bound only by the node's own limit");
        Store.Job(lr3).LeaseOwner.Should().Be("node-a");
    }

    [Fact]
    [Trait("Req", "INV-112")]
    public async Task ALongRunningJobWhoseLeaseRanOut_CountsForItsNodeUntilRecoveryMovesIt()
    {
        await CreateAsync(longRunning: true);
        var lr2 = await CreateAsync(longRunning: true);
        await ClaimAsync("node-a", longRunningLimit: 1);

        _clock.Now = ConformanceTime.Start + _lease + TimeSpan.FromSeconds(1);
        (await ClaimAsync("node-a", longRunningLimit: 1)).Should().BeNull();
        await Store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        (await ClaimAsync("node-a", longRunningLimit: 1))!.Job.Id.Should().Be(lr2);
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-112")]
    [Trait("Req", "INV-134")]
    public async Task ClaimingById_IsHeldBackByTheKeyAndTheRate_NotByTheLongRunningLimit_AndRecordsAStart()
    {
        await Store.SetRateLimitAsync("api", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        await CreateAsync(concurrencyKey: "k");
        var keyed = await CreateAsync(concurrencyKey: "k");
        var rated = await CreateAsync(rateLimitKey: "api");
        var rated2 = await CreateAsync(rateLimitKey: "api");
        await ClaimAsync("node-a");

        (await Store.ClaimJobByIdAsync(keyed, "node-b", _lease, Ct)).Outcome.Should().Be(
            JobClaimByIdOutcome.ConcurrencyKeyHeld, "the first job holds k, whose Max is 1 when none is set");
        AssertUntouched(keyed);
        (await Store.ClaimJobByIdAsync(rated, "node-b", _lease, Ct)).Claimed!.Job.Id.Should().Be(rated, "the first start of api");
        (await Store.ClaimJobByIdAsync(rated2, "node-b", _lease, Ct)).Outcome.Should().Be(
            JobClaimByIdOutcome.RateLimitReached, "the claim by id recorded api's one start in the window");
        AssertUntouched(rated2);
        (await ClaimAsync("node-a")).Should().BeNull("a worker's claim sees the same key holder and the same start");

        await CreateAsync(longRunning: true);
        var longRunning = await CreateAsync(longRunning: true);
        (await ClaimAsync("node-b", longRunningLimit: 1)).Should().NotBeNull();
        (await Store.ClaimJobByIdAsync(longRunning, "node-b", _lease, Ct)).Claimed!.Job.Id.Should().Be(
            longRunning, "the LongRunning limit is a worker's, and a claim by id is no worker's");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-112")]
    public async Task TheThrottleKeysAndFlag_AreKeptExactlyAsGiven()
    {
        var id = await CreateAsync(concurrencyKey: "tenant:7", rateLimitKey: "api", longRunning: true);
        var plain = await CreateAsync();

        var job = Store.Job(id);
        (job.ConcurrencyKey, job.RateLimitKey, job.IsLongRunning).Should().Be(("tenant:7", "api", true));
        var bare = Store.Job(plain);
        (bare.ConcurrencyKey, bare.RateLimitKey, bare.IsLongRunning).Should().Be((null, null, false));
        var claimed = await ClaimAsync("node-a");
        (claimed!.Job.ConcurrencyKey, claimed.Job.RateLimitKey, claimed.Job.IsLongRunning).Should().Be(("tenant:7", "api", true));
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task EachSetting_AnswersWhetherItChanged_AndTheReadListsEveryKeyWithASetting_OrderedByKey()
    {
        var fixedLimit = new RateLimit(5, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed);
        (await Store.GetThrottlesAsync(Ct)).Should().BeEmpty();

        (await Store.SetConcurrencyKeyMaxAsync("b", 2, Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("b", 2, Ct)).Should().BeFalse();
        (await Store.SetRateLimitAsync("a", fixedLimit, Ct)).Should().BeTrue();
        (await Store.SetRateLimitAsync("a", new RateLimit(5, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed), Ct)).Should().BeFalse("an equal limit");
        (await Store.SetRateLimitAsync("c", new RateLimit(1, TimeSpan.FromSeconds(1), RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("c", 4, Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("B", 1, Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("none", null, Ct)).Should().BeFalse("removing what is not set changes nothing");
        (await Store.SetRateLimitAsync("none", null, Ct)).Should().BeFalse();

        (await Store.GetThrottlesAsync(Ct)).Select(s => (s.Key, s.ConcurrencyKeyMax, s.RateLimit)).Should().Equal(
            ("B", 1, null),
            ("a", null, fixedLimit),
            ("b", 2, null),
            ("c", 4, new RateLimit(1, TimeSpan.FromSeconds(1), RateLimitWindow.Sliding)));

        (await Store.SetRateLimitAsync("c", new RateLimit(1, TimeSpan.FromSeconds(1), RateLimitWindow.Fixed), Ct)).Should().BeTrue("the kind changed");
        (await Store.SetRateLimitAsync("c", null, Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("b", null, Ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("B", 1, Ct)).Should().BeFalse();
        (await Store.GetThrottlesAsync(Ct)).Select(s => (s.Key, s.ConcurrencyKeyMax, s.RateLimit)).Should().Equal(
            ("B", 1, null),
            ("a", null, fixedLimit),
            ("c", 4, null));
    }

    public static TheoryData<string?, Type> InvalidKeys => new()
    {
        { null, typeof(ArgumentNullException) },
        { "", typeof(ArgumentException) },
        { "  ", typeof(ArgumentException) },
        { " k", typeof(ArgumentException) },
        { "k\t", typeof(ArgumentException) },
        { "k\u0001ey", typeof(ArgumentException) },
        { "k\ud800", typeof(ArgumentException) },
        { new string('k', NewJob.MaxThrottleKeyLength + 1), typeof(ArgumentException) },
    };

    [Theory]
    [Trait("Req", "REQ-158")]
    [MemberData(nameof(InvalidKeys))]
    public async Task AnInvalidKey_IsRefused_AndNothingIsStored(string? key, Type expected)
    {
        (await FluentActions.Awaiting(() => Store.SetConcurrencyKeyMaxAsync(key!, 2, Ct)).Should().ThrowAsync<ArgumentException>())
            .Which.Should().BeOfType(expected);
        (await FluentActions.Awaiting(() => Store.SetRateLimitAsync(key!, new RateLimit(1, TimeSpan.FromSeconds(1), RateLimitWindow.Fixed), Ct))
            .Should().ThrowAsync<ArgumentException>()).Which.Should().BeOfType(expected);
        FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", concurrencyKey: key ?? "")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", rateLimitKey: key ?? "")).Should().Throw<ArgumentException>();

        (await Store.GetThrottlesAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task TheLongestKey_AMaxBelowOne_AndACancelledCall_AreJudgedBeforeAnythingIsStored()
    {
        var longest = new string('k', NewJob.MaxThrottleKeyLength);
        (await Store.SetConcurrencyKeyMaxAsync(longest, 1, Ct)).Should().BeTrue();
        new NewJob("PlainJob", "{}", "default", concurrencyKey: longest, rateLimitKey: longest).ConcurrencyKey.Should().Be(longest);
        await FluentActions.Awaiting(() => Store.SetConcurrencyKeyMaxAsync("k", 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => Store.SetConcurrencyKeyMaxAsync("k", -1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new JobClaim("node", ["q"], ["n"], _lease, longRunningLimit: 0)).Should().Throw<ArgumentOutOfRangeException>();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => Store.SetConcurrencyKeyMaxAsync("k", 2, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => Store.SetRateLimitAsync("k", null, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => Store.GetThrottlesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await Store.GetThrottlesAsync(Ct)).Select(s => s.Key).Should().Equal(longest);
    }

    private Task<ClaimedJob?> ClaimAsync(string node, IReadOnlyList<string>? queues = null, int? longRunningLimit = null) =>
        Store.ClaimJobAsync(new JobClaim(node, queues ?? ["default"], ["PlainJob"], _lease, longRunningLimit), Ct);

    private async Task ClaimAndSucceedAsync(JobId expected)
    {
        var claimed = await ClaimAsync("node-a");
        claimed.Should().NotBeNull($"job {expected} is admitted at {_clock.Now:O}");
        claimed!.Job.Id.Should().Be(expected);
        (await Store.MarkJobSucceededAsync(expected, claimed.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
    }

    private async Task<JobId> CreateAsync(
        string queue = "default",
        int priority = 0,
        string? concurrencyKey = null,
        string? rateLimitKey = null,
        bool longRunning = false,
        string name = "PlainJob") =>
        (await Store.CreateJobAsync(
            new NewJob(name, "{}", queue, priority, concurrencyKey: concurrencyKey, rateLimitKey: rateLimitKey, isLongRunning: longRunning),
            "client",
            Ct)).JobId;

    private void AssertUntouched(JobId id, int attempt = 0)
    {
        var job = Store.Job(id);
        (job.State, job.Attempt, job.RetryAt, job.LeaseOwner).Should().Be(
            (JobState.Enqueued, attempt, (DateTimeOffset?)null, (string?)null), "a blocked job waits enqueued, untouched");
        var history = Store.History(id);
        history[^1].To.Should().Be(JobState.Enqueued);
        history.Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(attempt, "waiting counts no attempt");
    }
}
