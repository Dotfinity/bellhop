using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// One unique key raced for across nodes, checked the same way on every store: creates, reschedules and requeues that
/// start at once make exactly one active job hold the key, and every other answer names it. A store that reads the key
/// first and writes after stores two holders once two callers meet in the gap.
/// </summary>
internal static class UniqueKeyRaceChecks
{
    public const string Queue = "unique";

    public const string Name = "PlainJob";

    public const string Key = "invoice-2026-0042";

    public const string Client = "client";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(10);

    private static readonly ImmutableArray<DuplicatePolicy> _policies = [DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NewJob Keyed(DuplicatePolicy policy = DuplicatePolicy.Ignore, TimeSpan? delay = null) =>
        new(Name, "{}", Queue, delay: delay, uniqueKey: Key, duplicatePolicy: policy);

    /// <summary>
    /// Each round, <paramref name="callers"/> callers spread over <paramref name="nodes"/>, under every duplicate policy and no
    /// time, create a job with one key at once: one is created, every other call finds it holding the key, and the store
    /// holds one active job with the key. The holder then finishes in turn by being cancelled, succeeding, being dead-lettered
    /// or being deleted, and the next round finds the key free.
    /// </summary>
    public static async Task ManyCreatesWithOneKey_StoreOneJob_EveryOtherAnswerNamesIt_AndTheKeyIsFreeOnceItFinishesAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var holders = new HashSet<JobId>();
        for (var round = 0; round < rounds; round++)
        {
            var answers = await RaceGate.RunAsync(callers, async c =>
            {
                var policy = _policies[c % _policies.Length];
                try
                {
                    var creation = await nodes[c % nodes.Count].CreateJobAsync(Keyed(policy), $"node-{c}", Ct);
                    (policy == DuplicatePolicy.Error && creation.WasDuplicate).Should().BeFalse("a duplicate under Error is thrown, not answered");
                    return creation;
                }
                catch (DuplicateJobException refused) when (policy == DuplicatePolicy.Error)
                {
                    return new JobCreation(refused.ExistingJobId!, JobCreationOutcome.Duplicate);
                }
            });

            var holder = answers.Where(a => a.Outcome == JobCreationOutcome.Created).Should()
                .ContainSingle("round {0}: one create stores the job, though the key was free", round).Subject.JobId;
            answers.Where(a => a.Outcome != JobCreationOutcome.Created).Should().OnlyContain(
                a => a.Outcome == JobCreationOutcome.Duplicate && a.JobId == holder,
                "round {0}: every other create, whatever its policy, finds {1} holding the key, and none has a time to reschedule", round, holder);
            holders.Add(holder).Should().BeTrue("round {0}: the key was free, so a new job holds it", round);
            await OneActiveHolderAsync(conformance, holder, round);

            await FinishAsync(store, holder, round);
        }
    }

    /// <summary>
    /// Each round, <paramref name="callers"/> callers spread over <paramref name="nodes"/> schedule a job with one key an hour
    /// ahead under ReplaceSchedule at once: one is created scheduled, every other answer reschedules it, and the store holds
    /// that one active job with the key.
    /// </summary>
    public static async Task ManySchedulesWithOneKeyUnderReplaceSchedule_StoreOneScheduledJob_AndEveryOtherAnswerReschedulesItAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            var answers = await RaceGate.RunAsync(
                callers, c => nodes[c % nodes.Count].CreateJobAsync(Keyed(DuplicatePolicy.ReplaceSchedule, TimeSpan.FromHours(1)), $"node-{c}", Ct));

            var holder = answers.Where(a => a.Outcome == JobCreationOutcome.Created).Should()
                .ContainSingle("round {0}: one schedule stores the job, though the key was free", round).Subject.JobId;
            answers.Where(a => a.Outcome != JobCreationOutcome.Created).Should().OnlyContain(
                a => a.Outcome == JobCreationOutcome.Rescheduled && a.JobId == holder,
                "round {0}: every other schedule moves the time of {1}, which is scheduled", round, holder);
            (await store.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Scheduled, "round {0}: a reschedule leaves the job scheduled", round);
            await OneActiveHolderAsync(conformance, holder, round);

            (await store.CancelJobAsync(holder, "operator", Ct))!.Changed.Should().BeTrue();
        }
    }

    /// <summary>
    /// Each round, a finished job holding the key is requeued and jobs with the key are created, from
    /// <paramref name="callers"/> callers spread over <paramref name="nodes"/> at once: exactly one call makes a job active,
    /// a requeue or a create, and every other answer names it or finds the job no longer finished.
    /// </summary>
    public static async Task RequeuesAndCreatesWithOneKeyAtOnce_MakeExactlyOneJobActiveAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var finished = (await store.CreateJobAsync(Keyed(), Client, Ct)).JobId;
        await SucceedAsync(store, finished);
        for (var round = 0; round < rounds; round++)
        {
            var answers = await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    var on = nodes[c % nodes.Count];
                    return c % 2 == 0
                        ? (Requeue: await on.RequeueJobAsync(finished, $"node-{c}", null, Ct), Create: (JobCreation?)null)
                        : (Requeue: (JobRequeue?)null, Create: await on.CreateJobAsync(Keyed(), $"node-{c}", Ct));
                });

            var requeued = answers.Where(a => a.Requeue?.Outcome == JobRequeueOutcome.Requeued).ToList();
            var created = answers.Where(a => a.Create?.Outcome == JobCreationOutcome.Created).ToList();
            (requeued.Count + created.Count).Should().Be(1, "round {0}: the key was free, and exactly one call may make a job active with it", round);
            var holder = requeued.Count == 1 ? finished : created[0].Create!.JobId;
            answers.Select(a => a.Create).OfType<JobCreation>().Where(c => c.Outcome != JobCreationOutcome.Created).Should()
                .OnlyContain(c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == holder, "round {0}: every other create finds {1} holding the key", round, holder);
            answers.Select(a => a.Requeue).OfType<JobRequeue>().Where(r => r.Outcome != JobRequeueOutcome.Requeued).Should().OnlyContain(
                r => requeued.Count == 1 ? r.Outcome == JobRequeueOutcome.StateRefused : r.Outcome == JobRequeueOutcome.KeyHeld && r.KeyHolderId == holder,
                "round {0}: every other requeue finds the job enqueued again, or the key held by {1}", round, holder);
            await OneActiveHolderAsync(conformance, holder, round);

            await SucceedAsync(store, holder);
            finished = holder;
        }
    }

    private static async Task OneActiveHolderAsync(ConformanceStore conformance, JobId holder, int round)
    {
        var active = (await conformance.ReadAllJobsAsync(Ct))
            .Where(j => j.UniqueKey == Key && j.State is not (JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled))
            .Select(j => j.Id);
        active.Should().Equal([holder], "round {0}: the store never holds two active jobs with one key", round);
    }

    private static async Task SucceedAsync(IJobStore store, JobId id)
    {
        var claim = (await store.ClaimJobByIdAsync(id, "runner", _lease, Ct)).Claimed;
        claim.Should().NotBeNull("job {0} is enqueued", id);
        (await store.EndRunAsync(id, claim!.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
    }

    private static async Task FinishAsync(IJobStore store, JobId holder, int round)
    {
        switch (round % 4)
        {
            case 0:
                (await store.CancelJobAsync(holder, "operator", Ct))!.Changed.Should().BeTrue();
                break;
            case 1:
                await SucceedAsync(store, holder);
                break;
            case 2:
                var claim = (await store.ClaimJobByIdAsync(holder, "runner", _lease, Ct)).Claimed!;
                (await store.EndRunAsync(holder, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))
                    .Should().NotBeNull();
                break;
            default:
                (await store.DeleteJobAsync(holder, "operator", Ct)).Should().NotBeNull();
                break;
        }
    }
}
