using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Two namespaces of one store, checked the same way on every store: each store's tests call these with the stores of
/// two namespaces, <c>a</c> and <c>b</c>, bound to one storage, both empty and with their schemas in place. What is a
/// namespace's (jobs, batches, continuations, unique keys, the index, recurring jobs, node records and every sweep) is
/// made in one and looked at, or acted on, from the other, where it must behave exactly as if it did not exist. What the
/// store shares by name (queue pauses and limits, the maintenance pause, throttles, the notification lease, rules and
/// deliveries, recurring job names, ids) is set in one and must hold in the other. Every job's payload names the side
/// that created it, so a read tells whose job it got.
/// </summary>
/// <remarks>
/// A check that needs time to pass takes <c>letPass</c>, which moves the store's time on by at least that much for both
/// namespaces.
/// </remarks>
internal static class NamespaceStoreChecks
{
    /// <summary>The job name both namespaces create, claim and list.</summary>
    public const string Name = "PlainJob";

    /// <summary>The queue both namespaces use.</summary>
    public const string Queue = "shared";

    public const string RecurringName = "nightly-report";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    /// <summary>The payload of the <paramref name="n"/>th job of <paramref name="side"/>, so a read tells whose it is.</summary>
    public static string Payload(string side, int n) => $"{{\"To\":\"{side}\",\"Count\":{n}}}";

    /// <summary>The claim a worker of either namespace makes: the same queue, the same name.</summary>
    public static JobClaim Claim(string node) => new(node, [Queue], [Name], Lease);

    public static async Task AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAllAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var bIds = new List<JobId>();
        for (var n = 1; n <= 3; n++)
        {
            bIds.Add(await CreateAsync(b, "b", n, ct));
        }

        (await a.ClaimJobAsync(Claim("worker-a"), ct)).Should().BeNull("a holds no job, whatever b holds in the same queue");
        foreach (var id in bIds)
        {
            (await a.ClaimJobByIdAsync(id, "worker-a", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "job {0} is b's", id);
        }

        var aId = await CreateAsync(a, "a", 1, ct);
        bIds.Should().NotContain(aId, "ids are unique across the store");
        var claimed = await a.ClaimJobAsync(Claim("worker-a"), ct);
        (claimed?.Job.Id, claimed?.Job.Payload).Should().Be(((JobId?)aId, Payload("a", 1)), "a claims its own job");
        (await a.ClaimJobAsync(Claim("worker-a"), ct)).Should().BeNull("b's jobs still wait in b alone");

        var bClaims = new List<ClaimedJob>();
        while (await b.ClaimJobAsync(Claim("worker-b"), ct) is { } next)
        {
            bClaims.Add(next);
        }

        bClaims.Select(c => (c.Job.Id, c.Job.Payload)).Should().BeEquivalentTo(
            bIds.Select((id, i) => (id, Payload("b", i + 1))), "b's worker claims every job of b and none of a's");
        foreach (var c in bClaims)
        {
            (await b.GetJobAsync(c.Job.Id, ct))!.LeaseOwner.Should().Be("worker-b");
        }

        (await b.ClaimJobByIdAsync(aId, "worker-b", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a's job is a's");
        var mine = (await a.GetJobAsync(aId, ct))!;
        (mine.State, mine.LeaseOwner, mine.Payload).Should().Be((JobState.Processing, "worker-a", Payload("a", 1)), "b's claims leave a's job as a left it");
    }

    public static async Task ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreatedAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var jobs = await JobsInEveryStateAsync(b, "b", ct);
        var cancelRequested = jobs[JobState.Processing];
        (await b.CancelJobAsync(cancelRequested, "operator", ct))!.Job.CancellationRequested.Should().BeTrue();
        JobId? withResult = (await b.GetCapabilitiesAsync(ct)).HasFlag(StoreCapabilities.ResultStorage)
            ? await SucceededWithResultAsync(b, "b", 99, ct)
            : null;

        foreach (var (state, id) in jobs)
        {
            (await a.GetJobAsync(id, ct)).Should().BeNull("{0} job {1} is b's", state, id);
            (await a.GetJobHistoryAsync(id, ct)).Should().BeNull("{0} job {1} is b's", state, id);
            (await a.GetJobResultAsync(id, ct)).Should().BeNull("{0} job {1} is b's", state, id);
            (await b.GetJobAsync(id, ct)).Should().NotBeNull("b reads its own {0} job", state);
        }

        if (withResult is { } resultId)
        {
            (await b.GetJobResultAsync(resultId, ct)).Should().NotBeNull("b reads its own result");
            (await a.GetJobResultAsync(resultId, ct)).Should().BeNull("the result is b's");
            (await a.GetJobAsync(resultId, ct)).Should().BeNull();
        }

        (await a.GetCancellationRequestsAsync("runner", ct)).Should().BeEmpty("the request is on b's job, though the same node runs it");
        (await b.GetCancellationRequestsAsync("runner", ct)).Should().Equal(cancelRequested);
        (await b.GetJobAsync(jobs[JobState.Enqueued], ct))!.Payload.Should().Be(Payload("b", (int)JobState.Enqueued), "b reads its own jobs");
    }

    public static async Task ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBsAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var aJob = (await a.CreateJobAsync(new NewJob(Name, Payload("a", 1), "a-only"), "client", ct)).JobId;
        var bJobs = await JobsInEveryStateAsync(b, "b", ct);
        var all = new JobIndexPage(JobIndexPage.MaxSize);

        (await a.QueryJobsAsync(new JobQuery(), all, ct)).Select(j => (j.Id, j.Queue)).Should().Equal([(aJob, "a-only")], "a lists only its own job");
        (await a.QueryJobsAsync(new JobQuery(queue: Queue), all, ct)).Should().BeEmpty("only b has jobs in the shared queue");
        (await a.QueryJobsAsync(new JobQuery(names: [Name]), all, ct)).Select(j => j.Id).Should().Equal(aJob);
        (await a.QueryJobsAsync(new JobQuery(state: JobState.DeadLettered), all, ct)).Should().BeEmpty();
        (await a.QueryJobsAsync(new JobQuery(parentId: bJobs[JobState.Enqueued]), all, ct))
            .Should().BeEmpty("the parent and its continuation are b's");
        (await b.QueryJobsAsync(new JobQuery(parentId: bJobs[JobState.Enqueued]), all, ct)).Select(j => j.Id)
            .Should().Equal(bJobs[JobState.Awaiting]);
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize, after: bJobs[JobState.Awaiting]), ct))
            .Select(j => j.Id).Should().Equal([aJob], "a page after b's newest id holds a's older job alone");
        (await b.QueryJobsAsync(new JobQuery(), all, ct)).Select(j => j.Id).Should().BeEquivalentTo(bJobs.Values, "b lists exactly its own jobs, none of a's");

        var aCounts = await a.GetJobCountsAsync(TimeSpan.FromHours(1), ct);
        foreach (var state in Enum.GetValues<JobState>())
        {
            aCounts.ByState.GetValueOrDefault(state).Should().Be(state == JobState.Enqueued ? 1 : 0, "a counts only its own {0} jobs", state);
        }

        (aCounts.Succeeded, aCounts.FailedAttempts).Should().Be((0L, 0L), "the successes and failures in the window are b's");
        var bCounts = await b.GetJobCountsAsync(TimeSpan.FromHours(1), ct);
        foreach (var state in bJobs.Keys)
        {
            bCounts.ByState.GetValueOrDefault(state).Should().Be(1, "b counts its own {0} job and none of a's", state);
        }

        (bCounts.Succeeded, bCounts.FailedAttempts).Should().Be((1L, 1L));
        (await a.GetQueueDepthsAsync(ct)).Should().BeEquivalentTo(new Dictionary<string, long> { ["a-only"] = 1 });
        (await b.GetQueueDepthsAsync(ct)).Should().BeEquivalentTo(new Dictionary<string, long> { [Queue] = 1 });
        (await a.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), all, ct)).Should().BeEmpty("the dead letter is b's");
        (await a.QueryDeadLetteredJobsAsync(new DeadLetterQuery(names: [Name], queue: Queue), all, ct)).Should().BeEmpty();
        (await b.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), all, ct)).Should().Equal(bJobs[JobState.DeadLettered]);
    }

    public static async Task WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWereAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var jobs = await JobsInEveryStateAsync(b, "b", ct);
        var (running, claim) = await ProcessingAsync(b, "b", 50, ct);
        var before = await SnapshotAsync(b, [.. jobs.Values], ct);
        var parameters = new Dictionary<string, string> { ["step"] = "\"done\"" };

        foreach (var (state, id) in jobs)
        {
            (await a.RequeueJobAsync(id, "operator", null, ct)).Should().BeNull("{0} job {1} is b's", state, id);
            if (state is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled)
            {
                (await a.RequeueJobAsync(id, "operator", state, ct)).Should().BeNull("{0} job {1} is b's, though in the state a requires", state, id);
            }

            (await a.CancelJobAsync(id, "operator", ct)).Should().BeNull("{0} job {1} is b's", state, id);
            (await a.DeleteJobAsync(id, "operator", ct)).Should().BeNull("{0} job {1} is b's", state, id);
            (await a.ClaimJobByIdAsync(id, "runner", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "{0} job {1} is b's", state, id);
        }

        (await a.RenewLeaseAsync(running, claim.LeaseToken, Lease, ct)).Should().BeNull("the job and its lease are b's");
        (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.HandedBack, ct)).Should().BeNull();
        (await a.RecordDetachmentAsync(running, claim.LeaseToken, AttemptDetachment.LeaseLost, ct)).Should().BeFalse();
        (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Succeeded(parameters), ct)).Should().BeNull();
        (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, parameters), ct))
            .Should().BeNull();
        (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.PermanentFailure), ct)).Should().BeNull();
        if ((await a.GetCapabilitiesAsync(ct)).HasFlag(StoreCapabilities.ResultStorage))
        {
            (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Succeeded(result: StoredResult.Of("{\"sum\":3}")), ct)).Should().BeNull();
        }

        (await b.CancelJobAsync(running, "operator", ct))!.Job.CancellationRequested.Should().BeTrue("b requests its own job's cancellation");
        var requested = await SnapshotAsync(b, [running], ct);
        (await a.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Cancelled(), ct)).Should().BeNull("the request is b's");
        (await SnapshotAsync(b, [running], ct)).Should().BeEquivalentTo(requested, "a's calls left b's running job as b left it");

        (await SnapshotAsync(b, [.. jobs.Values], ct)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering(), "no call of a changed a job of b");
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().BeEmpty("a's refused calls stored nothing in a");
        (await b.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Cancelled(), ct)).Should().NotBeNull("b's run still holds its claim");
        (await b.RequeueJobAsync(jobs[JobState.Succeeded], "operator", null, ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await b.DeleteJobAsync(jobs[JobState.Enqueued], "operator", ct)).Should().NotBeNull();
    }

    public static async Task AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuationsAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var bParent = await CreateAsync(b, "b", 1, ct);
        var bChild = (await b.CreateContinuationAsync(Child("b", 2, bParent), ContinuationCondition.OnSuccess, "client", ct))!;
        bChild.State.Should().Be(JobState.Awaiting);
        var bDone = await SucceededAsync(b, "b", 3, ct);

        (await a.CreateContinuationAsync(Child("a", 1, bParent), ContinuationCondition.OnSuccess, "client", ct))
            .Should().BeNull("a has no job with the parent's id");
        (await a.CreateContinuationAsync(Child("a", 2, bDone), ContinuationCondition.OnSuccess, "client", ct))
            .Should().BeNull("b's finished parent is as unknown to a as b's waiting one");
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().BeEmpty("nothing was stored in a");

        var (aParent, claim) = await ProcessingAsync(a, "a", 1, ct);
        var aChild = (await a.CreateContinuationAsync(Child("a", 2, aParent), ContinuationCondition.OnSuccess, "client", ct))!;
        (await b.CreateContinuationAsync(Child("b", 4, aParent), ContinuationCondition.OnSuccess, "client", ct))
            .Should().BeNull("b has no job with a's parent's id either");
        var resolved = (await a.EndRunAsync(aParent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct))?.Continuations;

        resolved!.Jobs.Select(j => (j.Id, j.Payload, j.State)).Should().Equal([(aChild.JobId, Payload("a", 2), JobState.Enqueued)],
            "a's parent resolves a's continuation alone");
        (await b.GetJobAsync(bChild.JobId, ct))!.State.Should().Be(JobState.Awaiting, "b's parent has not finished");
        (await b.GetJobAsync(bParent, ct))!.State.Should().Be(JobState.Enqueued);
        (await a.CreateContinuationAsync(Child("a", 3, aParent), ContinuationCondition.OnSuccess, "client", ct))!.State
            .Should().Be(JobState.Enqueued, "a reads its own succeeded parent");
        (await b.CreateContinuationAsync(Child("b", 5, bDone), ContinuationCondition.OnSuccess, "client", ct))!.State
            .Should().Be(JobState.Enqueued, "b reads its own succeeded parent");
    }

    public static async Task ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatchAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var bBatch = await BatchAsync(b, "b", ct);
        (await a.GetBatchAsync(bBatch.BatchId!, ct)).Should().BeNull("the batch is b's");
        foreach (var member in bBatch.Members.Concat(bBatch.Continuations))
        {
            (await a.GetJobAsync(member.JobId, ct)).Should().BeNull("job {0} of the batch is b's", member.JobId);
        }

        var aBatch = await BatchAsync(a, "a", ct);
        aBatch.BatchId.Should().NotBe(bBatch.BatchId, "batch ids are unique across the store");
        (await b.GetBatchAsync(aBatch.BatchId!, ct)).Should().BeNull("the batch is a's");
        var aMember = aBatch.Members.Single().JobId;
        var claim = (await a.ClaimJobByIdAsync(aMember, "runner", Lease, ct)).Claimed!;
        var resolved = (await a.EndRunAsync(aMember, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct))?.Continuations;

        resolved!.Jobs.Select(j => j.Id).Should().Equal([aBatch.Continuations.Single().JobId], "a's batch releases only a's continuation");
        (await a.GetBatchAsync(aBatch.BatchId!, ct))!.State.Should().Be(BatchState.Succeeded);
        var stillOpen = await b.GetBatchAsync(bBatch.BatchId!, ct);
        (stillOpen!.State, stillOpen.MemberCount).Should().Be((BatchState.Open, 1), "b's batch waits for b's member");
        (await b.GetJobAsync(bBatch.Continuations.Single().JobId, ct))!.State.Should().Be(JobState.Awaiting);
        (await b.GetJobAsync(bBatch.Members.Single().JobId, ct))!.State.Should().Be(JobState.Enqueued);
    }

    public static async Task AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolderAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var aFirst = await a.CreateJobAsync(Keyed("a", 1, "order-42"), "client", ct);
        var bFirst = await b.CreateJobAsync(Keyed("b", 1, "order-42"), "client", ct);

        aFirst.Outcome.Should().Be(JobCreationOutcome.Created);
        bFirst.Outcome.Should().Be(JobCreationOutcome.Created, "a's holder is in another namespace");
        var aSecond = await a.CreateJobAsync(Keyed("a", 2, "order-42"), "client", ct);
        var bSecond = await b.CreateJobAsync(Keyed("b", 2, "order-42"), "client", ct);
        (aSecond.Outcome, aSecond.JobId).Should().Be((JobCreationOutcome.Duplicate, aFirst.JobId), "a's own job holds the key in a");
        (bSecond.Outcome, bSecond.JobId).Should().Be((JobCreationOutcome.Duplicate, bFirst.JobId), "b's own job holds the key in b");
        (await a.GetJobAsync(aSecond.JobId, ct))!.Payload.Should().Be(Payload("a", 1), "the holder a names is a's");
        (await b.GetJobAsync(bSecond.JobId, ct))!.Payload.Should().Be(Payload("b", 1));
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().ContainSingle("the duplicate stored nothing");
        (await b.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().ContainSingle();

        var (aDone, claim) = await ProcessingAsync(a, "a", 3, ct, uniqueKey: "invoice-7");
        (await a.EndRunAsync(aDone, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        (await b.CreateJobAsync(Keyed("b", 3, "invoice-7"), "client", ct)).Outcome.Should().Be(JobCreationOutcome.Created);
        (await a.RequeueJobAsync(aDone, "operator", null, ct))!.Outcome
            .Should().Be(JobRequeueOutcome.Requeued, "b's active job holds the key only in b");
        (await a.CreateJobAsync(Keyed("a", 4, "invoice-7"), "client", ct)).JobId.Should().Be(aDone, "the requeued job holds the key in a again");
    }

    public static async Task TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInBAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var aJob = await CreateAsync(a, "a", 1, ct);
        var bJob = await CreateAsync(b, "b", 1, ct);

        (await a.AddAsync(aJob, IJobIndex.TagIndex, "red", ct)).Should().BeTrue();

        (await a.QueryAsync(IJobIndex.TagIndex, "red", new JobIndexPage(10), ct)).Should().Equal(aJob);
        (await a.CountAsync(IJobIndex.TagIndex, "red", ct)).Should().Be(1);
        (await b.QueryAsync(IJobIndex.TagIndex, "red", new JobIndexPage(10), ct)).Should().BeEmpty("the entry is a's");
        (await b.CountAsync(IJobIndex.TagIndex, "red", ct)).Should().Be(0);
        (await b.RemoveAsync(aJob, IJobIndex.TagIndex, "red", ct)).Should().BeFalse("b holds no such entry");
        (await b.QueryJobsAsync(new JobQuery(tag: "red"), new JobIndexPage(10), ct)).Should().BeEmpty();
        (await a.QueryJobsAsync(new JobQuery(tag: "red"), new JobIndexPage(10), ct)).Select(j => j.Id).Should().Equal(aJob);

        (await b.AddAsync(bJob, IJobIndex.TagIndex, "red", ct)).Should().BeTrue("b holds no entry of its own yet");
        (await a.QueryAsync(IJobIndex.TagIndex, "red", new JobIndexPage(10), ct)).Should().Equal([aJob], "b's entry is b's");
        (await b.RemoveAsync(bJob, IJobIndex.TagIndex, "red", ct)).Should().BeTrue();
        (await a.CountAsync(IJobIndex.TagIndex, "red", ct)).Should().Be(1, "removing b's entry leaves a's");
        (await b.AddAsync(bJob, IJobIndex.TagIndex, "blue", ct)).Should().BeTrue();
        (await a.DeleteJobAsync(aJob, "operator", ct)).Should().NotBeNull();
        (await a.CountAsync(IJobIndex.TagIndex, "red", ct)).Should().Be(0, "deleting a's job removed its entries");
        (await b.CountAsync(IJobIndex.TagIndex, "blue", ct)).Should().Be(1, "deleting a's job removed a's entries only");
        (await b.GetJobAsync(bJob, ct)).Should().NotBeNull();
    }

    public static async Task PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobsAsync(
        IJobStore a, IJobStore b, Func<TimeSpan, Task> letPass, CancellationToken ct)
    {
        var bScheduled = await CreateAsync(b, "b", 1, ct, delay: TimeSpan.FromMinutes(1));
        var (bRunning, _) = await ProcessingAsync(b, "b", 2, ct);
        var bFailed = await FailedAsync(b, "b", 3, TimeSpan.FromMinutes(1), ct);
        var bWaiting = await CreateAsync(b, "b", 4, ct);

        await letPass(TimeSpan.FromMinutes(2));

        (await a.GetSchedulingLagAsync(ct)).Should().Be(TimeSpan.Zero, "a has no job waiting");
        (await b.GetSchedulingLagAsync(ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2), "b's job has waited");
        (await a.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "sweeper-a", ct)).Promoted.Should().BeEmpty("the due jobs are b's");
        (await a.RecoverExpiredLeasesAsync(100, "sweeper-a", ct)).Should().BeEmpty("the expired lease is b's");
        (await b.GetJobAsync(bScheduled, ct))!.State.Should().Be(JobState.Scheduled);
        (await b.GetJobAsync(bFailed, ct))!.State.Should().Be(JobState.Failed);
        var stillRunning = (await b.GetJobAsync(bRunning, ct))!;
        (stillRunning.State, stillRunning.LeaseOwner).Should().Be((JobState.Processing, "runner"));
        (await b.GetJobAsync(bWaiting, ct))!.State.Should().Be(JobState.Enqueued);

        (await b.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "sweeper-b", ct)).Promoted.Should().BeEquivalentTo([bScheduled, bFailed]);
        (await b.RecoverExpiredLeasesAsync(100, "sweeper-b", ct)).Select(j => j.Id).Should().Equal(bRunning);
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().BeEmpty();
    }

    public static async Task TheNextDueTime_OfA_NeverReportsBsJobs_ThoughTheyFallDueSoonerAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        // Minutes apart, so a store on a wall clock that stalls for a while between calls still has none of them due.
        var lookAhead = TimeSpan.FromHours(1);
        await CreateAsync(b, "b", 1, ct, delay: TimeSpan.FromMinutes(10));
        await FailedAsync(b, "b", 2, TimeSpan.FromMinutes(10), ct);
        await CreateAsync(b, "b", 3, ct, delay: TimeSpan.FromMinutes(30));

        (await a.PromoteDueJobsAsync(100, lookAhead, "sweeper-a", ct)).NextDueIn.Should().BeNull("every job ahead is b's");

        await CreateAsync(a, "a", 1, ct, delay: TimeSpan.FromMinutes(50));
        var aNext = (await a.PromoteDueJobsAsync(100, lookAhead, "sweeper-a", ct)).NextDueIn;
        var bNext = (await b.PromoteDueJobsAsync(100, lookAhead, "sweeper-b", ct)).NextDueIn;

        aNext.Should().BeGreaterThan(TimeSpan.FromMinutes(40), "a's own job is 50 min ahead, and b's sooner ones are b's")
            .And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(50));
        bNext.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(10), "b's own job and retry are 10 min ahead");
    }

    public static async Task NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOtherAsync(
        IJobStore a, IJobStore b, Func<TimeSpan, Task> letPass, CancellationToken ct)
    {
        var minute = TimeSpan.FromMinutes(1);
        var nodeLost = TimeSpan.FromMinutes(10);
        await b.RecordHeartbeatAsync(new NodeHeartbeat("worker-b", [Name]), ct);
        await a.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", ["OtherJob"]), ct);
        var aJob = await CreateAsync(a, "a", 1, ct);
        var bJob = await CreateAsync(b, "b", 1, ct);

        (await a.GetNodesAsync(ct)).Select(n => n.Node).Should().Equal(["worker-a"], "b's heartbeat is b's");
        var bNodes = await b.GetNodesAsync(ct);
        bNodes.Select(n => n.Node).Should().Equal("worker-b");
        bNodes.Single().Namespace.Should().NotBeNull("a node of this release records its namespace");

        await letPass(TimeSpan.FromMinutes(2));
        await b.RecordHeartbeatAsync(new NodeHeartbeat("worker-b", [Name]), ct);
        await a.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", ["OtherJob"]), ct);

        var marked = await a.MarkUnroutableJobsAsync(minute, nodeLost, 100, "sweeper-a", ct);
        marked.Select(j => (j.Id, j.Payload)).Should().Equal([(aJob, Payload("a", 1))],
            "no live node of a lists the name, though one of b does, and b's waiting job is not a's to mark");
        (await b.GetJobAsync(bJob, ct))!.State.Should().Be(JobState.Enqueued);
        (await b.MarkUnroutableJobsAsync(minute, nodeLost, 100, "sweeper-b", ct)).Should().BeEmpty("b's live node lists the name");

        (await b.ReturnUnroutableJobsAsync(new NodeHeartbeat("worker-b", [Name]), 100, ct)).Should().BeEmpty("the unroutable job is a's");
        (await a.GetJobAsync(aJob, ct))!.State.Should().Be(JobState.Unroutable);
        (await a.ReturnUnroutableJobsAsync(new NodeHeartbeat("worker-a", [Name]), 100, ct)).Should().Equal(aJob);
        (await a.GetNodesAsync(ct)).Select(n => n.Node).Should().Equal(["worker-a"], "returning records no heartbeat");
        (await b.GetNodesAsync(ct)).Select(n => n.Node).Should().Equal(["worker-b"]);
    }

    public static async Task RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBsAsync(
        IJobStore a, IJobStore b, Func<TimeSpan, Task> letPass, CancellationToken ct)
    {
        var aDone = await SucceededAsync(a, "a", 1, ct);
        var bDone = await SucceededAsync(b, "b", 1, ct);
        var aBatch = await FinishedBatchAsync(a, "a", ct);
        var bBatch = await FinishedBatchAsync(b, "b", ct);
        var retention = TimeSpan.FromMinutes(1);

        await letPass(TimeSpan.FromMinutes(2));

        var removedBatches = await a.RemoveExpiredBatchesAsync(retention, retention, retention, 100, "sweeper-a", ct);
        removedBatches.Select(r => r.Batch.Id).Should().Equal(aBatch);
        var removed = await a.RemoveExpiredJobsAsync(retention, retention, retention, 100, "sweeper-a", ct);
        removed.Jobs.Select(j => j.Payload).Should().Contain(Payload("a", 1)).And.OnlyContain(p => p.Contains("\"a\"", StringComparison.Ordinal),
            "a removes its own expired jobs alone");
        (await a.GetJobAsync(aDone, ct)).Should().BeNull();
        (await b.GetJobAsync(bDone, ct))!.State.Should().Be(JobState.Succeeded, "b's job is b's to remove");
        (await b.GetBatchAsync(bBatch, ct))!.State.Should().Be(BatchState.Succeeded);

        (await b.RemoveExpiredBatchesAsync(retention, retention, retention, 100, "sweeper-b", ct)).Select(r => r.Batch.Id).Should().Equal(bBatch);
        (await b.RemoveExpiredJobsAsync(retention, retention, retention, 100, "sweeper-b", ct)).Jobs.Select(j => j.Id).Should().Contain(bDone);
        (await a.GetBatchAsync(aBatch, ct)).Should().BeNull();
    }

    public static async Task JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespaceAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var ids = new List<JobId>();
        for (var n = 1; n <= 3; n++)
        {
            ids.Add(await CreateAsync(a, "a", n, ct));
            ids.Add(await CreateAsync(b, "b", n, ct));
        }

        var bulk = await b.CreateJobsAsync([new NewJob(Name, Payload("b", 10), Queue), new NewJob(Name, Payload("b", 11), Queue)], "client", ct);
        var chain = await a.CreateChainAsync([new NewJob(Name, Payload("a", 10), Queue), new NewJob(Name, Payload("a", 11), Queue)], "client", ct);
        ids.AddRange(bulk.Select(c => c.JobId));
        ids.AddRange(chain.Select(c => c.JobId));

        ids.Should().OnlyHaveUniqueItems("one id never names jobs of two namespaces");
        foreach (var created in bulk)
        {
            (await a.GetJobAsync(created.JobId, ct)).Should().BeNull("b's bulk create stored b's jobs");
            (await b.GetJobAsync(created.JobId, ct))!.Payload.Should().StartWith("{\"To\":\"b\"");
        }

        foreach (var created in chain)
        {
            (await b.GetJobAsync(created.JobId, ct)).Should().BeNull("a's chain is a's");
            (await a.GetJobAsync(created.JobId, ct))!.Payload.Should().StartWith("{\"To\":\"a\"");
        }

        (await a.GetJobAsync(chain[1].JobId, ct))!.State.Should().Be(JobState.Awaiting, "the chain's second step continues a's first");
    }

    public static async Task QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobsAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        (await a.SetQueuePausedAsync(Queue, true, ct)).Should().BeTrue();
        var aWaiting = await CreateAsync(a, "a", 1, ct);
        var bWaiting = await CreateAsync(b, "b", 1, ct);

        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("a queue paused by name is paused for every namespace");
        (await b.ClaimJobByIdAsync(bWaiting, "worker-b", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
        (await b.GetProcessingControlsAsync(ct)).Queues.Select(q => (q.Name, q.IsPaused)).Should().Equal([(Queue, true)], "b reads the shared pause");
        (await b.SetQueuePausedAsync(Queue, true, ct)).Should().BeFalse("the queue is paused already");
        (await b.GetSchedulingLagAsync(ct)).Should().Be(TimeSpan.Zero, "a paused queue's jobs do not lag");
        (await b.SetQueuePausedAsync(Queue, false, ct)).Should().BeTrue("b resumes the one shared queue");
        (await a.GetProcessingControlsAsync(ct)).Queues.Should().BeEmpty("b's resume is a's too");

        (await a.SetQueueConcurrencyLimitAsync(Queue, 2, ct)).Should().BeTrue();
        (await b.SetQueueConcurrencyLimitAsync(Queue, 2, ct)).Should().BeFalse("a set the same limit on the shared queue");
        var aSecond = await CreateAsync(a, "a", 2, ct);
        var bSecond = await CreateAsync(b, "b", 2, ct);
        (await a.ClaimJobAsync(Claim("worker-a"), ct))!.Job.Id.Should().Be(aWaiting);
        (await b.ClaimJobAsync(Claim("worker-b"), ct))!.Job.Id.Should().Be(bWaiting);

        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("the limit of 2 counts a's processing job and b's");
        (await a.ClaimJobAsync(Claim("worker-a"), ct)).Should().BeNull("the limit counts b's processing job in a too");
        (await b.ClaimJobByIdAsync(bSecond, "worker-b", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
        (await b.SetQueueConcurrencyLimitAsync(Queue, 3, ct)).Should().BeTrue();
        (await a.ClaimJobAsync(Claim("worker-a"), ct))!.Job.Id.Should().Be(aSecond, "b raised the shared limit");
        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("three of the queue's jobs are processing across the namespaces");
        (await a.GetProcessingControlsAsync(ct)).Queues.Select(q => (q.Name, q.ConcurrencyLimit)).Should().Equal([(Queue, (int?)3)]);
    }

    public static async Task TheMaintenancePause_IsShared_SoASetsItForBAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        var bWaiting = await CreateAsync(b, "b", 1, ct);

        (await a.SetMaintenanceAsync(true, ct)).Should().BeTrue();

        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("the maintenance pause holds for every namespace");
        (await b.ClaimJobByIdAsync(bWaiting, "worker-b", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
        (await b.GetProcessingControlsAsync(ct)).MaintenanceOn.Should().BeTrue();
        (await b.SetMaintenanceAsync(true, ct)).Should().BeFalse("the store's one pause is on already");
        (await b.SetMaintenanceAsync(false, ct)).Should().BeTrue();
        (await a.GetProcessingControlsAsync(ct)).MaintenanceOn.Should().BeFalse("b turned the shared pause off");
        (await b.ClaimJobAsync(Claim("worker-b"), ct))!.Job.Id.Should().Be(bWaiting);
    }

    public static async Task Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStartsAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        (await a.SetConcurrencyKeyMaxAsync("tenant-1", 2, ct)).Should().BeTrue();
        (await b.SetConcurrencyKeyMaxAsync("tenant-1", 2, ct)).Should().BeFalse("a set the same Max on the shared key");
        var aKeyed = await CreateAsync(a, "a", 1, ct, concurrencyKey: "tenant-1");
        var bKeyed = new[] { await CreateAsync(b, "b", 1, ct, concurrencyKey: "tenant-1"), await CreateAsync(b, "b", 2, ct, concurrencyKey: "tenant-1") };
        (await a.ClaimJobAsync(Claim("worker-a"), ct))!.Job.Id.Should().Be(aKeyed);

        (await b.ClaimJobAsync(Claim("worker-b"), ct))!.Job.Id.Should().Be(bKeyed[0], "one of the Max of 2 is left");
        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("a's processing job with the key counts toward the Max in b");
        (await b.ClaimJobByIdAsync(bKeyed[1], "worker-b", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.ConcurrencyKeyHeld);
        (await b.SetConcurrencyKeyMaxAsync("tenant-1", 3, ct)).Should().BeTrue();
        (await b.ClaimJobAsync(Claim("worker-b"), ct))!.Job.Id.Should().Be(bKeyed[1]);

        var limit = new RateLimit(2, TimeSpan.FromHours(1), RateLimitWindow.Sliding);
        (await a.SetRateLimitAsync("api", limit, ct)).Should().BeTrue();
        (await b.SetRateLimitAsync("api", limit, ct)).Should().BeFalse("a set the same limit on the shared key");
        var aLimited = new[] { await CreateAsync(a, "a", 2, ct, rateLimitKey: "api"), await CreateAsync(a, "a", 3, ct, rateLimitKey: "api") };
        var bLimited = new[] { await CreateAsync(b, "b", 3, ct, rateLimitKey: "api"), await CreateAsync(b, "b", 4, ct, rateLimitKey: "api") };
        (await a.ClaimJobAsync(Claim("worker-a"), ct))!.Job.Id.Should().Be(aLimited[0], "the window's first start");
        (await b.ClaimJobAsync(Claim("worker-b"), ct))!.Job.Id.Should().Be(bLimited[0], "the window's second start");

        (await b.ClaimJobAsync(Claim("worker-b"), ct)).Should().BeNull("a's start and b's fill the window of 2");
        (await a.ClaimJobAsync(Claim("worker-a"), ct)).Should().BeNull("b's start counts in a too");
        (await a.ClaimJobByIdAsync(aLimited[1], "worker-a", Lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.RateLimitReached);

        (await a.GetThrottlesAsync(ct)).Select(t => (t.Key, t.ConcurrencyKeyMax, t.RateLimit?.Limit))
            .Should().Equal(("api", (int?)null, (int?)2), ("tenant-1", (int?)3, (int?)null));
        (await b.GetThrottlesAsync(ct)).Should().BeEquivalentTo(await a.GetThrottlesAsync(ct), o => o.WithStrictOrdering(), "the settings are the store's");
        (await b.SetConcurrencyKeyMaxAsync("tenant-1", null, ct)).Should().BeTrue();
        (await a.GetThrottlesAsync(ct)).Select(t => t.Key).Should().Equal(["api"], "b removed the shared Max");
    }

    public static async Task TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOtherAsync(
        IJobStore a, IJobStore b, TimeSpan clockStepBack, Func<TimeSpan, Task> passTime, CancellationToken ct)
    {
        var aLease = await a.TakeNotificationLeaseAsync("alerts-a", TimeSpan.FromMinutes(5), ct);

        aLease.Should().NotBeNull();
        (await b.TakeNotificationLeaseAsync("alerts-b", TimeSpan.FromMinutes(5), ct)).Should().BeNull("one node in the whole store is on alert duty");
        (await b.GetNotificationLeaseAsync(ct)).Should().Be(aLease, "b reads the store's one lease");
        (await b.RenewNotificationLeaseAsync(aLease!.Token, TimeSpan.FromMinutes(5), ct)).Should().NotBeNull("the token holds the lease in every namespace");

        var rule = new PublishedNotificationRule(NotificationStoreChecks.Rule("dead-letters"), NotificationRuleOrigin.Code, false);
        (await a.PublishNotificationRulesAsync(aLease.Token, [rule], ct)).Should().BeTrue();
        (await b.GetNotificationRulesAsync(ct))!.Rules.Select(r => r.Rule.Name).Should().Equal(["dead-letters"], "the rules are the store's");
        var delivery = await a.CreateNotificationDeliveryAsync(aLease.Token, NotificationStoreChecks.Delivery("a-subject"), ct);
        delivery.Should().NotBeNull();
        await StepBackPass.RunAsync(clockStepBack, passTime);
        (await b.GetNotificationDeliveriesAsync(0, 10, ct)).Select(d => (d.Id, d.Subject)).Should().Equal([(delivery!.Id, "a-subject")], "the deliveries are the store's");
        (await b.GetDueNotificationDeliveriesAsync(10, ct)).Select(d => d.Id).Should().Equal([delivery.Id], "a's pending delivery is due for the store's one sender");
        (await b.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Pending, 10, ct)).Select(d => d.Id).Should().Equal(delivery.Id);
        var test = await b.RequestNotificationTestAsync("dead-letters", "dashboard-b", ct);
        test.Should().NotBeNull("b finds the rule a published");
        (await a.RequestNotificationTestAsync("dead-letters", "dashboard-a", ct))!.Id.Should().Be(test!.Id, "b's pending test delivery is the store's one for the rule");
        await StepBackPass.RunAsync(clockStepBack, passTime);
        (await a.GetDueNotificationDeliveriesAsync(10, ct)).Select(d => d.Id).Should().Equal([delivery.Id, test.Id], "b's test is due for a's sender too");
        (await a.GetLatestNotificationDeliveriesAsync(null, 10, ct)).Select(d => d.Id).Should().Equal(test.Id, delivery.Id);
        (await b.UpdateNotificationDeliveryAsync(aLease.Token, new NotificationDeliveryUpdate { Id = test.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, ct))
            .Should().NotBeNull();
        (await b.UpdateNotificationDeliveryAsync(aLease.Token, new NotificationDeliveryUpdate { Id = delivery.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, ct))
            .Should().NotBeNull("b writes the shared delivery under the shared lease");
        (await a.GetNotificationDeliveriesAsync(0, 10, ct)).Select(d => (d.Id, d.State))
            .Should().Equal([(delivery.Id, NotificationDeliveryState.Sent), (test.Id, NotificationDeliveryState.Sent)], "b's writes are a's to read");
        (await a.GetDueNotificationDeliveriesAsync(10, ct)).Should().BeEmpty();

        (await b.ReleaseNotificationLeaseAsync(aLease.Token, ct)).Should().BeTrue();
        (await a.GetNotificationLeaseAsync(ct)).Should().BeNull("b released the store's one lease");
        (await b.TakeNotificationLeaseAsync("alerts-b", TimeSpan.FromMinutes(5), ct)).Should().NotBeNull();
        (await a.TakeNotificationLeaseAsync("alerts-a", TimeSpan.FromMinutes(5), ct)).Should().BeNull("b holds it now");
    }

    public static async Task RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespaceAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var now = await WholeSecondNowAsync(b, ct);
        (await b.AddRecurringJobAsync(Recurring("b", RecurringName, now.AddMinutes(-1)), ct)).Should().BeTrue();
        (await a.AddRecurringJobAsync(Recurring("a", "a-hourly", now.AddDays(1)), ct)).Should().BeTrue();
        var bRead = (await b.GetRecurringJobsAsync(ct)).Single();

        (await a.GetRecurringJobsAsync(ct)).Select(j => j.Name).Should().Equal(["a-hourly"], "b's recurring job is b's");
        (await b.GetRecurringJobsAsync(ct)).Select(j => (j.Name, j.Payload)).Should().Equal([(RecurringName, Payload("b", 0))]);
        (await a.GetDueRecurringJobsAsync(10, ct)).Should().BeEmpty("only b's job is due");
        (await b.GetDueRecurringJobsAsync(10, ct)).Select(j => j.Name).Should().Equal(RecurringName);

        var trigger = RecurringJobWrite.Trigger(bRead, bRead.NextRunAt!.Value.AddHours(1), null, [Occurrence("b", 1)], null);
        (await a.WriteRecurringJobAsync(trigger, "trigger-a", ct)).Should().BeNull("a trigger of b's job from a loses as one of a name never stored");
        (await a.ReplaceRecurringAsync(bRead, bRead with { State = RecurringJobState.Paused }, ct)).Should().BeFalse("a pause of b's job from a loses");
        (await a.ReplaceRecurringAsync(bRead, null, ct)).Should().BeFalse("a removal of b's job from a loses");
        (await b.GetRecurringJobsAsync(ct)).Should().Equal([bRead], "a's writes left b's job as it was");
        (await b.GetOccurrencesAsync(RecurringName, ct)).Should().BeEmpty("a's trigger created nothing");

        var written = await b.WriteRecurringJobAsync(trigger, "trigger-b", ct);
        var started = written!.Occurrences.Single();
        started.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var occurrenceJob = started.Job!.Id;
        (await b.GetJobAsync(occurrenceJob, ct))!.Payload.Should().Be(Payload("b", 1), "the occurrence's job is in the recurring job's namespace");
        (await a.GetJobAsync(occurrenceJob, ct)).Should().BeNull("the occurrence's job is b's");
        (await a.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct)).Should().BeEmpty();
        (await b.GetOccurrencesAsync(RecurringName, ct)).Select(o => o.JobId).Should().Equal(occurrenceJob);
        (await a.GetOccurrencesAsync(RecurringName, ct)).Should().BeEmpty("the occurrences are b's");

        var claim = (await b.ClaimJobByIdAsync(occurrenceJob, "runner", Lease, ct)).Claimed!;
        (await b.EndRunAsync(occurrenceJob, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        (await b.LastOutcomeAsync(RecurringName, ct)).Should().NotBeNull("b's occurrence finished");
        (await a.LastOutcomeAsync(RecurringName, ct)).Should().BeNull("the outcome is b's");
    }

    public static async Task RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesItAsync(
        IJobStore a, IJobStore b, string bNamespace, CancellationToken ct)
    {
        var now = await WholeSecondNowAsync(a, ct);
        (await b.AddRecurringJobAsync(Recurring("b", RecurringName, now.AddHours(1)), ct)).Should().BeTrue();
        var bRead = (await b.GetRecurringJobsAsync(ct)).Single();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var thrown = await FluentActions.Awaiting(() => a.AddRecurringJobAsync(Recurring("a", RecurringName, now.AddHours(2)), ct))
                .Should().ThrowAsync<InvalidOperationException>("recurring job names are unique across the store");
            thrown.Which.Message.Should().Contain(RecurringName).And.Contain("unique across the store");
            thrown.Which.Message.Should().NotContain(bNamespace, "a's application must not learn the namespace of another application");
        }

        (await a.GetRecurringJobsAsync(ct)).Should().BeEmpty("the refused add stored nothing");
        (await b.GetRecurringJobsAsync(ct)).Should().Equal([bRead], "b's job is as it was");
        (await b.AddRecurringJobAsync(Recurring("b", RecurringName, now.AddHours(3)), ct)).Should().BeFalse("b holds the name itself, so b's add is no add");

        (await b.ReplaceRecurringAsync(bRead, null, ct)).Should().BeTrue("b removes its own job");
        (await a.AddRecurringJobAsync(Recurring("a", RecurringName, now.AddHours(2)), ct)).Should().BeTrue("the name is free once b removed it");
        (await a.GetRecurringJobsAsync(ct)).Select(j => (j.Name, j.Payload)).Should().Equal([(RecurringName, Payload("a", 0))]);
        (await b.GetRecurringJobsAsync(ct)).Should().BeEmpty();
        await FluentActions.Awaiting(() => b.AddRecurringJobAsync(Recurring("b", RecurringName, now.AddHours(1)), ct))
            .Should().ThrowAsync<InvalidOperationException>("now a holds the name");
    }

    public static async Task TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndexAsync(IJobStore a, IJobStore b, CancellationToken ct)
    {
        const string Tag = "tenant:acme";
        const string Correlation = "order-42";
        var all = new JobIndexPage(JobIndexPage.MaxSize);
        var (aIds, aDead) = await TaggedJobsAsync(a, "a", Tag, Correlation, ct);
        var (bIds, bDead) = await TaggedJobsAsync(b, "b", Tag, Correlation, ct);

        foreach (var (store, mine, dead, side) in new[] { (a, aIds, aDead, "a"), (b, bIds, bDead, "b") })
        {
            (await store.QueryJobsAsync(new JobQuery(tag: Tag), all, ct)).Select(j => j.Id)
                .Should().BeEquivalentTo(mine, "{0} lists its own jobs with the tag, created every way, and none of the other's", side);
            (await store.QueryJobsAsync(new JobQuery(correlationId: Correlation), all, ct)).Select(j => j.Id)
                .Should().BeEquivalentTo(mine, "{0} lists its own jobs with the correlation id", side);
            (await store.QueryJobsAsync(new JobQuery(tag: Tag, correlationId: Correlation, state: JobState.DeadLettered), all, ct)).Select(j => j.Id)
                .Should().Equal([dead], "{0}'s dead letter alone", side);
            (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(tag: Tag), all, ct)).Should().Equal([dead], "{0}'s dead letter alone", side);
            (await store.QueryAsync(IJobIndex.TagIndex, Tag, all, ct)).Should().BeEquivalentTo(mine, "{0}'s tag entries are its own", side);
            (await store.CountAsync(IJobIndex.TagIndex, Tag, ct)).Should().Be(mine.Count);
            (await store.QueryAsync(IJobIndex.CorrelationIdIndex, Correlation, all, ct)).Should().BeEquivalentTo(mine, "{0}'s correlation entries are its own", side);
            (await store.CountAsync(IJobIndex.CorrelationIdIndex, Correlation, ct)).Should().Be(mine.Count);
        }

        var bRunning = bIds[0];
        var bClaim = (await b.ClaimJobByIdAsync(bRunning, "runner", Lease, ct)).Claimed!;
        (await a.AddJobTagAsync(bRunning, bClaim.LeaseToken, "extra", ct)).Should().BeFalse("b's job is as unknown to a as an id never created");
        (await b.GetJobAsync(bRunning, ct))!.Tags.Should().Equal([Tag], "a's call left b's job untagged");
        (await a.CountAsync(IJobIndex.TagIndex, "extra", ct)).Should().Be(0);
        (await b.CountAsync(IJobIndex.TagIndex, "extra", ct)).Should().Be(0);
        (await b.AddJobTagAsync(bRunning, bClaim.LeaseToken, "extra", ct)).Should().BeTrue("b's own run tags b's job under the same token");
        (await b.QueryJobsAsync(new JobQuery(tag: "extra"), all, ct)).Select(j => j.Id).Should().Equal(bRunning);
        (await a.QueryJobsAsync(new JobQuery(tag: "extra"), all, ct)).Should().BeEmpty();

        (await a.CreateContinuationAsync(new NewJob(Name, Payload("a", 50), Queue, parentId: bIds[0]), ContinuationCondition.OnSuccess, "client", ct))
            .Should().BeNull("b's parent, and so its correlation id, is unknown to a");
        var aChild = (await a.CreateContinuationAsync(new NewJob(Name, Payload("a", 51), Queue, parentId: aIds[0]), ContinuationCondition.OnSuccess, "client", ct))!;
        (await a.GetJobAsync(aChild.JobId, ct))!.CorrelationId.Should().Be(Correlation, "a continuation takes its own namespace's parent's correlation id");
        (await b.CountAsync(IJobIndex.CorrelationIdIndex, Correlation, ct)).Should().Be(bIds.Count, "a's continuation is filed in a alone");
    }

    public static async Task CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJobAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        static JobLogAppend Append(params string[] messages) =>
            new() { Lines = messages.Select(m => CapturedLog.Line(m)).ToArray(), Limit = CapturedLog.Limit };

        var (bId, bRun) = await ProcessingAsync(b, "b", 1, ct);
        (await b.AppendJobLogAsync(bId, bRun.LeaseToken, Append("b's line"), ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await b.SetJobProgressAsync(bId, bRun.LeaseToken, 0.5, "b's progress", ct)).Should().BeTrue();
        var bJob = await b.GetJobAsync(bId, ct);
        var bLog = await b.GetJobLogAsync(bId, ct);

        (await a.GetJobLogAsync(bId, ct)).Should().BeNull("b's job is as unknown to a as an id never created");
        (await a.AppendJobLogAsync(bId, bRun.LeaseToken, Append("a's line"), ct)).Should().Be(JobLogAppendOutcome.NotHeld, "a holds no job of b, whatever the token");
        (await a.AppendJobLogAsync(bId, bRun.LeaseToken, new JobLogAppend { Lines = [], Truncated = true, Limit = CapturedLog.Limit }, ct))
            .Should().Be(JobLogAppendOutcome.NotHeld, "nor can a mark b's log");
        (await a.SetJobProgressAsync(bId, bRun.LeaseToken, 0.9, "a's progress", ct)).Should().BeFalse("a reports no progress of b's job");
        (await b.GetJobAsync(bId, ct)).Should().BeEquivalentTo(bJob, "a's calls left b's job and its progress as they were");
        (await b.GetJobLogAsync(bId, ct)).Should().BeEquivalentTo(bLog, "and its log");

        var (aId, aRun) = await ProcessingAsync(a, "a", 1, ct);
        (await a.AppendJobLogAsync(aId, aRun.LeaseToken, Append("a's line"), ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await a.SetJobProgressAsync(aId, aRun.LeaseToken, 0.2, "a's progress", ct)).Should().BeTrue();
        (await a.GetJobLogAsync(aId, ct))!.Lines.Select(l => l.Message).Should().Equal("a's line");
        (await a.GetJobAsync(aId, ct))!.Progress!.Message.Should().Be("a's progress");
        (await b.GetJobLogAsync(aId, ct)).Should().BeNull("a's job is unknown to b too");
        (await b.SetJobProgressAsync(aId, aRun.LeaseToken, 0.9, "b's progress", ct)).Should().BeFalse();
        (await b.GetJobLogAsync(bId, ct))!.Lines.Select(l => l.Message).Should().Equal("b's line");
    }

    /// <summary>
    /// Jobs of <paramref name="side"/> with the tag and the correlation id, created every way a job is created: plain,
    /// bulk, as a chain, as a continuation, as a batch's member and continuation, as an occurrence's job; the last is
    /// dead-lettered.
    /// </summary>
    private static async Task<(List<JobId> Ids, JobId DeadLettered)> TaggedJobsAsync(
        IJobStore store, string side, string tag, string correlation, CancellationToken ct)
    {
        NewJob Tagged(int n, JobId? parent = null) => new(Name, Payload(side, n), Queue, parentId: parent, tags: [tag], correlationId: correlation);

        var ids = new List<JobId> { (await store.CreateJobAsync(Tagged(1), "client", ct)).JobId };
        ids.AddRange((await store.CreateJobsAsync([Tagged(2)], "client", ct)).Select(c => c.JobId));
        ids.AddRange((await store.CreateChainAsync([Tagged(3), Tagged(4)], "client", ct)).Select(c => c.JobId));
        ids.Add((await store.CreateContinuationAsync(Tagged(5, ids[0]), ContinuationCondition.OnSuccess, "client", ct))!.JobId);
        var batch = await store.CreateBatchAsync(
            new NewBatch("tagged", [Tagged(6)], [new NewBatchContinuation(Tagged(7), ContinuationCondition.OnBatchCompleted)]), "client", ct);
        ids.AddRange(batch.Members.Concat(batch.Continuations).Select(c => c.JobId));
        var occurrence = await store.CreateOccurrenceAsync(new NewOccurrence("tagged-report", Tagged(8), OverlapPolicy.Allow), "trigger", ct);
        ids.Add(occurrence.Job!.Id);
        var dead = (await store.CreateJobAsync(Tagged(9), "client", ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(dead, "runner", Lease, ct)).Claimed!;
        (await store.EndRunAsync(dead, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.PermanentFailure), ct)).Should().NotBeNull();
        ids.Add(dead);
        ids.Should().HaveCount(9);
        return (ids, dead);
    }

    public static async Task ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNoneAsync(
        IJobStore a, IJobStore b, CancellationToken ct)
    {
        var now = await WholeSecondNowAsync(a, ct);
        (await a.AddRecurringJobAsync(Recurring("a", "x", now.AddHours(1)), ct)).Should().BeTrue();
        var aStarted = await a.CreateOccurrenceAsync(new NewOccurrence("x", new NewJob(Name, Payload("a", 1), Queue), OverlapPolicy.Skip), "trigger-a", ct);
        var late = aStarted.Job!.Id;
        var lateClaim = (await a.ClaimJobByIdAsync(late, "runner", Lease, ct)).Claimed!;
        (await a.ReplaceRecurringAsync((await a.GetRecurringJobsAsync(ct)).Single(), null, ct)).Should().BeTrue("a removes \"x\" while its job runs");

        (await b.AddRecurringJobAsync(Recurring("b", "x", now.AddHours(1)), ct)).Should().BeTrue("the name is free once a removed it");
        var bStarted = await b.CreateOccurrenceAsync(new NewOccurrence("x", new NewJob(Name, Payload("b", 1), Queue), OverlapPolicy.Skip), "trigger-b", ct);
        var bClaim = (await b.ClaimJobByIdAsync(bStarted.Job!.Id, "runner", Lease, ct)).Claimed!;
        (await b.EndRunAsync(bStarted.Job.Id, bClaim.LeaseToken, "runner", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        var bOutcome = await b.LastOutcomeAsync("x", ct);
        (bOutcome?.Kind, bOutcome?.JobId).Should().Be((RecurringJobOutcomeKind.Succeeded, bStarted.Job.Id), "b's occurrence succeeded");

        (await a.EndRunAsync(late, lateClaim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.PermanentFailure), ct))
            .Should().NotBeNull("a's job of the occurrence a created before it removed \"x\" finishes late");

        (await b.LastOutcomeAsync("x", ct)).Should().Be(bOutcome, "a's late job does not replace the outcome of b, which holds the name");
        (await a.LastOutcomeAsync("x", ct)).Should().BeNull("\"x\" is b's now, and so is its last outcome");
    }

    /// <summary>One job of <paramref name="store"/> in each state its own calls can put a job in, each with its state's number as its payload count.</summary>
    private static async Task<Dictionary<JobState, JobId>> JobsInEveryStateAsync(IJobStore store, string side, CancellationToken ct)
    {
        var jobs = new Dictionary<JobState, JobId>
        {
            [JobState.Enqueued] = await CreateAsync(store, side, (int)JobState.Enqueued, ct),
            [JobState.Scheduled] = await CreateAsync(store, side, (int)JobState.Scheduled, ct, delay: TimeSpan.FromDays(1)),
            [JobState.Processing] = (await ProcessingAsync(store, side, (int)JobState.Processing, ct)).Id,
            [JobState.Succeeded] = await SucceededAsync(store, side, (int)JobState.Succeeded, ct),
        };
        var (dead, claim) = await ProcessingAsync(store, side, (int)JobState.DeadLettered, ct);
        (await store.EndRunAsync(dead, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.PermanentFailure), ct)).Should().NotBeNull();
        jobs[JobState.DeadLettered] = dead;
        var cancelled = await CreateAsync(store, side, (int)JobState.Cancelled, ct);
        (await store.CancelJobAsync(cancelled, "operator", ct))!.Changed.Should().BeTrue();
        jobs[JobState.Cancelled] = cancelled;
        var awaiting = await store.CreateContinuationAsync(Child(side, (int)JobState.Awaiting, jobs[JobState.Enqueued]), ContinuationCondition.OnSuccess, "client", ct);
        jobs[JobState.Awaiting] = awaiting!.JobId;
        return jobs;
    }

    private static async Task<JobId> CreateAsync(
        IJobStore store,
        string side,
        int n,
        CancellationToken ct,
        TimeSpan? delay = null,
        string? uniqueKey = null,
        string? concurrencyKey = null,
        string? rateLimitKey = null)
    {
        var creation = await store.CreateJobAsync(
            new NewJob(Name, Payload(side, n), Queue, delay: delay, uniqueKey: uniqueKey, concurrencyKey: concurrencyKey, rateLimitKey: rateLimitKey),
            "client",
            ct);
        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        return creation.JobId;
    }

    private static async Task<(JobId Id, ClaimedJob Claim)> ProcessingAsync(IJobStore store, string side, int n, CancellationToken ct, string? uniqueKey = null)
    {
        var id = await CreateAsync(store, side, n, ct, uniqueKey: uniqueKey);
        var claimed = (await store.ClaimJobByIdAsync(id, "runner", Lease, ct)).Claimed;
        claimed.Should().NotBeNull("job {0} of {1} is enqueued", id, side);
        return (id, claimed!);
    }

    private static async Task<JobId> SucceededAsync(IJobStore store, string side, int n, CancellationToken ct)
    {
        var (id, claim) = await ProcessingAsync(store, side, n, ct);
        (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        return id;
    }

    private static async Task<JobId> SucceededWithResultAsync(IJobStore store, string side, int n, CancellationToken ct)
    {
        var (id, claim) = await ProcessingAsync(store, side, n, ct);
        (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(result: StoredResult.Of("{\"sum\":3}")), ct)).Should().NotBeNull();
        return id;
    }

    private static async Task<JobId> FailedAsync(IJobStore store, string side, int n, TimeSpan retryDelay, CancellationToken ct)
    {
        var (id, claim) = await ProcessingAsync(store, side, n, ct);
        (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ConformanceJobs.Failure, retryDelay, JobTransitionReason.Failed), ct)).Should().NotBeNull();
        return id;
    }

    private static NewJob Keyed(string side, int n, string key) => new(Name, Payload(side, n), Queue, uniqueKey: key);

    private static NewJob Child(string side, int n, JobId parentId) => new(Name, Payload(side, n), Queue, parentId: parentId);

    /// <summary>A batch of one member in <see cref="Queue"/> and one continuation, as <paramref name="side"/> creates it.</summary>
    private static async Task<BatchCreation> BatchAsync(IJobStore store, string side, CancellationToken ct)
    {
        var creation = await store.CreateBatchAsync(
            new NewBatch(
                "nightly",
                [new NewJob(Name, Payload(side, 100), Queue)],
                [new NewBatchContinuation(new NewJob(Name, Payload(side, 101), "after-batch"), ContinuationCondition.OnBatchSucceeded)]),
            "client",
            ct);
        creation.BatchId.Should().NotBeNull();
        return creation;
    }

    private static async Task<string> FinishedBatchAsync(IJobStore store, string side, CancellationToken ct)
    {
        var batch = await BatchAsync(store, side, ct);
        var member = batch.Members.Single().JobId;
        var claim = (await store.ClaimJobByIdAsync(member, "runner", Lease, ct)).Claimed!;
        (await store.EndRunAsync(member, claim.LeaseToken, "runner", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        (await store.GetBatchAsync(batch.BatchId!, ct))!.State.Should().Be(BatchState.Succeeded);
        return batch.BatchId!;
    }

    private static async Task<List<(JobInfo? Job, IReadOnlyList<JobTransition>? History)>> SnapshotAsync(
        IJobStore store, IReadOnlyList<JobId> ids, CancellationToken ct)
    {
        var snapshot = new List<(JobInfo?, IReadOnlyList<JobTransition>?)>();
        foreach (var id in ids)
        {
            snapshot.Add((await store.GetJobAsync(id, ct), await store.GetJobHistoryAsync(id, ct)));
        }

        return snapshot;
    }

    private static RecurringJobRecord Recurring(string side, string name, DateTimeOffset nextRunAt) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Configuration,
        JobName = Name,
        Schedule = "0 * * * *",
        MisfirePolicy = MisfirePolicy.Skip,
        OrphanPolicy = OrphanPolicy.Delete,
        Payload = Payload(side, 0),
        DefinitionHash = "configuration:" + side,
        NextRunAt = nextRunAt,
    };

    private static NewOccurrence Occurrence(string side, int n) =>
        new(RecurringName, new NewJob(Name, Payload(side, n), Queue), OverlapPolicy.Skip);

    /// <summary>The store's time, to the whole second, so every store keeps it exactly.</summary>
    private static async Task<DateTimeOffset> WholeSecondNowAsync(IJobStore store, CancellationToken ct)
    {
        var now = await store.GetUtcNowAsync(ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }
}
