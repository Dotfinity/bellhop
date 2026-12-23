using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// One random run of batches mixed with every way a job's state changes, on a store of its own, checked after each
/// step against the rules of <c>specs/model/jobs/Jobs_Flow.tla</c>: a batch moves to Succeeded only at a step where
/// every member created with it is succeeded (BatchSucceeds), to Completed only from Open once every member has
/// finished and one did not succeed (BatchCompletes), never back, and in the same step as the member's write; each
/// continuation is released at most once and only by the outcome its reason names (Scn_FireOnce); and nothing awaits a
/// parent or a batch that is no longer stored (Inv_NoAwaitingOnRemoved). The same run drives the in-memory store and
/// the PostgreSQL store, through <see cref="ContinuationStore"/>.
/// </summary>
/// <remarks>
/// Each interesting move is counted in the dictionary the caller passes, so its test can assert every move happened
/// often enough to be tested.
/// </remarks>
internal sealed class BatchPropertyRun(ContinuationStore s, Random random, Dictionary<string, int> seen)
{
    /// <summary>The moves a run counts, each of which its test expects to see.</summary>
    public static readonly ImmutableArray<string> Moves =
    [
        "succeeded", "completed", "upgraded", "batch removed", nameof(JobTransitionReason.BatchSucceeded), nameof(JobTransitionReason.BatchCompleted),
        nameof(JobTransitionReason.BatchRemoved), nameof(JobTransitionReason.ParentRemoved), "member deleted",
    ];

    private static readonly ImmutableArray<string?> _keys = [null, null, null, null, "k1", "k2"];

    private static readonly ImmutableArray<DuplicatePolicy> _policies = [DuplicatePolicy.Ignore, DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule];

    private static readonly ImmutableArray<ContinuationCondition> _batchConditions = [ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted];

    private static readonly ImmutableArray<ContinuationCondition> _jobConditions =
        [ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion];

    private static readonly ImmutableArray<JobTransitionReason> _deadLetterReasons =
        [JobTransitionReason.AttemptsExhausted, JobTransitionReason.RetryDeclined, JobTransitionReason.PermanentFailure, JobTransitionReason.Timeout];

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _retention = TimeSpan.FromHours(1);

    private readonly List<Tracked> _batches = [];
    private readonly List<JobId> _ever = [new JobId("no-such-job")];
    private readonly Dictionary<JobId, string> _claims = [];
    private readonly Dictionary<JobId, int> _checked = [];
    private readonly HashSet<JobId> _stored = [];
    private JobId? _deleted;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IJobStore Store => s.Store;

    /// <summary>Runs <paramref name="steps"/> random steps, checking the rules after each.</summary>
    public async Task RunAsync(int steps)
    {
        for (var step = 0; step < steps; step++)
        {
            var what = await StepAsync();
            await CheckAsync(what);
        }
    }

    private async Task<string> StepAsync()
    {
        _deleted = null;
        switch (random.Next(20))
        {
            case 0 or 1 or 2:
                return await CreateBatchAsync();
            case 3:
                if (await Store.NullIfRefusedAsync(store => store.CreateJobAsync(Job(), "client", Ct)) is { } created)
                {
                    Remember(created.JobId);
                }

                return "create";
            case 4:
                var parent = random.Pick(_ever);
                var added = await Store.NullIfRefusedAsync(store => store.CreateContinuationAsync(Job(parent), random.Pick(_jobConditions), "client", Ct));
                if (added is not null)
                {
                    Remember(added.JobId);
                }

                return "add a continuation";
            case 5 or 6 or 7:
                if (await PickAsync(JobState.Enqueued) is { } enqueued && (await Store.ClaimJobByIdAsync(enqueued, "runner", _lease, Ct)).Claimed is { } claimed)
                {
                    _claims[enqueued] = claimed.LeaseToken;
                }

                return "claim";
            case 8 or 9 or 10 or 11:
                return await FinishAsync();
            case 12:
                if (await PickAsync(null) is { } cancel)
                {
                    await Store.CancelJobAsync(cancel, "operator", Ct);
                }

                return "cancel";
            case 13:
                if (await PickAsync(null) is { } requeue)
                {
                    await Store.RequeueJobAsync(requeue, "operator", null, Ct);
                }

                return "requeue";
            case 14 or 15:
                // As an operator mending a completed batch would, so its upgrade comes often enough to test.
                var jobs = await s.AllJobsAsync();
                var mendable = _batches.Where(b => b.State == BatchState.Completed)
                    .SelectMany(b => b.Members)
                    .Where(id => jobs.Any(j => j.Id == id && j.State is JobState.DeadLettered or JobState.Cancelled))
                    .ToList();
                if (mendable.Count > 0)
                {
                    await Store.RequeueJobAsync(random.Pick(mendable), "operator", null, Ct);
                }

                return "requeue a member of a completed batch";
            case 16:
                if (await PickAsync(null) is { } delete && await Store.DeleteJobAsync(delete, "operator", Ct) is { Job.State: not JobState.Processing })
                {
                    _deleted = delete;
                    if (_batches.Any(b => b.Members.Contains(delete)))
                    {
                        Count("member deleted");
                    }
                }

                return "delete";
            case 17:
                await s.PassTimeAsync(TimeSpan.FromMinutes(random.Next(1, 90)));
                await Store.RecoverExpiredLeasesAsync(100, "sweeper", Ct);
                return "recover";
            case 18:
                await s.PassTimeAsync(TimeSpan.FromMinutes(random.Next(1, 90)));
                await Store.RemoveExpiredJobsAsync(_retention, _retention, _retention, 100, "cleaner", Ct);
                return "retention";
            default:
                await s.PassTimeAsync(TimeSpan.FromMinutes(random.Next(1, 90)));
                await Store.RemoveExpiredBatchesAsync(_retention, _retention, _retention, random.Next(1, 6), "cleaner", Ct);
                return "batch retention";
        }
    }

    /// <summary>Checks the rules over every batch and job, and the transitions each job gained since the last check.</summary>
    private async Task CheckAsync(string what)
    {
        var jobs = (await s.AllJobsAsync()).ToDictionary(j => j.Id);
        var batches = new Dictionary<string, BatchInfo?>(StringComparer.Ordinal);
        foreach (var batch in _batches.Where(b => !b.Removed))
        {
            var now = await Store.GetBatchAsync(batch.Id, Ct);
            batches[batch.Id] = now;
            CheckBatch(what, batch, now, jobs);
        }

        foreach (var batch in _batches.Where(b => b.Removed))
        {
            batches.TryAdd(batch.Id, null);
        }

        foreach (var job in jobs.Values)
        {
            CheckJob(what, job, await s.HistoryAsync(job.Id), jobs, batches);
        }

        _stored.Clear();
        _stored.UnionWith(jobs.Keys);
    }

    private void CheckBatch(string what, Tracked batch, BatchInfo? now, Dictionary<JobId, JobInfo> jobs)
    {
        var previous = batch.State;
        var members = batch.Members.Select(id => jobs.GetValueOrDefault(id)).ToList();
        var allSucceeded = members.TrueForAll(m => m is { State: JobState.Succeeded });
        var allFinished = members.TrueForAll(m => m is null or { State: JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled });

        // A member leaves the store only by its own delete, with its batch, or by the retention of jobs once its batch has succeeded.
        foreach (var id in batch.Members.Where(id => _stored.Contains(id) && !jobs.ContainsKey(id)))
        {
            var allowed = id == _deleted || now is null || (what == "retention" && previous == BatchState.Succeeded);
            allowed.Should().BeTrue("after {0}, member {1} of batch {2}, {3}, left the store", what, id, batch.Id, previous);
        }

        if (now is null)
        {
            previous.Should().BeOneOf([BatchState.Completed, BatchState.Succeeded], "after {0}, batch {1} was removed while open", what, batch.Id);
            what.Should().Be("batch retention", "only the removal of batches removes a batch");
            members.Should().OnlyContain(m => m == null, "after {0}, batch {1} was removed with its members", what, batch.Id);
            batch.Removed = true;
            batch.State = null;
            Count("batch removed");
            return;
        }

        (now.Id, now.MemberCount).Should().Be((batch.Id, batch.Members.Count), "after {0}, batch {1} keeps its member count", what, batch.Id);
        switch (now.State)
        {
            case BatchState.Succeeded:
                if (previous != BatchState.Succeeded)
                {
                    allSucceeded.Should().BeTrue("after {0}, batch {1} moved from {2} to Succeeded while a member had not succeeded", what, batch.Id, previous);
                    Count(previous == BatchState.Completed ? "upgraded" : "succeeded");
                }

                break;
            case BatchState.Completed:
                previous.Should().NotBe(BatchState.Succeeded, "after {0}, a succeeded batch {1} never moves again", what, batch.Id);
                previous.Should().NotBeNull("a batch is stored open or succeeded");
                if (previous == BatchState.Open)
                {
                    (allFinished, allSucceeded).Should().Be(
                        (true, false), "after {0}, batch {1} completed only once every member finished and one did not succeed", what, batch.Id);
                    Count("completed");
                }

                allSucceeded.Should().BeFalse("after {0}, batch {1} is completed while every member it was created with has succeeded", what, batch.Id);
                break;
            default:
                (previous is null or BatchState.Open).Should().BeTrue("after {0}, batch {1} moved back to open from {2}", what, batch.Id, previous);
                allFinished.Should().BeFalse("after {0}, batch {1} is still open with no unfinished member", what, batch.Id);
                break;
        }

        batch.State = now.State;
    }

    private void CheckJob(
        string what, JobInfo job, IReadOnlyList<JobTransition> history, Dictionary<JobId, JobInfo> jobs, Dictionary<string, BatchInfo?> batches)
    {
        history.Count(t => t is { From: JobState.Awaiting, To: JobState.Enqueued })
            .Should().BeLessThanOrEqualTo(1, "after {0}, job {1} is released at most once", what, job.Id);
        var batchCondition = job.ContinuationCondition is ContinuationCondition.OnBatchSucceeded or ContinuationCondition.OnBatchCompleted;
        var batch = batchCondition ? batches.GetValueOrDefault(job.BatchId!) : null;
        if (job.State == JobState.Awaiting)
        {
            if (batchCondition)
            {
                batch.Should().NotBeNull("after {0}, batch continuation {1} awaits batch {2}, which is no longer stored", what, job.Id, job.BatchId);
                batch!.State.Should().NotBe(BatchState.Succeeded, "after {0}, continuation {1} awaits a succeeded batch", what, job.Id);
                if (job.ContinuationCondition == ContinuationCondition.OnBatchCompleted)
                {
                    batch.State.Should().Be(BatchState.Open, "after {0}, OnBatchCompleted continuation {1} awaits a finished batch", what, job.Id);
                }
            }
            else if (job.ParentId is { } parent)
            {
                jobs.Should().ContainKey(parent, "after {0}, continuation {1} awaits parent {2}, which is no longer stored", what, job.Id, parent);
            }
        }

        foreach (var moved in history.Skip(_checked.GetValueOrDefault(job.Id)))
        {
            Count(moved.Reason.ToString());
            switch (moved.Reason)
            {
                case JobTransitionReason.BatchSucceeded:
                    batchCondition.Should().BeTrue();
                    (batch?.State).Should().Be(BatchState.Succeeded, "after {0}, job {1} was released by its batch's success", what, job.Id);
                    break;
                case JobTransitionReason.BatchCompleted:
                    job.ContinuationCondition.Should().Be(ContinuationCondition.OnBatchCompleted);
                    (batch?.State).Should().Be(BatchState.Completed, "after {0}, job {1} was released by its batch's completion", what, job.Id);
                    break;
                case JobTransitionReason.BatchRemoved:
                    (batchCondition, batch, what).Should().Be((true, (BatchInfo?)null, "batch retention"), "after {0}, job {1} was cancelled by its batch's removal", what, job.Id);
                    break;
                case JobTransitionReason.ParentRemoved:
                    jobs.Should().NotContainKey(job.ParentId!, "after {0}, job {1} was cancelled because its parent was removed", what, job.Id);
                    break;
            }

            if (moved is { From: JobState.Awaiting, To: JobState.Enqueued } && batchCondition)
            {
                moved.Reason.Should().BeOneOf([JobTransitionReason.BatchSucceeded, JobTransitionReason.BatchCompleted], "after {0}", what);
            }
        }

        _checked[job.Id] = history.Count;
    }

    private async Task<string> CreateBatchAsync()
    {
        var members = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Job()).ToList();
        var continuations = Enumerable.Range(0, random.Next(0, 4))
            .Select(_ => new NewBatchContinuation(Job(), random.Pick(_batchConditions)))
            .ToList();
        var before = (await s.AllJobsAsync()).Count;

        if (await Store.NullIfRefusedAsync(store => store.CreateBatchAsync(new NewBatch("batch", members, continuations), "client", Ct)) is not { } creation)
        {
            (await s.AllJobsAsync()).Should().HaveCount(before, "a batch refused under the Error policy stores nothing");
            return "batch refused";
        }

        var tracked = new Tracked(
            creation.BatchId,
            [.. creation.Members.Where(c => !c.WasDuplicate).Select(c => c.JobId)],
            [.. creation.Continuations.Where(c => !c.WasDuplicate).Select(c => c.JobId)]);
        _batches.Add(tracked);
        foreach (var id in tracked.Members.Concat(tracked.Continuations))
        {
            Remember(id);
        }

        return "create a batch";
    }

    private async Task<string> FinishAsync()
    {
        if (_claims.Count == 0)
        {
            return "finish nothing";
        }

        var (id, token) = random.Pick(_claims.ToList());
        _claims.Remove(id);
        switch (random.Next(6))
        {
            case 0 or 1 or 2:
                await Store.EndRunAsync(id, token, "runner", RunOutcome.Succeeded(), Ct);
                return "succeed";
            case 3:
                await Store.EndRunAsync(id, token, "runner", RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.FromMinutes(random.Next(1, 20)), JobTransitionReason.Failed), Ct);
                return "fail and retry";
            case 4:
                await Store.EndRunAsync(id, token, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, random.Pick(_deadLetterReasons)), Ct);
                return "dead-letter";
            default:
                await Store.CancelJobAsync(id, "operator", Ct);
                await Store.EndRunAsync(id, token, "runner", RunOutcome.Cancelled(), Ct);
                return "cancel a run";
        }
    }

    private NewJob Job(JobId? parentId = null) =>
        new("PlainJob", "{}", "default", parentId: parentId, maxAttempts: random.Next(1, 3), uniqueKey: random.Pick(_keys), duplicatePolicy: random.Pick(_policies));

    private void Count(string what) => seen[what] = seen.GetValueOrDefault(what) + 1;

    /// <summary>A random stored job, in the state when one is given; null when there is none.</summary>
    private async Task<JobId?> PickAsync(JobState? state)
    {
        var jobs = (await s.AllJobsAsync()).Where(j => state is null || j.State == state).ToList();
        return jobs.Count == 0 ? null : random.Pick(jobs).Id;
    }

    private void Remember(JobId id)
    {
        if (!_ever.Contains(id))
        {
            _ever.Add(id);
        }
    }

    /// <summary>A batch the run created: the members and continuations it created, and its state at the last check.</summary>
    private sealed class Tracked(string id, IReadOnlyList<JobId> members, IReadOnlyList<JobId> continuations)
    {
        public string Id { get; } = id;

        public IReadOnlyList<JobId> Members { get; } = members;

        public IReadOnlyList<JobId> Continuations { get; } = continuations;

        /// <summary>Its state at the last check; null before the first and once it was removed.</summary>
        public BatchState? State { get; set; }

        public bool Removed { get; set; }
    }
}
