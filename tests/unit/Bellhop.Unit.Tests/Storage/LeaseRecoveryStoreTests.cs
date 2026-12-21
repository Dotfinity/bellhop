using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>The store taking back jobs whose lease has passed by its own clock, and fencing the runs that lost them.</summary>
public sealed class LeaseRecoveryStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "REQ-123")]
    public async Task LeasePassed_WithAttemptsLeft_ReturnsTheJobToEnqueued_KeepingTheAttempt_AndRecordsInterruptedByTheRecoveringNode()
    {
        var (store, clock, id, first) = await ClaimedAsync();
        clock.Now = first.Job.LeaseExpiresAt!.Value.AddTicks(1);

        var recovered = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);

        recovered.Should().ContainSingle().Which.Should().BeEquivalentTo(store.Job(id), "the call returns the job as it left it");
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be((JobState.Enqueued, 1, (string?)null, (DateTimeOffset?)null));
        var interrupted = store.History(id)[^1];
        (interrupted.From, interrupted.To, interrupted.Reason, interrupted.Node, interrupted.At, interrupted.Failure).Should().Be(
            (JobState.Processing, JobState.Enqueued, JobTransitionReason.Interrupted, "node-b", clock.Now, (JobFailure?)null));

        var second = await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct);

        (second!.Job.Attempt, second.Job.LeaseOwner).Should().Be((2, "node-b"), "the interrupted attempt stays counted");
        second.LeaseToken.Should().NotBe(first.LeaseToken);
    }

    [Theory]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "INV-116")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LeasePassed_AtTheLastAttempt_DeadLettersTheJob_WhichIsNeverClaimedAgain(int maxAttempts)
    {
        var (store, clock, id, claimed) = await ClaimedAsync(maxAttempts);
        for (var attempt = 1; attempt < maxAttempts; attempt++)
        {
            clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
            (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Should().ContainSingle().Which.State.Should().Be(JobState.Enqueued);
            claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct))!;
        }

        clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        var recovered = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);

        recovered.Should().ContainSingle().Which.State.Should().Be(JobState.DeadLettered);
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be((JobState.DeadLettered, maxAttempts, (string?)null, (DateTimeOffset?)null));
        var last = store.History(id)[^1];
        (last.From, last.To, last.Reason, last.Node, last.At, last.Failure).Should().Be(
            (JobState.Processing, JobState.DeadLettered, JobTransitionReason.Interrupted, "node-b", clock.Now, (JobFailure?)null));
        (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct)).Should().BeNull("a dead-lettered job does not run again");
        (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Should().BeEmpty("the job is no longer processing");
    }

    [Theory]
    [Trait("Req", "INV-104")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [InlineData(-1, 5, false)]
    [InlineData(0, 5, false)]
    [InlineData(1, 5, true)]
    [InlineData(-1, 1, false)]
    [InlineData(0, 1, false)]
    [InlineData(1, 1, true)]
    public async Task LeaseIsRecovered_OnlyOnceTheStoresClockIsPastItsEnd(int ticksPastTheEnd, int maxAttempts, bool recovered)
    {
        var (store, clock, id, claimed) = await ClaimedAsync(maxAttempts);
        clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddTicks(ticksPastTheEnd);

        var moved = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);

        moved.Select(j => j.Id).Should().Equal(recovered ? new[] { id } : [], "a lease ending exactly now has not passed");
        store.Job(id).State.Should().Be(recovered ? (maxAttempts > 1 ? JobState.Enqueued : JobState.DeadLettered) : JobState.Processing);
    }

    [Fact]
    [Trait("Req", "INV-104")]
    [Trait("Req", "REQ-126")]
    public async Task JobRenewedInTime_IsNeverRecovered_HoweverLongItRuns()
    {
        var (store, clock, id, claimed) = await ClaimedAsync();

        for (var i = 0; i < 30; i++)
        {
            clock.Now = clock.Now.Add(_lease / 3);
            (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().NotBeNull();
            (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Should().BeEmpty();
        }

        var job = store.Job(id);
        (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, "node-a", 1));
        (clock.Now - claimed.Job.LeaseExpiresAt!.Value).Should().BeGreaterThan(_lease * 8, "the job ran for ten leases");
        store.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Interrupted);
    }

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-117")]
    public async Task StaleRun_AfterTheJobWasRecoveredAndClaimedElsewhere_CannotRenewSucceedOrFail_AndTheJobIsUnchanged()
    {
        var (store, clock, id, a) = await ClaimedAsync();
        clock.Now = a.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        var b = (await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct))!;
        var before = Shape(store, id);

        (await store.RenewLeaseAsync(id, a.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.MarkJobSucceededAsync(id, a.LeaseToken, "node-a", null, null, Ct)).Should().BeNull();
        (await store.MarkJobFailedAsync(id, a.LeaseToken, "node-a", Failure(), TimeSpan.FromSeconds(10), JobTransitionReason.Failed, null, Ct))
            .Should().BeNull();

        Shape(store, id).Should().Be(before, "a stale run's writes change nothing");
        (before.State, before.LeaseOwner, before.LeaseExpiresAt).Should().Be((JobState.Processing, "node-b", b.Job.LeaseExpiresAt));
        (await store.MarkJobSucceededAsync(id, b.LeaseToken, "node-b", null, null, Ct)).Should().NotBeNull("the current run still ends the job");
    }

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-133")]
    public async Task StaleRun_OfAJobDeadLetteredOnLeaseExpiry_CannotRenewSucceedOrFail()
    {
        var (store, clock, id, a) = await ClaimedAsync(maxAttempts: 1);
        clock.Now = a.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        var before = Shape(store, id);

        (await store.RenewLeaseAsync(id, a.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.MarkJobSucceededAsync(id, a.LeaseToken, "node-a", null, null, Ct)).Should().BeNull();
        (await store.MarkJobFailedAsync(id, a.LeaseToken, "node-a", Failure(), null, JobTransitionReason.AttemptsExhausted, null, Ct))
            .Should().BeNull();

        Shape(store, id).Should().Be(before);
        before.State.Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "INV-114")]
    public async Task Recovery_RunsDuringMaintenanceAndQueuePauses_WhileNothingIsClaimed()
    {
        var (store, clock, id, claimed) = await ClaimedAsync();
        await store.SetMaintenanceAsync(true, Ct);
        await store.SetQueuePausedAsync("default", true, Ct);
        clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);

        (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Should().ContainSingle();

        store.Job(id).State.Should().Be(JobState.Enqueued);
        (await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct)).Should().BeNull("maintenance stops claims");
        await store.SetMaintenanceAsync(false, Ct);
        (await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct)).Should().BeNull("the queue is still paused");
        await store.SetQueuePausedAsync("default", false, Ct);
        (await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct))!.Job.Id.Should().Be(id);
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    public async Task RecoveredJob_WaitsBehindTheJobsOfItsPriorityAlreadyEnqueued()
    {
        var (store, clock, recoveredId, claimed) = await ClaimedAsync();
        var waiting = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var urgent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 5), "client", Ct)).JobId;
        clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        var claim = new JobClaim("node-b", ["default"], ["PlainJob"], _lease);

        var order = new List<JobId>();
        while (await store.ClaimJobAsync(claim, Ct) is { } next)
        {
            order.Add(next.Job.Id);
        }

        order.Should().Equal(urgent, waiting, recoveredId);
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "LIV-101")]
    public async Task Recovery_TakesTheLeasesThatEndedFirst_UpToMaxCount_AndTheNextCallTakesTheRest()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        var ids = new List<JobId>();
        // Claimed with leases of 50, 40, 30 and 30 s, so they end in the reverse order, the last two together.
        foreach (var seconds in new[] { 50, 40, 30, 30 })
        {
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
            ids.Add((await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], TimeSpan.FromSeconds(seconds)), Ct))!.Job.Id);
        }

        clock.Now = ConformanceTime.Start.AddMinutes(1);
        var tied = ids.Skip(2).Order(Comparer<JobId>.Create((x, y) => string.CompareOrdinal(x.Value, y.Value)));

        var first = await store.RecoverExpiredLeasesAsync(3, "node-b", Ct);
        var rest = await store.RecoverExpiredLeasesAsync(3, "node-b", Ct);

        first.Select(j => j.Id).Should().Equal(tied.Append(ids[1]), "ties are taken in id order");
        rest.Select(j => j.Id).Should().Equal(ids[0]);
        (await store.RecoverExpiredLeasesAsync(3, "node-b", Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task Recovery_RejectsAnInvalidCount_OrNode_AndHonoursCancellation()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RecoverExpiredLeasesAsync(0, "node-b", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RecoverExpiredLeasesAsync(1, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RecoverExpiredLeasesAsync(1, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.RecoverExpiredLeasesAsync(1, "node-b", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "INV-116")]
    public async Task NodesRecoveringAtOnce_TakeEachJobBackOnce_AndLeaveClaimsMadeAfterTheRecoveryAlone()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        var ids = new List<JobId>();
        for (var i = 0; i < 300; i++)
        {
            ids.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: i % 3 == 0 ? 1 : 5), "client", Ct)).JobId);
            await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct);
        }

        clock.Now = ConformanceTime.Start + _lease + TimeSpan.FromSeconds(1);
        var recovered = new ConcurrentQueue<(string Node, JobInfo Job)>();
        var claimed = new ConcurrentQueue<ClaimedJob>();
        var recoverersDone = 0;
        using var start = new Barrier(10);
        var recoverers = Enumerable.Range(0, 8).Select(n => Task.Run(
            async () =>
            {
                start.SignalAndWait(Ct);
                while (await store.RecoverExpiredLeasesAsync(7, $"node-{n}", Ct) is { Count: > 0 } batch)
                {
                    foreach (var job in batch)
                    {
                        recovered.Enqueue(($"node-{n}", job));
                    }
                }

                Interlocked.Increment(ref recoverersDone);
            },
            Ct));
        var claimers = Enumerable.Range(0, 2).Select(n => Task.Run(
            async () =>
            {
                var claim = new JobClaim($"claimer-{n}", ["default"], ["PlainJob"], _lease);
                start.SignalAndWait(Ct);
                while (true)
                {
                    var done = Volatile.Read(ref recoverersDone) == 8;
                    if (await store.ClaimJobAsync(claim, Ct) is { } job)
                    {
                        claimed.Enqueue(job);
                    }
                    else if (done)
                    {
                        return;
                    }
                }
            },
            Ct));

        await Task.WhenAll(recoverers.Concat(claimers));

        recovered.Select(r => r.Job.Id).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(ids, "every expired lease is taken back once");
        foreach (var (node, job) in recovered)
        {
            var interrupted = store.History(job.Id).Where(t => t.Reason == JobTransitionReason.Interrupted).Should().ContainSingle().Subject;
            interrupted.Node.Should().Be(node);
            var expected = job.MaxAttempts > 1 ? JobState.Enqueued : JobState.DeadLettered;
            (interrupted.To, job.State).Should().Be((expected, expected), "exactly one of the two rules decides each expired lease");
        }

        claimed.Should().HaveCount(ids.Count(id => store.Job(id).MaxAttempts > 1), "every job enqueued again is claimed");
        foreach (var claim in claimed)
        {
            var job = store.Job(claim.Job.Id);
            (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, claim.Job.LeaseOwner, 2), "a claim made after the recovery is untouched");
        }
    }

    [Fact]
    [Trait("Req", "INV-104")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-105")]
    public async Task RandomClaimsRenewalsWritesClockMovesAndRecoveries_NeverRecoverALiveLease_NorLetAStaleWriteChangeTheJob()
    {
        string[] nodes = ["node-a", "node-b"];
        var recoveries = 0;
        var refusals = 0;
        await RandomCases.ForAllAsync(40, async random =>
        {
            var clock = new ManualClock(ConformanceTime.Start);
            var store = new InMemoryJobStore(clock);
            var ids = new List<JobId>();
            for (var i = 0; i < 4; i++)
            {
                ids.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: random.Next(1, 4)), "client", Ct)).JobId);
            }

            var current = new Dictionary<JobId, string>();
            var issued = new List<(JobId Job, string Token)>();
            for (var step = 0; step < 150; step++)
            {
                var before = ids.ToDictionary(id => id, id => Shape(store, id));
                switch (random.Next(7))
                {
                    case 0:
                    {
                        var node = random.Pick(nodes);
                        var lease = TimeSpan.FromSeconds(random.Next(5, 60));
                        if (await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], lease), Ct) is { } claim)
                        {
                            before[claim.Job.Id].State.Should().Be(JobState.Enqueued, "a job is claimed only while no claim holds it");
                            current[claim.Job.Id] = claim.LeaseToken;
                            issued.Add((claim.Job.Id, claim.LeaseToken));
                        }

                        break;
                    }

                    case 1 or 2 when issued.Count > 0:
                    {
                        var (id, token) = random.Pick(issued);
                        var accepted = before[id].State == JobState.Processing && current[id] == token;
                        var answer = random.Next(3) switch
                        {
                            0 => await store.RenewLeaseAsync(id, token, _lease, Ct) is not null,
                            1 => await store.MarkJobSucceededAsync(id, token, random.Pick(nodes), null, null, Ct) is not null,
                            _ => await store.MarkJobFailedAsync(
                                id, token, random.Pick(nodes), Failure(), TimeSpan.FromSeconds(random.Next(1, 30)), JobTransitionReason.Failed, null, Ct) is not null,
                        };
                        answer.Should().Be(accepted, "only the current run of a processing job may write");
                        if (!accepted)
                        {
                            refusals++;
                            Shape(store, id).Should().Be(before[id], "a refused write leaves the job unchanged");
                        }

                        break;
                    }

                    case 3:
                        clock.Now += TimeSpan.FromSeconds(random.Next(0, 40));
                        break;

                    case 4 when ids.Select(id => before[id].LeaseExpiresAt).OfType<DateTimeOffset>().ToList() is { Count: > 0 } ends:
                        // Lands exactly on a lease's end, where that lease has not passed yet.
                        clock.Now = random.Pick(ends);
                        break;

                    case 5:
                        await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), random.Pick(nodes), Ct);
                        break;

                    default:
                    {
                        var now = clock.Now;
                        var maxCount = random.Next(1, 5);
                        var expired = ids.Where(id => before[id] is { State: JobState.Processing, LeaseExpiresAt: { } end } && end < now).ToList();
                        var node = random.Pick(nodes);

                        var moved = (await store.RecoverExpiredLeasesAsync(maxCount, node, Ct)).Select(j => j.Id).ToList();
                        recoveries += moved.Count;

                        moved.Should().HaveCount(Math.Min(maxCount, expired.Count), "every passed lease is taken back, up to the count");
                        moved.Except(expired).Should().BeEmpty("only a lease that has passed by the store's clock is taken back");
                        foreach (var id in ids)
                        {
                            var after = Shape(store, id);
                            if (!moved.Contains(id))
                            {
                                after.Should().Be(before[id]);
                                continue;
                            }

                            var expected = before[id].Attempt < store.Job(id).MaxAttempts ? JobState.Enqueued : JobState.DeadLettered;
                            after.Should().Be(new JobShape(expected, before[id].Attempt, null, null, null, before[id].Transitions + 1));
                            var last = store.History(id)[^1];
                            (last.From, last.To, last.Reason, last.Node, last.At).Should().Be(
                                (JobState.Processing, expected, JobTransitionReason.Interrupted, node, now));
                        }

                        break;
                    }
                }

                foreach (var id in ids)
                {
                    if (Shape(store, id) is var after && after.State != before[id].State)
                    {
                        after.Transitions.Should().Be(before[id].Transitions + 1, "each change of state is recorded");
                    }
                }
            }
        });

        (recoveries, refusals).Should().Match<(int Recoveries, int Refusals)>(c => c.Recoveries > 50 && c.Refusals > 50, "the runs exercise both rules");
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
