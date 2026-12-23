using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Claims racing across nodes, checked the same way on every store: many claimers drain one queue, many claim one job,
/// and recovery on many nodes takes expired leases back, each round judged by what the calls returned and what the store
/// then holds. A store that checks and claims in two steps claims a job twice once two callers meet in the gap.
/// </summary>
internal static class ClaimRaceChecks
{
    /// <summary>The queue every check's jobs wait in.</summary>
    public const string Queue = "claimed";

    public const string Name = "PlainJob";

    /// <summary>The node every job is created by.</summary>
    public const string Client = "client";

    /// <summary>A lease no check outlasts, so a claim's lease ends only when a check ends it.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NewJob Job(int maxAttempts = 5) => new(Name, "{}", Queue, maxAttempts: maxAttempts);

    public static JobClaim Claim(string node) => new(node, [Queue], [Name], Lease);

    /// <summary>
    /// Each round, <paramref name="claimers"/> claimers spread over <paramref name="nodes"/> start at once and claim from one
    /// queue until it is empty: every job of the round is claimed exactly once, by the claimer the store answered, under a
    /// lease token no other claim of the run got.
    /// </summary>
    public static async Task ManyClaimersDrainingOneQueue_ClaimEveryJobExactlyOnce_UnderATokenOfItsOwnAsync(
        IReadOnlyList<IJobStore> nodes, int claimers, int jobsPerRound, int rounds)
    {
        var store = nodes[0];
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < rounds; round++)
        {
            var created = new List<JobId>();
            for (var i = 0; i < jobsPerRound; i++)
            {
                created.Add((await store.CreateJobAsync(Job(), Client, Ct)).JobId);
            }

            var drains = await RaceGate.RunAsync(
                claimers,
                async c =>
                {
                    var node = $"worker-{c}";
                    var claimed = new List<(string Node, ClaimedJob Claim)>();
                    while (await nodes[c % nodes.Count].ClaimJobAsync(Claim(node), Ct) is { } claim)
                    {
                        claimed.Add((node, claim));
                    }

                    return claimed;
                });
            var claims = drains.SelectMany(c => c).ToList();

            claims.Select(c => c.Claim.Job.Id).Should().OnlyHaveUniqueItems("round {0}: no job is claimed twice", round)
                .And.BeEquivalentTo(created, "round {0}: every job of the round is claimed, and only those", round);
            foreach (var (node, claim) in claims)
            {
                tokens.Add(claim.LeaseToken).Should().BeTrue("round {0}: the store never issues a lease token twice", round);
                var job = await store.GetJobAsync(claim.Job.Id, Ct);
                (job!.State, job.LeaseOwner, job.Attempt).Should().Be(
                    (JobState.Processing, node, 1), "round {0}: job {1} is held by the one claimer the store gave it to", round, claim.Job.Id);
            }
        }
    }

    /// <summary>
    /// Each round, <paramref name="claimers"/> callers spread over <paramref name="nodes"/> start at once on one enqueued
    /// job, half claiming it by id and half claiming from its queue: exactly one gets it, every other claim by id answers
    /// not enqueued, and the job holds that one claim.
    /// </summary>
    public static async Task ManyCallersClaimingOneJob_ByIdOrFromItsQueue_GiveItToExactlyOneAsync(IReadOnlyList<IJobStore> nodes, int claimers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            var id = (await store.CreateJobAsync(Job(), Client, Ct)).JobId;
            var answers = await RaceGate.RunAsync(
                claimers,
                async c =>
                {
                    var (node, on) = ($"node-{c}", nodes[c % nodes.Count]);
                    if (c % 2 == 0)
                    {
                        var byId = await on.ClaimJobByIdAsync(id, node, Lease, Ct);
                        return (Node: node, ById: (JobClaimByIdOutcome?)byId.Outcome, Claim: byId.Claimed);
                    }

                    return (Node: node, ById: null, Claim: await on.ClaimJobAsync(Claim(node), Ct));
                });

            var winner = answers.Where(a => a.Claim is not null).Should().ContainSingle("round {0}: one claim gets job {1}", round, id).Subject;
            winner.Claim!.Job.Id.Should().Be(id, "round {0}: the queue holds no other enqueued job", round);
            answers.Where(a => a.Claim is null && a.ById is not null).Select(a => a.ById).Should()
                .OnlyContain(o => o == JobClaimByIdOutcome.NotEnqueued, "round {0}: once one claim took it, the job is no longer enqueued", round);
            var job = await store.GetJobAsync(id, Ct);
            (job!.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, winner.Node, 1), "round {0}", round);
            (await store.GetJobHistoryAsync(id, Ct))!.Count(t => t.Reason == JobTransitionReason.Claimed)
                .Should().Be(1, "round {0}: the store recorded one claim of job {1}", round, id);
        }
    }

    /// <summary>
    /// Each round, claimed jobs are not taken back while their leases last; once the leases end, recovery started at once on
    /// every node takes each job back exactly once: one below its max attempts to enqueued, one that reached them to dead
    /// lettered, both recorded as interrupted with no failure.
    /// </summary>
    public static async Task ExpiredLeases_AreTakenBackOnce_ByRecoveryOnManyNodesAtOnce_AndLiveOnesNeverAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int jobsPerRound, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            // The last job of each round has used its only attempt, so recovery dead-letters it.
            var claimed = new List<(JobId Id, int MaxAttempts)>();
            for (var i = 0; i < jobsPerRound; i++)
            {
                var maxAttempts = i == jobsPerRound - 1 ? 1 : 5;
                var id = (await store.CreateJobAsync(Job(maxAttempts), Client, Ct)).JobId;
                (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed.Should().NotBeNull();
                claimed.Add((id, maxAttempts));
            }

            (await store.RecoverExpiredLeasesAsync(100, "sweeper", Ct)).Should().BeEmpty("round {0}: every lease still lasts", round);
            foreach (var (id, _) in claimed)
            {
                await conformance.ExpireLeaseAsync(id, Ct);
            }

            var sweeps = await RaceGate.RunAsync(
                nodes.Count,
                async n =>
                {
                    var moved = new List<JobInfo>();
                    while (await nodes[n].RecoverExpiredLeasesAsync(2, $"sweeper-{n}", Ct) is { Count: > 0 } recovered)
                    {
                        moved.AddRange(recovered);
                    }

                    return moved;
                });
            var taken = sweeps.SelectMany(m => m).ToList();

            taken.Select(j => j.Id).Should().OnlyHaveUniqueItems("round {0}: each expired job is taken back once", round)
                .And.BeEquivalentTo(claimed.Select(c => c.Id), "round {0}: every expired job is taken back, and only those", round);
            foreach (var (id, maxAttempts) in claimed)
            {
                var job = await store.GetJobAsync(id, Ct);
                var expected = maxAttempts == 1 ? JobState.DeadLettered : JobState.Enqueued;
                (job!.State, job.Attempt).Should().Be((expected, 1), "round {0}: job {1} keeps its attempt number", round, id);
                var last = (await store.GetJobHistoryAsync(id, Ct))![^1];
                (last.To, last.Reason, last.Failure).Should().Be((expected, JobTransitionReason.Interrupted, (JobFailure?)null), "round {0}", round);
                last.Node.Should().StartWith("sweeper-", "round {0}: the node that took it back is recorded", round);
            }

            // The enqueued ones are run to the end, so no lease of this round is left for the next round's expiry to end.
            foreach (var (id, maxAttempts) in claimed.Where(c => c.MaxAttempts > 1))
            {
                var again = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!;
                (await store.EndRunAsync(id, again.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            }
        }
    }

    /// <summary>
    /// Once recovery took a job back, the token of the claim whose lease ended no longer renews, completes, fails or releases
    /// it, and the next claim's new token does, while the old one is still refused.
    /// </summary>
    public static async Task OnceRecoveryTookAJobBack_TheOldTokenNoLongerRenewsCompletesFailsOrReleasesIt_ButTheNextClaimsDoesAsync(
        ConformanceStore conformance)
    {
        var store = conformance.Store;
        var id = (await store.CreateJobAsync(Job(), Client, Ct)).JobId;
        var old = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!.LeaseToken;
        await conformance.ExpireLeaseAsync(id, Ct);
        (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Select(j => j.Id).Should().Equal([id]);
        var history = (await store.GetJobHistoryAsync(id, Ct))!.Count;

        await RefusedAsync(store, id, old, "the job was taken back");
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "no stale write moved the job");
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(history, "no stale write recorded a transition");

        var next = (await store.ClaimJobByIdAsync(id, "runner-2", Lease, Ct)).Claimed!;
        next.LeaseToken.Should().NotBe(old, "a store never issues the same lease token twice");
        await RefusedAsync(store, id, old, "another claim holds the job");
        (await store.RenewLeaseAsync(id, next.LeaseToken, Lease, Ct)).Should().NotBeNull("the new claim holds the job");
        (await store.EndRunAsync(id, next.LeaseToken, "runner-2", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("the new claim holds the job");
        var job = await store.GetJobAsync(id, Ct);
        (job!.State, job.Attempt).Should().Be((JobState.Succeeded, 2));
    }

    /// <summary>
    /// Once recovery took a job back and another node's store claimed it again, each write the run that lost its lease may
    /// still send with its token, on the store that claimed it (an end, a release, a progress write or a renewal), is
    /// refused, and leaves the job, its history and its result exactly as the new claim holds them; the new claim then
    /// renews and completes as usual. Each write gets a round and a job of its own, so each meets a store that still
    /// remembers the old run: one that does must not take a record held under another token for one it has to keep the
    /// old run's outcome in.
    /// </summary>
    public static async Task OnceAnotherNodeReclaimedAJob_EveryWriteUnderTheOldTokenIsRefused_AndLeavesTheReclaimsRecordAsItWasAsync(
        ConformanceStore conformance)
    {
        var store = conformance.Store;
        var other = await conformance.OpenNodeAsync(Ct);
        var results = (await store.GetCapabilitiesAsync(Ct)).HasFlag(StoreCapabilities.ResultStorage);
        List<(string Write, Func<JobId, string, Task<bool>> Accepted)> writes =
        [
            ("succeed", async (id, old) => await store.EndRunAsync(id, old, "runner", RunOutcome.Succeeded(), Ct) is not null),
            ("retry", async (id, old) => await store.EndRunAsync(id, old, "runner", RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct) is not null),
            ("dead-letter", async (id, old) => await store.EndRunAsync(id, old, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.AttemptsExhausted), Ct) is not null),
            ("cancel", async (id, old) => await store.EndRunAsync(id, old, "runner", RunOutcome.Cancelled(), Ct) is not null),
            ("release", async (id, old) => await store.EndRunAsync(id, old, "runner", RunOutcome.HandedBack, Ct) is not null),
            ("set progress", (id, old) => store.SetJobProgressAsync(id, old, 0.5, "half way", Ct)),
            ("renew", async (id, old) => await store.RenewLeaseAsync(id, old, Lease, Ct) is not null),
        ];
        if (results)
        {
            writes.Insert(1, ("succeed with a result", async (id, old) =>
                await store.EndRunAsync(id, old, "runner", RunOutcome.Succeeded(result: StoredResult.Of("{\"Sum\":3}")), Ct) is not null));
        }

        foreach (var (write, accepted) in writes)
        {
            var id = (await store.CreateJobAsync(Job(), Client, Ct)).JobId;
            var old = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!.LeaseToken;
            await conformance.ExpireLeaseAsync(id, Ct);
            (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Select(j => j.Id).Should().Equal([id], "{0}: only this round's lease has ended", write);
            var next = (await other.ClaimJobByIdAsync(id, "runner-2", Lease, Ct)).Claimed!;
            var job = (await store.GetJobAsync(id, Ct))!;
            var history = (await store.GetJobHistoryAsync(id, Ct))!;
            (job.State, job.LeaseOwner).Should().Be((JobState.Processing, "runner-2"), "{0}: the other node's claim holds the job", write);

            (await accepted(id, old)).Should().BeFalse("{0} under the old token is refused: another node's claim holds the job", write);

            (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(job, "{0} under the old token leaves the job as the new claim holds it", write);
            (await store.GetJobHistoryAsync(id, Ct)).Should().BeEquivalentTo(history, o => o.WithStrictOrdering(), "{0} under the old token records no transition", write);
            if (results)
            {
                (await store.GetJobResultAsync(id, Ct)).Should().BeNull("{0} under the old token stores no result, and the job has not succeeded", write);
            }

            // The round ends with no lease held, so the next round's expiry ends only its own job's lease.
            (await other.RenewLeaseAsync(id, next.LeaseToken, Lease, Ct)).Should().NotBeNull("{0}: the new claim holds the job", write);
            (await other.EndRunAsync(id, next.LeaseToken, "runner-2", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("{0}: the new claim holds the job", write);
            var done = (await store.GetJobAsync(id, Ct))!;
            (done.State, done.Attempt).Should().Be((JobState.Succeeded, 2), write);
            var last = (await store.GetJobHistoryAsync(id, Ct))!;
            last.Should().HaveCount(history.Count + 1, "{0}: the new claim's success is the one transition after the snapshot", write);
            (last[^1].From, last[^1].To, last[^1].Reason, last[^1].Node).Should().Be(
                (JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, "runner-2"), write);
        }
    }

    /// <summary>
    /// Once a running job's cancellation is requested, a retry, a timeout and a hand-back end it cancelled in the same write,
    /// with the attempt's failure, the run's parameters and its continuations cancelled with it. A success still succeeds,
    /// and a permanent failure still dead-letters. Without a request, each ends as asked, and a cancellation is refused.
    /// </summary>
    public static async Task ARequestedCancellation_TakesPrecedenceOverARetryATimeoutAndAHandBack_ButNotOverASuccessOrAPermanentFailureAsync(
        ConformanceStore conformance)
    {
        var store = conformance.Store;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["step"] = "7" };
        var failure = ConformanceJobs.Failure;
        (string Run, RunOutcome Outcome, JobState Requested)[] ends =
        [
            ("a retry", RunOutcome.Failed(failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, parameters), JobState.Cancelled),
            ("a timeout to be retried", RunOutcome.Failed(failure, TimeSpan.FromMinutes(1), JobTransitionReason.Timeout, parameters), JobState.Cancelled),
            ("a retry past the latest time", RunOutcome.Failed(failure, TimeSpan.MaxValue, JobTransitionReason.Failed, parameters), JobState.Cancelled),
            ("a last timeout", RunOutcome.Failed(failure, null, JobTransitionReason.Timeout, parameters), JobState.Cancelled),
            ("a hand-back", RunOutcome.HandedBack, JobState.Cancelled),
            ("a last attempt's failure", RunOutcome.Failed(failure, null, JobTransitionReason.AttemptsExhausted, parameters), JobState.DeadLettered),
            ("a declined retry", RunOutcome.Failed(failure, null, JobTransitionReason.RetryDeclined, parameters), JobState.DeadLettered),
            ("a permanent failure", RunOutcome.Failed(failure, null, JobTransitionReason.PermanentFailure, parameters), JobState.DeadLettered),
            ("a success", RunOutcome.Succeeded(parameters), JobState.Succeeded),
            ("a cancellation", RunOutcome.Cancelled(failure, parameters), JobState.Cancelled),
        ];
        foreach (var (run, outcome, requested) in ends)
        {
            foreach (var isRequested in new[] { true, false })
            {
                var because = $"{run}, cancellation {(isRequested ? "requested" : "not requested")}";
                var id = (await store.CreateJobAsync(Job(), Client, Ct)).JobId;
                var after = new NewJob(Name, "{}", Queue, parentId: id);
                var continuation = (await store.CreateContinuationAsync(after, ContinuationCondition.OnCompletion, Client, Ct))!.JobId;
                var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "runner", Lease);
                if (isRequested)
                {
                    (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue(because);
                }

                if (!isRequested && outcome.RetryDelay == TimeSpan.MaxValue)
                {
                    var end = () => store.EndRunAsync(id, claimed.LeaseToken, "runner", outcome, Ct);
                    await end.Should().ThrowAsync<ArgumentOutOfRangeException>(because);
                    (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Processing, because);
                    continue;
                }

                var ended = await store.EndRunAsync(id, claimed.LeaseToken, "runner", outcome, Ct);

                var job = (await store.GetJobAsync(id, Ct))!;
                var last = (await store.GetJobHistoryAsync(id, Ct))![^1];
                if (!isRequested && outcome.State == JobState.Cancelled)
                {
                    ended.Should().BeNull(because);
                    job.State.Should().Be(JobState.Processing, because);
                    continue;
                }

                var expected = isRequested ? requested : outcome.State;
                ended.Should().NotBeNull(because);
                ended!.State.Should().Be(expected, because);
                (job.State, job.LeaseOwner).Should().Be((expected, null), because);
                job.Attempt.Should().Be(expected == JobState.Enqueued ? 0 : 1, "{0}: only a run handed back is not counted", because);
                (job.RetryAt is not null).Should().Be(expected == JobState.Failed, because);
                (last.From, last.To, last.Node).Should().Be((JobState.Processing, expected, "runner"), because);
                last.Reason.Should().Be(expected == JobState.Cancelled ? JobTransitionReason.Cancelled : outcome.Reason, because);
                last.Failure?.Message.Should().Be(outcome.Failure?.Message, because);
                job.Parameters.Should().BeEquivalentTo(outcome.Parameters ?? new Dictionary<string, string>(), because);

                var resolved = ended.Continuations.Jobs.Select(j => (j.Id, j.State)).ToList();
                if (expected is JobState.Failed or JobState.Enqueued)
                {
                    resolved.Should().BeEmpty("{0}: the job is not finished", because);
                }
                else
                {
                    resolved.Should().Equal([(continuation, expected == JobState.Cancelled ? JobState.Cancelled : JobState.Enqueued)], because);
                }
            }
        }
    }

    /// <summary>
    /// Each round, a job's cancellation is requested on one node while another writes its retry: whichever comes first, the
    /// run ends once and the job ends cancelled, so no request is lost to the retry.
    /// </summary>
    public static async Task ACancellationRacingARetry_EndsTheRunOnce_AndTheJobCancelledAsync(IReadOnlyList<IJobStore> nodes, int rounds)
    {
        var store = nodes[0];
        var retry = RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed);
        for (var round = 0; round < rounds; round++)
        {
            var id = (await store.CreateJobAsync(Job(), Client, Ct)).JobId;
            var claimed = await ConformanceJobs.ClaimByIdAsync(store, id, "runner", Lease);

            var answered = await RaceGate.RunAsync(
                2,
                async c => c == 0
                    ? (await nodes[0].EndRunAsync(id, claimed.LeaseToken, "runner", retry, Ct))?.State
                    : (await nodes[^1].CancelJobAsync(id, "operator", Ct))?.Job.State);

            answered[0].Should().BeOneOf([JobState.Failed, JobState.Cancelled], "round {0}: the run was held, so its end is written", round);
            (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Cancelled, "round {0}: the request is honoured", round);
            (await store.GetJobHistoryAsync(id, Ct))!.Count(t => t.From == JobState.Processing).Should().Be(1, "round {0}: the run ends once", round);
        }
    }

    private static async Task RefusedAsync(IJobStore store, JobId id, string token, string because)
    {
        (await store.RenewLeaseAsync(id, token, Lease, Ct)).Should().BeNull("the old token cannot renew: {0}", because);
        (await store.EndRunAsync(id, token, "runner", RunOutcome.Succeeded(), Ct)).Should().BeNull("the old token cannot complete: {0}", because);
        (await store.EndRunAsync(id, token, "runner", RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct))
            .Should().BeNull("the old token cannot retry: {0}", because);
        (await store.EndRunAsync(id, token, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))
            .Should().BeNull("the old token cannot dead-letter: {0}", because);
        (await store.EndRunAsync(id, token, "runner", RunOutcome.HandedBack, Ct)).Should().BeNull("the old token cannot release: {0}", because);
    }
}
