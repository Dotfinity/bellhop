using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Tags, correlation ids and their index entries checked the same way on every store: each store's tests call these
/// with its own <see cref="ContinuationStore"/>, empty and with its schema in place. A job's tags and correlation id are
/// stored and filed in the same step as the job, a continuation takes its parent's correlation id, a handler's tag is
/// added only while its attempt holds the job, and the entries live exactly as long as the job.
/// </summary>
internal static class TagStoreChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A job in <see cref="ContinuationStore.ParentQueue"/> with the given tags, correlation id and parameters.</summary>
    public static NewJob Tagged(
        IReadOnlyList<string>? tags = null,
        string? correlationId = null,
        IReadOnlyDictionary<string, string>? parameters = null,
        JobId? parentId = null,
        string? uniqueKey = null,
        int maxAttempts = 5,
        string queue = ContinuationStore.ParentQueue) =>
        new(
            ContinuationStore.Name,
            ContinuationStore.Payload,
            queue,
            parentId: parentId,
            maxAttempts: maxAttempts,
            uniqueKey: uniqueKey,
            tags: tags,
            correlationId: correlationId,
            parameters: parameters);

    public static async Task EveryCreatingMember_StoresTheTagsCorrelationIdAndParameters_AndFilesTheJobUnderEachAsync(ContinuationStore s)
    {
        var store = s.Store;
        var parameters = new Dictionary<string, string> { ["tenant"] = "\"acme\"", ["region"] = "{\"code\":\"eu\"}" };

        var single = (await store.CreateJobAsync(Tagged(["team:billing", "vip"], "flow-1", parameters), ContinuationStore.Client, Ct)).JobId;
        var bulk = (await store.CreateJobsAsync([Tagged(["bulk"], "flow-2"), Tagged(["bulk", "vip"], "flow-2")], ContinuationStore.Client, Ct))
            .Select(c => c.JobId).ToList();
        var chain = (await store.CreateChainAsync([Tagged(["chain"], "flow-3"), Tagged(["chain:2"], "flow-3", queue: ContinuationStore.ChildQueue)], ContinuationStore.Client, Ct))
            .Select(c => c.JobId).ToList();
        var batch = await store.CreateBatchAsync(
            new NewBatch(
                "export",
                [Tagged(["member"], "flow-4")],
                [new NewBatchContinuation(Tagged(["after"], "flow-4", queue: ContinuationStore.ChildQueue), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);
        var continuation = (await store.CreateContinuationAsync(
            Tagged(["continued"], "flow-1", parentId: single, queue: ContinuationStore.ChildQueue), ContinuationCondition.OnSuccess, ContinuationStore.Client, Ct))!.JobId;
        var plain = (await store.CreateJobAsync(Tagged(), ContinuationStore.Client, Ct)).JobId;

        var first = await s.JobAsync(single);
        first.CorrelationId.Should().Be("flow-1");
        first.Tags.Should().Equal("team:billing", "vip");
        first.Parameters.Should().BeEquivalentTo(parameters);
        await FiledAsync(store, single, ["team:billing", "vip"], "flow-1");
        await FiledAsync(store, bulk[0], ["bulk"], "flow-2");
        await FiledAsync(store, bulk[1], ["bulk", "vip"], "flow-2");
        await FiledAsync(store, chain[0], ["chain"], "flow-3");
        await FiledAsync(store, chain[1], ["chain:2"], "flow-3");
        await FiledAsync(store, batch.Members[0].JobId, ["member"], "flow-4");
        await FiledAsync(store, batch.Continuations[0].JobId, ["after"], "flow-4");
        await FiledAsync(store, continuation, ["continued"], "flow-1");

        (await TaggedAsync(store, "vip")).Should().BeEquivalentTo([single, bulk[1]]);
        (await store.CountAsync(IJobIndex.TagIndex, "bulk", Ct)).Should().Be(2);
        (await CorrelatedAsync(store, "flow-1")).Should().BeEquivalentTo([single, continuation]);
        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "flow-4", Ct)).Should().Be(2);
        var none = await s.JobAsync(plain);
        none.CorrelationId.Should().BeNull();
        none.Tags.Should().BeEmpty();
        none.Parameters.Should().BeEmpty();
    }

    public static async Task AContinuationAndALaterChainStep_TakeTheCorrelationIdOfTheJobTheyContinue_OverTheirOwnAsync(ContinuationStore s)
    {
        var store = s.Store;
        var parent = (await store.CreateJobAsync(Tagged(correlationId: "parent-flow"), ContinuationStore.Client, Ct)).JobId;
        var holder = (await store.CreateJobAsync(Tagged(correlationId: "holder-flow", uniqueKey: "export-7"), ContinuationStore.Client, Ct)).JobId;

        var continuation = (await store.CreateContinuationAsync(
            Tagged(correlationId: "another-request", parentId: parent, queue: ContinuationStore.ChildQueue), ContinuationCondition.OnCompletion, ContinuationStore.Client, Ct))!.JobId;
        var chain = await store.CreateChainAsync(
            [Tagged(correlationId: "chain-request"), Tagged(correlationId: "chain-request", queue: ContinuationStore.ChildQueue), Tagged(correlationId: "chain-request", queue: ContinuationStore.ChildQueue)],
            ContinuationStore.Client,
            Ct);
        var afterDuplicate = await store.CreateChainAsync(
            [Tagged(correlationId: "late-request", uniqueKey: "export-7"), Tagged(correlationId: "late-request", queue: ContinuationStore.ChildQueue)],
            ContinuationStore.Client,
            Ct);

        (await s.JobAsync(continuation)).CorrelationId.Should().Be("parent-flow", "a continuation carries the correlation id of the job it continues");
        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "another-request", Ct)).Should().Be(0, "the request's id is not filed either");
        foreach (var step in chain)
        {
            (await s.JobAsync(step.JobId)).CorrelationId.Should().Be("chain-request");
        }

        (afterDuplicate[0].JobId, afterDuplicate[0].Outcome).Should().Be((holder, JobCreationOutcome.Duplicate));
        var next = await s.JobAsync(afterDuplicate[1].JobId);
        (next.ParentId, next.CorrelationId).Should().Be(((JobId?)holder, "holder-flow"), "the step continues the job holding the first step's key");
        (await CorrelatedAsync(store, "holder-flow")).Should().BeEquivalentTo([holder, next.Id]);
        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "late-request", Ct)).Should().Be(0, "the duplicate first step created nothing");
    }

    public static async Task AContinuationOfAJobStoredWithoutACorrelationId_KeepsItsOwnAsync(ContinuationStore s)
    {
        var store = s.Store;
        var legacy = (await store.CreateJobAsync(Tagged(uniqueKey: "legacy-key"), ContinuationStore.Client, Ct)).JobId;

        var continuation = (await store.CreateContinuationAsync(
            Tagged(correlationId: "own-flow", parentId: legacy, queue: ContinuationStore.ChildQueue), ContinuationCondition.OnSuccess, ContinuationStore.Client, Ct))!.JobId;
        var chain = await store.CreateChainAsync(
            [Tagged(correlationId: "chain-flow", uniqueKey: "legacy-key"), Tagged(correlationId: "chain-flow", queue: ContinuationStore.ChildQueue)], ContinuationStore.Client, Ct);

        (await s.JobAsync(continuation)).CorrelationId.Should().Be("own-flow", "a parent stored by an older version has no id to hand on");
        chain[0].JobId.Should().Be(legacy);
        (await s.JobAsync(chain[1].JobId)).CorrelationId.Should().Be("chain-flow");
        (await CorrelatedAsync(store, "own-flow")).Should().Equal(continuation);
    }

    public static async Task AJobThatIsNotCreated_AsADuplicate_IsFiledUnderNothingAsync(ContinuationStore s)
    {
        var store = s.Store;
        var holder = (await store.CreateJobAsync(Tagged(["held"], "holder-flow", uniqueKey: "export-7"), ContinuationStore.Client, Ct)).JobId;

        var single = await store.CreateJobAsync(Tagged(["dup:1"], "dup-flow", uniqueKey: "export-7"), ContinuationStore.Client, Ct);
        var bulk = await store.CreateJobsAsync([Tagged(["dup:2"], "dup-flow", uniqueKey: "export-7")], ContinuationStore.Client, Ct);
        var continuation = await store.CreateContinuationAsync(
            Tagged(["dup:3"], "dup-flow", parentId: holder, uniqueKey: "export-7", queue: ContinuationStore.ChildQueue),
            ContinuationCondition.OnSuccess,
            ContinuationStore.Client,
            Ct);

        new[] { single, bulk[0], continuation! }.Should().AllSatisfy(c => (c.JobId, c.Outcome).Should().Be((holder, JobCreationOutcome.Duplicate)));
        foreach (var tag in new[] { "dup:1", "dup:2", "dup:3" })
        {
            (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(0, $"no job was created for {tag}");
        }

        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "dup-flow", Ct)).Should().Be(0);
        var held = await s.JobAsync(holder);
        (held.CorrelationId, held.Tags.Count).Should().Be(("holder-flow", 1), "the holder keeps what it was stored with");
        (await TaggedAsync(store, "held")).Should().Equal(holder);
    }

    public static async Task AddJobTag_WhileTheAttemptHoldsTheJob_StoresTheTagAfterItsOthers_AndFilesItOnceAsync(ContinuationStore s)
    {
        var store = s.Store;
        var id = (await store.CreateJobAsync(Tagged(["given"], "flow-1"), ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(id);

        (await store.AddJobTagAsync(id, claim.LeaseToken, "added:1", Ct)).Should().BeTrue();
        (await store.AddJobTagAsync(id, claim.LeaseToken, "added:1", Ct)).Should().BeTrue("a tag the job carries is carried already");
        (await store.AddJobTagAsync(id, claim.LeaseToken, "given", Ct)).Should().BeTrue();
        (await store.AddJobTagAsync(id, claim.LeaseToken, "added:2", Ct)).Should().BeTrue();

        var job = await s.JobAsync(id);
        job.Tags.Should().Equal("given", "added:1", "added:2");
        (job.State, job.CorrelationId).Should().Be((JobState.Processing, "flow-1"), "nothing else changes");
        (await TaggedAsync(store, "added:1")).Should().Equal(id);
        (await store.CountAsync(IJobIndex.TagIndex, "given", Ct)).Should().Be(1);
        (await s.HistoryAsync(id)).Should().HaveCount(2, "adding a tag records no transition");
    }

    public static async Task AddJobTag_WhenTheAttemptDoesNotHoldTheJob_AnswersFalse_AndChangesNothingAsync(ContinuationStore s)
    {
        var store = s.Store;
        var gone = (await store.CreateJobAsync(Tagged(), ContinuationStore.Client, Ct)).JobId;
        (await store.DeleteJobAsync(gone, "operator", Ct)).Should().NotBeNull();
        var enqueued = (await store.CreateJobAsync(Tagged(["given"]), ContinuationStore.Client, Ct)).JobId;
        var held = (await store.CreateJobAsync(Tagged(["given"]), ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(held);
        var finished = (await store.CreateJobAsync(Tagged(["given"]), ContinuationStore.Client, Ct)).JobId;
        var finishedClaim = await s.ClaimAsync(finished);
        (await store.MarkJobSucceededAsync(finished, finishedClaim.LeaseToken, "runner", null, null, Ct)).Should().NotBeNull();

        (await store.AddJobTagAsync(gone, claim.LeaseToken, "late", Ct)).Should().BeFalse("the job is unknown");
        (await store.AddJobTagAsync(enqueued, claim.LeaseToken, "late", Ct)).Should().BeFalse("the job is not processing");
        (await store.AddJobTagAsync(held, "another-attempts-token", "late", Ct)).Should().BeFalse("the job is held under another token");
        (await store.AddJobTagAsync(finished, finishedClaim.LeaseToken, "late", Ct)).Should().BeFalse("the job left processing");

        foreach (var id in new[] { enqueued, held, finished })
        {
            (await s.JobAsync(id)).Tags.Should().Equal("given");
        }

        (await store.CountAsync(IJobIndex.TagIndex, "late", Ct)).Should().Be(0);
    }

    public static async Task AddJobTag_RefusesAMalformedTag_AndANewTagPastTheLimit_ChangingNothingAsync(ContinuationStore s, IReadOnlyList<string> malformed)
    {
        var store = s.Store;
        var twenty = Enumerable.Range(1, NewJob.MaxTagCount).Select(i => $"t:{i}").ToList();
        var full = (await store.CreateJobAsync(Tagged(twenty), ContinuationStore.Client, Ct)).JobId;
        var fullClaim = await s.ClaimAsync(full);
        var nineteen = (await store.CreateJobAsync(Tagged(twenty.Take(NewJob.MaxTagCount - 1).ToList()), ContinuationStore.Client, Ct)).JobId;
        var nineteenClaim = await s.ClaimAsync(nineteen);

        foreach (var tag in malformed)
        {
            var refused = await FluentActions.Awaiting(() => store.AddJobTagAsync(nineteen, nineteenClaim.LeaseToken, tag, Ct)).Should().ThrowAsync<ArgumentException>();
            refused.Which.Message.Should().NotContain("zq", "the message never quotes the tag");
        }

        var limit = await FluentActions.Awaiting(() => store.AddJobTagAsync(full, fullClaim.LeaseToken, "one-more", Ct)).Should().ThrowAsync<ArgumentException>();
        limit.Which.Message.Should().Contain(NewJob.MaxTagCount.ToString(System.Globalization.CultureInfo.InvariantCulture)).And.NotContain("one-more");
        (await store.AddJobTagAsync(full, fullClaim.LeaseToken, "t:7", Ct)).Should().BeTrue("a tag the job carries is no new tag");
        (await store.AddJobTagAsync(nineteen, nineteenClaim.LeaseToken, "t:20", Ct)).Should().BeTrue("the twentieth tag fits");

        (await s.JobAsync(full)).Tags.Should().Equal(twenty);
        (await s.JobAsync(nineteen)).Tags.Should().Equal(twenty);
        (await store.CountAsync(IJobIndex.TagIndex, "one-more", Ct)).Should().Be(0);
        (await store.CountAsync(IJobIndex.TagIndex, "t:20", Ct)).Should().Be(2);
    }

    public static async Task AddJobTag_RefusesNullArguments_AndACancelledToken_ChangingNothingAsync(ContinuationStore s)
    {
        var store = s.Store;
        var id = (await store.CreateJobAsync(Tagged(["given"]), ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(id);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.AddJobTagAsync(null!, claim.LeaseToken, "t", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AddJobTagAsync(id, null!, "t", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AddJobTagAsync(id, claim.LeaseToken, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AddJobTagAsync(id, claim.LeaseToken, "t", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await s.JobAsync(id)).Tags.Should().Equal("given");
        (await store.CountAsync(IJobIndex.TagIndex, "t", Ct)).Should().Be(0);
    }

    public static async Task TagsCorrelationIdAndEntries_OutliveAFailedAttempt_ADeadLetter_AndARequeueAsync(ContinuationStore s)
    {
        var store = s.Store;
        var retried = (await store.CreateJobAsync(Tagged(["given"], "flow-1"), ContinuationStore.Client, Ct)).JobId;
        var retriedClaim = await s.ClaimAsync(retried);
        (await store.AddJobTagAsync(retried, retriedClaim.LeaseToken, "attempt:1", Ct)).Should().BeTrue();
        (await store.MarkJobFailedAsync(
            retried, retriedClaim.LeaseToken, "runner", ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
        var dead = (await store.CreateJobAsync(Tagged(["given"], "flow-2", maxAttempts: 1), ContinuationStore.Client, Ct)).JobId;
        var deadClaim = await s.ClaimAsync(dead);
        (await store.AddJobTagAsync(dead, deadClaim.LeaseToken, "attempt:1", Ct)).Should().BeTrue();
        (await store.MarkJobFailedAsync(
            dead, deadClaim.LeaseToken, "runner", ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct)).Should().NotBeNull();

        (await s.JobAsync(retried)).State.Should().Be(JobState.Failed);
        (await s.JobAsync(dead)).State.Should().Be(JobState.DeadLettered);
        (await store.RequeueJobAsync(dead, "operator", JobState.DeadLettered, Ct)).Should().NotBeNull();

        await FiledAsync(store, retried, ["given", "attempt:1"], "flow-1");
        var requeued = await s.JobAsync(dead);
        requeued.State.Should().Be(JobState.Enqueued);
        await FiledAsync(store, dead, ["given", "attempt:1"], "flow-2");
        (await TaggedAsync(store, "attempt:1")).Should().BeEquivalentTo([retried, dead]);
    }

    public static async Task DeletingAJob_RemovesItsIndexEntries_AndLeavesOtherJobsEntriesAsync(ContinuationStore s)
    {
        var store = s.Store;
        var deleted = (await store.CreateJobAsync(Tagged(["shared", "only-deleted"], "flow-gone"), ContinuationStore.Client, Ct)).JobId;
        var kept = (await store.CreateJobAsync(Tagged(["shared"], "flow-kept"), ContinuationStore.Client, Ct)).JobId;

        (await store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();

        (await TaggedAsync(store, "shared")).Should().Equal(kept);
        (await store.CountAsync(IJobIndex.TagIndex, "only-deleted", Ct)).Should().Be(0);
        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "flow-gone", Ct)).Should().Be(0);
        (await CorrelatedAsync(store, "flow-kept")).Should().Equal(kept);
    }

    public static async Task RetentionRemovingAJob_RemovesItsIndexEntries_HandlersTagIncludedAsync(ContinuationStore s)
    {
        var store = s.Store;
        var expired = (await store.CreateJobAsync(Tagged(["shared", "only-expired"], "flow-gone"), ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(expired);
        (await store.AddJobTagAsync(expired, claim.LeaseToken, "handler:1", Ct)).Should().BeTrue();
        (await store.MarkJobSucceededAsync(expired, claim.LeaseToken, "runner", null, null, Ct)).Should().NotBeNull();
        await s.AgeAsync(expired, TimeSpan.FromDays(30));
        var kept = (await store.CreateJobAsync(Tagged(["shared"], "flow-kept"), ContinuationStore.Client, Ct)).JobId;
        var week = TimeSpan.FromDays(7);

        var removal = await store.RemoveExpiredJobsAsync(week, week, week, 100, "cleaner", Ct);

        removal.Should().NotBeNull();
        (await store.GetJobAsync(expired, Ct)).Should().BeNull("retention removed the succeeded job");
        (await TaggedAsync(store, "shared")).Should().Equal(kept);
        foreach (var tag in new[] { "only-expired", "handler:1" })
        {
            (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(0, $"the entry for {tag} went with the job");
        }

        (await store.CountAsync(IJobIndex.CorrelationIdIndex, "flow-gone", Ct)).Should().Be(0);
    }

    private static Task<IReadOnlyList<JobId>> TaggedAsync(IJobIndex index, string tag) =>
        index.QueryAsync(IJobIndex.TagIndex, tag, new JobIndexPage(JobIndexPage.MaxSize), Ct);

    private static Task<IReadOnlyList<JobId>> CorrelatedAsync(IJobIndex index, string correlationId) =>
        index.QueryAsync(IJobIndex.CorrelationIdIndex, correlationId, new JobIndexPage(JobIndexPage.MaxSize), Ct);

    /// <summary>Checks the stored job carries exactly the tags and correlation id, and is filed under each of them.</summary>
    private static async Task FiledAsync(IJobStore store, JobId id, IReadOnlyList<string> tags, string correlationId)
    {
        var job = await store.GetJobAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
        job.Tags.Should().Equal(tags, $"job {id} carries its tags in the order given");
        job.CorrelationId.Should().Be(correlationId);
        foreach (var tag in tags)
        {
            (await TaggedAsync(store, tag)).Should().Contain(id, $"job {id} is filed under tag {tag}");
        }

        (await CorrelatedAsync(store, correlationId)).Should().Contain(id, $"job {id} is filed under its correlation id");
    }
}
