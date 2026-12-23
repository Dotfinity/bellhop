using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Random runs of continuations and chains mixed with every way a job's state changes, checked after each step against
/// the rules of <c>specs/model/jobs/Jobs_Flow.tla</c>: no continuation awaits a parent whose outcome decided it
/// (Inv_AwaitingOnlyWhenNoRule) nor one that is no longer stored (Inv_NoAwaitingOnRemoved), each one moved by its parent
/// was moved by the outcome its reason names, an OnSuccess one only by a success, and none is released twice.
/// </summary>
public sealed class ContinuationPropertyTests
{
    private static readonly ContinuationCondition[] _conditions =
        [ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion];

    private static readonly string?[] _keys = [null, null, null, "k1", "k2"];

    private static readonly DuplicatePolicy[] _policies = [DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule];

    private static readonly JobTransitionReason[] _deadLetterReasons =
        [JobTransitionReason.AttemptsExhausted, JobTransitionReason.RetryDeclined, JobTransitionReason.PermanentFailure, JobTransitionReason.Timeout];

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _retention = TimeSpan.FromHours(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "SCN-109")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-188")]
    public async Task AfterEveryStepOfARandomRun_NoContinuationAwaitsAParentWhoseOutcomeDecidedIt_AndEachMoveFollowsItsParentsOutcome()
    {
        var seen = new Dictionary<JobTransitionReason, int>();

        await RandomCases.ForAllAsync(40, async random =>
        {
            var run = new Run(random);
            for (var step = 0; step < 150; step++)
            {
                var what = await run.StepAsync();
                run.Check(what, seen);
            }
        });

        foreach (var reason in new[]
        {
            JobTransitionReason.ParentSucceeded, JobTransitionReason.ParentDeadLettered, JobTransitionReason.ConditionNotMet, JobTransitionReason.ParentCancelled,
            JobTransitionReason.ParentRemoved,
        })
        {
            seen.GetValueOrDefault(reason).Should().BeGreaterThan(20, "the runs resolve continuations with reason {0} often enough to test it", reason);
        }
    }

    /// <summary>One random run on a store of its own.</summary>
    private sealed class Run(Random random)
    {
        private readonly ManualClock _clock = new(ConformanceTime.Start);
        private readonly List<JobId> _ever = [new JobId("no-such-job"), new JobId("9000000000000000000")];
        private readonly Dictionary<JobId, string> _claims = [];
        private readonly Dictionary<JobId, int> _checked = [];
        private InMemoryJobStore? _store;

        private InMemoryJobStore Store => _store ??= new InMemoryJobStore(_clock);

        public async Task<string> StepAsync()
        {
            switch (random.Next(13))
            {
                case 0 or 1:
                    var job = new NewJob("PlainJob", "{}", "default", delay: random.Next(4) == 0 ? TimeSpan.FromMinutes(random.Next(1, 30)) : null,
                        maxAttempts: random.Next(1, 3), uniqueKey: random.Pick(_keys));
                    Remember((await Store.CreateJobAsync(job, "client", Ct)).JobId);
                    return "create";
                case 2 or 3 or 4:
                    return await AddAsync();
                case 5:
                    var steps = Enumerable.Range(0, random.Next(1, 5))
                        .Select(_ => new NewJob("PlainJob", "{}", "default", maxAttempts: random.Next(1, 3), uniqueKey: random.Pick(_keys), duplicatePolicy: random.Pick(_policies)))
                        .ToList();
                    foreach (var created in await Store.NullIfRefusedAsync(store => store.CreateChainAsync(steps, "client", Ct)) ?? [])
                    {
                        Remember(created.JobId);
                    }

                    return "chain";
                case 6 or 7:
                    if (Pick(JobState.Enqueued) is { } enqueued && (await Store.ClaimJobByIdAsync(enqueued, "runner", _lease, Ct)).Claimed is { } claimed)
                    {
                        _claims[enqueued] = claimed.LeaseToken;
                    }

                    return "claim";
                case 8 or 9:
                    return await FinishAsync();
                case 10:
                    if (Pick(null) is { } cancel)
                    {
                        await Store.CancelJobAsync(cancel, "operator", Ct);
                    }

                    return "cancel";
                case 11:
                    if (Pick(null) is { } requeue)
                    {
                        await Store.RequeueJobAsync(requeue, "operator", null, Ct);
                    }

                    return "requeue";
                default:
                    return await PassTimeAsync();
            }
        }

        /// <summary>Checks the rules over every job, and the transitions each job gained since the last check.</summary>
        public void Check(string what, Dictionary<JobTransitionReason, int> seen)
        {
            var jobs = Store.ListJobs().ToDictionary(j => j.Id);
            foreach (var job in jobs.Values)
            {
                var history = Store.History(job.Id);
                history.Count(t => t is { From: JobState.Awaiting, To: JobState.Enqueued })
                    .Should().BeLessThanOrEqualTo(1, "after {0}, job {1} is released at most once", what, job.Id);
                if (job is { ContinuationCondition: { } condition, ParentId: { } parentId } && jobs.TryGetValue(parentId, out var parent))
                {
                    if (job.State == JobState.Awaiting)
                    {
                        parent.State.Should().NotBe(JobState.Succeeded, "after {0}, continuation {1} awaits a parent that succeeded", what, job.Id);
                        parent.State.Should().NotBe(JobState.Cancelled, "after {0}, continuation {1} awaits a parent that was cancelled", what, job.Id);
                        if (parent.State == JobState.DeadLettered)
                        {
                            condition.Should().Be(ContinuationCondition.OnSuccess, "after {0}, continuation {1} awaits a dead-lettered parent", what, job.Id);
                        }
                    }

                    foreach (var moved in history.Skip(_checked.GetValueOrDefault(job.Id)))
                    {
                        CheckMove(what, job, condition, parent, moved, seen);
                        moved.Reason.Should().NotBe(JobTransitionReason.ParentRemoved, "after {0}, job {1}'s parent is still stored", what, job.Id);
                    }
                }
                else
                {
                    // Deleting or removing a parent cancels its awaiting continuations in that step, with ParentRemoved, and
                    // a job without a stored parent gains no other move a parent makes.
                    if (job is { ContinuationCondition: not null, ParentId: { } gone })
                    {
                        job.State.Should().NotBe(JobState.Awaiting, "after {0}, continuation {1} awaits parent {2}, which is no longer stored", what, job.Id, gone);
                    }

                    var moves = history.Skip(_checked.GetValueOrDefault(job.Id)).ToList();
                    moves.Should().NotContain(
                        t => t.Reason == JobTransitionReason.ParentSucceeded || t.Reason == JobTransitionReason.ParentDeadLettered
                            || t.Reason == JobTransitionReason.ConditionNotMet || t.Reason == JobTransitionReason.ParentCancelled,
                        "after {0}, job {1} has no stored parent to move it", what, job.Id);
                    foreach (var removed in moves.Where(t => t.Reason == JobTransitionReason.ParentRemoved))
                    {
                        (removed.From, removed.To).Should().Be((JobState.Awaiting, JobState.Cancelled), "after {0}", what);
                        what.Should().BeOneOf(["retention", "delete"], "only a delete or a retention pass removes a parent");
                        seen[JobTransitionReason.ParentRemoved] = seen.GetValueOrDefault(JobTransitionReason.ParentRemoved) + 1;
                    }
                }

                _checked[job.Id] = history.Count;
            }
        }

        private static void CheckMove(
            string what, JobInfo job, ContinuationCondition condition, JobInfo parent, JobTransition moved, Dictionary<JobTransitionReason, int> seen)
        {
            var expected = moved.Reason switch
            {
                JobTransitionReason.ParentSucceeded => (JobState?)JobState.Succeeded,
                JobTransitionReason.ConditionNotMet => JobState.Succeeded,
                JobTransitionReason.ParentDeadLettered => JobState.DeadLettered,
                JobTransitionReason.ParentCancelled => JobState.Cancelled,
                _ => null,
            };
            if (moved is { From: JobState.Awaiting, To: JobState.Enqueued })
            {
                moved.Reason.Should().BeOneOf(
                    [JobTransitionReason.ParentSucceeded, JobTransitionReason.ParentDeadLettered], "after {0}, only a parent's outcome releases {1}", what, job.Id);
            }

            if (expected is not { } parentState)
            {
                return;
            }

            seen[moved.Reason] = seen.GetValueOrDefault(moved.Reason) + 1;
            parent.State.Should().Be(parentState, "after {0}, job {1} moved with reason {2}", what, job.Id, moved.Reason);
            switch (moved.Reason)
            {
                case JobTransitionReason.ParentSucceeded:
                    condition.Should().NotBe(ContinuationCondition.OnFailure, "after {0}", what);
                    moved.To.Should().Be(JobState.Enqueued);
                    break;
                case JobTransitionReason.ParentDeadLettered:
                    condition.Should().NotBe(ContinuationCondition.OnSuccess, "after {0}, an OnSuccess continuation is released only by a success", what);
                    moved.To.Should().Be(JobState.Enqueued);
                    break;
                case JobTransitionReason.ConditionNotMet:
                    condition.Should().Be(ContinuationCondition.OnFailure, "after {0}", what);
                    moved.To.Should().Be(JobState.Cancelled);
                    break;
                default:
                    moved.To.Should().Be(JobState.Cancelled);
                    break;
            }
        }

        private async Task<string> AddAsync()
        {
            var parent = random.Pick(_ever);
            var stored = await Store.GetJobAsync(parent, Ct) is not null;
            var before = Store.ListJobs().Count;
            var job = new NewJob("PlainJob", "{}", "default", parentId: parent, maxAttempts: random.Next(1, 3), uniqueKey: random.Pick(_keys), duplicatePolicy: random.Pick(_policies));

            var creation = await Store.NullIfRefusedAsync(store => store.CreateContinuationAsync(job, random.Pick(_conditions), "client", Ct));

            if (!stored)
            {
                creation.Should().BeNull("job {0} is not stored", parent);
                Store.ListJobs().Should().HaveCount(before, "a refused continuation stores nothing");
                return "add to a missing parent";
            }

            if (creation is null)
            {
                job.DuplicatePolicy.Should().Be(DuplicatePolicy.Error);
                Store.ListJobs().Should().HaveCount(before, "a refused continuation stores nothing");
                return "add";
            }

            Remember(creation.JobId);
            return "add";
        }

        private async Task<string> FinishAsync()
        {
            if (_claims.Count == 0)
            {
                return "finish nothing";
            }

            var (id, token) = random.Pick(_claims.ToList());
            _claims.Remove(id);
            switch (random.Next(5))
            {
                case 0 or 1:
                    await Store.EndRunAsync(id, token, "runner", RunOutcome.Succeeded(), Ct);
                    return "succeed";
                case 2:
                    await Store.EndRunAsync(id, token, "runner", RunOutcome.Failed(_failure, TimeSpan.FromMinutes(random.Next(1, 20)), JobTransitionReason.Failed), Ct);
                    return "fail and retry";
                case 3:
                    await Store.EndRunAsync(id, token, "runner", RunOutcome.Failed(_failure, null, random.Pick(_deadLetterReasons)), Ct);
                    return "dead-letter";
                default:
                    await Store.CancelJobAsync(id, "operator", Ct);
                    await Store.EndRunAsync(id, token, "runner", RunOutcome.Cancelled(), Ct);
                    return "cancel a run";
            }
        }

        private async Task<string> PassTimeAsync()
        {
            _clock.Now += TimeSpan.FromMinutes(random.Next(1, 90));
            switch (random.Next(4))
            {
                case 0:
                    await Store.RecoverExpiredLeasesAsync(100, "sweeper", Ct);
                    return "recover";
                case 1:
                    await Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct);
                    return "promote";
                case 2:
                    await Store.RemoveExpiredJobsAsync(_retention, _retention, _retention, 100, "cleaner", Ct);
                    return "retention";
                default:
                    if (Pick(null) is { } delete)
                    {
                        await Store.DeleteJobAsync(delete, "operator", Ct);
                    }

                    return "delete";
            }
        }

        /// <summary>A random stored job, in the state when one is given; null when there is none.</summary>
        private JobId? Pick(JobState? state)
        {
            var jobs = Store.ListJobs().Where(j => state is null || j.State == state).ToList();
            return jobs.Count == 0 ? null : random.Pick(jobs).Id;
        }

        private void Remember(JobId id)
        {
            if (!_ever.Contains(id))
            {
                _ever.Add(id);
            }
        }
    }
}
