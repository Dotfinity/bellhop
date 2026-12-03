using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The tags page's read checked the same way on every store: each store's tests call these with a store of its own,
/// empty and with its schema in place. A tag is listed while it has an entry in the secondary index, with its entries
/// counted and, of those, the succeeded and the dead-lettered jobs, read when the call is made; pages follow one another
/// by the store's own cursor and give each tag in use exactly once, in an order no check assumes beyond its being the
/// same for every page.
/// </summary>
internal static class TagSummaryStoreChecks
{
    /// <summary>Every state a job can be in, each of which <see cref="TaggedInAsync"/> puts a tagged job into.</summary>
    public static readonly IReadOnlyList<JobState> States =
    [
        JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Processing, JobState.Failed, JobState.Succeeded,
        JobState.DeadLettered, JobState.Cancelled, JobState.Unroutable,
    ];

    /// <summary>
    /// Tags that differ only in case, in accents or by their key's value, which a store comparing tags other than ordinally
    /// would merge, and tags outside ASCII.
    /// </summary>
    public static readonly IReadOnlyList<string> DistinctTags =
        ["alpha", "Vip", "vip", "café", "cafe", "team:ops", "team:billing", "team", "日本"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A job in <see cref="ContinuationStore.ParentQueue"/> with the tags given.</summary>
    public static NewJob Tagged(IReadOnlyList<string> tags, TimeSpan? delay = null, int maxAttempts = 5, JobId? parentId = null) =>
        new(ContinuationStore.Name, ContinuationStore.Payload, ContinuationStore.ParentQueue, delay: delay, parentId: parentId, maxAttempts: maxAttempts, tags: tags);

    /// <summary>
    /// Creates a job with <paramref name="tags"/> and moves it into <paramref name="state"/> through the store's own
    /// operations: a scheduled one is due a day later, an awaiting one continues an untagged enqueued job, a failed one
    /// retries an hour after its failure, and a processing one is held under a lease of <see cref="ContinuationStore.Lease"/>.
    /// </summary>
    public static async Task<JobId> TaggedInAsync(ContinuationStore s, JobState state, params string[] tags)
    {
        var store = s.Store;
        JobId id;
        switch (state)
        {
            case JobState.Unroutable:
                id = await s.InsertUnroutableAsync(Tagged(tags));
                break;
            case JobState.Awaiting:
                var parent = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
                id = (await store.CreateContinuationAsync(Tagged(tags, parentId: parent), ContinuationCondition.OnSuccess, ContinuationStore.Client, Ct))!.JobId;
                break;
            case JobState.Scheduled or JobState.Enqueued or JobState.Cancelled:
                id = (await store.CreateJobAsync(Tagged(tags, state == JobState.Scheduled ? TimeSpan.FromDays(1) : null), ContinuationStore.Client, Ct)).JobId;
                if (state == JobState.Cancelled)
                {
                    (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                }

                break;
            default:
                id = (await store.CreateJobAsync(Tagged(tags, maxAttempts: state == JobState.DeadLettered ? 1 : 5), ContinuationStore.Client, Ct)).JobId;
                var token = (await s.ClaimAsync(id)).LeaseToken;
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await store.MarkJobSucceededAsync(id, token, "runner", null, Ct) is not null,
                    JobState.Failed => await store.MarkJobFailedAsync(
                        id, token, "runner", ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct) is not null,
                    JobState.DeadLettered => await store.MarkJobFailedAsync(
                        id, token, "runner", ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await s.JobAsync(id)).State.Should().Be(state);
        return id;
    }

    /// <summary>
    /// Reads every page of the store's tags, <paramref name="size"/> at a time, checking each page holds at most that many
    /// and that only the last has no <see cref="TagSummaryList.Next"/>; returns the tags in the order read and the pages.
    /// </summary>
    public static async Task<(IReadOnlyList<TagSummary> Tags, IReadOnlyList<TagSummaryList> Pages)> ReadAllAsync(IJobStore store, int size)
    {
        var tags = new List<TagSummary>();
        var pages = new List<TagSummaryList>();
        string? after = null;
        do
        {
            var page = await store.GetTagSummariesAsync(new TagSummaryPage(size, after), Ct);
            pages.Add(page);
            tags.AddRange(page.Tags);
            page.Tags.Count.Should().BeLessThanOrEqualTo(size, "a page holds at most its size");
            if (page.Next is not null)
            {
                page.Tags.Should().NotBeEmpty("a page with a cursor to the next one holds a tag, so paging moves on");
                page.Next.Length.Should().BeLessThanOrEqualTo(TagSummaryPage.MaxAfterLength, "a cursor can be passed back");
            }

            pages.Count.Should().BeLessThanOrEqualTo(10_000, "paging through a few tags ends");
            after = page.Next;
        }
        while (after is not null);

        return (tags, pages);
    }

    /// <summary>The store's tags, read in one page, as (tag, jobs, succeeded, dead-lettered).</summary>
    public static async Task<IReadOnlyList<(string Tag, long Jobs, long Succeeded, long DeadLettered)>> CountsAsync(IJobStore store)
    {
        var page = await store.GetTagSummariesAsync(new TagSummaryPage(TagSummaryPage.MaxSize), Ct);
        page.Next.Should().BeNull("every tag of the check fits one page");
        return [.. page.Tags.Select(t => (t.Tag, t.Jobs, t.Succeeded, t.DeadLettered))];
    }

    public static async Task EachTag_CountsItsJobs_AndOnlyTheSucceededAndTheDeadLetteredByOutcomeAsync(ContinuationStore s)
    {
        var store = s.Store;
        (await ReadAllAsync(store, 10)).Pages.Should().ContainSingle().Which.Tags.Should().BeEmpty("a new store has no tag in use");

        // One tagged job in every state, and a second succeeded one: succeeded and dead-lettered must not be swapped.
        foreach (var state in States)
        {
            await TaggedInAsync(s, state, "all-states", $"state:{state}");
        }

        await TaggedInAsync(s, JobState.Succeeded, "all-states", $"state:{JobState.Succeeded}");

        // t1 on three jobs and t2 on two, one job carrying both; t2's other job fails and awaits its retry.
        await TaggedInAsync(s, JobState.Enqueued, "t1", "t2");
        await TaggedInAsync(s, JobState.Succeeded, "t1");
        await TaggedInAsync(s, JobState.DeadLettered, "t1");
        await TaggedInAsync(s, JobState.Failed, "t2");

        // A "key:value" tag is the one tag it is, beside its key alone and the key's other values.
        await TaggedInAsync(s, JobState.Succeeded, "team:billing");
        await TaggedInAsync(s, JobState.Enqueued, "team:ops", "team");
        await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct);

        List<(string, long, long, long)> expected =
        [
            ("all-states", States.Count + 1, 2, 1),
            ("t1", 3, 1, 1),
            ("t2", 2, 0, 0),
            ("team:billing", 1, 1, 0),
            ("team:ops", 1, 0, 0),
            ("team", 1, 0, 0),
        ];
        expected.AddRange(States.Select(state => ($"state:{state}", state == JobState.Succeeded ? 2L : 1L, state == JobState.Succeeded ? 2L : 0L, state == JobState.DeadLettered ? 1L : 0L)));
        var counts = await CountsAsync(store);
        counts.Should().BeEquivalentTo(
            expected,
            "each tag counts every job carrying it, of them the succeeded and the dead-lettered only, and a failed job awaiting its retry, a cancelled job and the rest in neither");
        foreach (var (tag, jobs, _, _) in counts)
        {
            (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(jobs, "a tag's jobs are its entries in the index ({0})", tag);
        }
    }

    public static async Task ATagAddedByARunningHandler_IsListedWithItsJob_AndTheCountsFollowTheJobsStateAsync(ContinuationStore s)
    {
        var store = s.Store;
        var id = (await store.CreateJobAsync(Tagged(["created"], maxAttempts: 1), ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(id);

        (await store.AddJobTagAsync(id, claim.LeaseToken, "added:by-handler", Ct)).Should().BeTrue();

        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("created", 1L, 0L, 0L), ("added:by-handler", 1L, 0L, 0L)], "the handler's tag is listed with its job as soon as it is added");

        (await store.MarkJobFailedAsync(id, claim.LeaseToken, "runner", ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct))
            .Should().NotBeNull();
        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("created", 1L, 0L, 1L), ("added:by-handler", 1L, 0L, 1L)], "the job is dead-lettered now");

        (await store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("created", 1L, 0L, 0L), ("added:by-handler", 1L, 0L, 0L)], "the counts are read when the call is made, so a requeued job is dead-lettered no more");

        var again = await s.ClaimAsync(id);
        (await store.MarkJobSucceededAsync(id, again.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("created", 1L, 1L, 0L), ("added:by-handler", 1L, 1L, 0L)], "the handler's tag stays with the job, which has succeeded");
    }

    public static async Task PagingThroughByNext_ReturnsEveryTagOnce_InOneOrder_WhateverThePageSizeAsync(ContinuationStore s)
    {
        var store = s.Store;

        // Each tag on a number of jobs of its own, so a page that mixes up tags' counts shows.
        for (var i = 0; i < DistinctTags.Count; i++)
        {
            for (var j = 0; j <= i % 3; j++)
            {
                await TaggedInAsync(s, j == 1 ? JobState.Succeeded : JobState.Enqueued, DistinctTags[i], DistinctTags[(i + 1) % DistinctTags.Count]);
            }
        }

        var expected = DistinctTags.ToDictionary(tag => tag, _ => 0L, StringComparer.Ordinal);
        for (var i = 0; i < DistinctTags.Count; i++)
        {
            var jobs = (i % 3) + 1;
            expected[DistinctTags[i]] += jobs;
            expected[DistinctTags[(i + 1) % DistinctTags.Count]] += jobs;
        }

        var (whole, _) = await ReadAllAsync(store, TagSummaryPage.MaxSize);
        whole.Select(t => (t.Tag, t.Jobs)).Should().BeEquivalentTo(
            expected.Select(p => (p.Key, p.Value)), "every tag in use is listed once, tags differing only in case or accents apart");

        foreach (var size in new[] { 1, 2, 3, 4, DistinctTags.Count - 1, DistinctTags.Count, DistinctTags.Count + 1 })
        {
            var (tags, pages) = await ReadAllAsync(store, size);

            tags.Select(t => t.Tag).Should().Equal(whole.Select(t => t.Tag), "pages of {0} give every tag once, in the order of every other page size", size);
            tags.Select(t => (t.Tag, t.Jobs, t.Succeeded, t.DeadLettered)).Should().Equal(whole.Select(t => (t.Tag, t.Jobs, t.Succeeded, t.DeadLettered)));
            pages.Should().HaveCount((DistinctTags.Count + size - 1) / size, "only the last page of {0} tags lacks a cursor, and it is never empty", size);
            pages.SkipLast(1).Should().AllSatisfy(p => p.Tags.Should().HaveCount(size, "a page before the last is full"));
        }
    }

    public static async Task ACursorWhoseTagWentOutOfUse_StillLeadsToTheRest_EachTagInUseThroughoutOnceAsync(ContinuationStore s)
    {
        var store = s.Store;
        var jobs = new Dictionary<string, JobId>(StringComparer.Ordinal);
        foreach (var tag in DistinctTags)
        {
            jobs[tag] = await TaggedInAsync(s, JobState.Enqueued, tag);
        }

        var first = await store.GetTagSummariesAsync(new TagSummaryPage(3), Ct);
        first.Tags.Should().HaveCount(3);
        first.Next.Should().NotBeNull("tags follow the first page");
        var cursorTag = first.Tags[^1].Tag;

        // Between the pages the cursor's tag goes out of use and a new tag comes into use.
        (await store.DeleteJobAsync(jobs[cursorTag], "operator", Ct)).Should().NotBeNull();
        await TaggedInAsync(s, JobState.Enqueued, "late");

        var rest = new List<string>();
        var after = first.Next;
        while (after is not null)
        {
            var page = await store.GetTagSummariesAsync(new TagSummaryPage(3, after), Ct);
            rest.AddRange(page.Tags.Select(t => t.Tag));
            after = page.Next;
            rest.Count.Should().BeLessThanOrEqualTo(DistinctTags.Count + 1, "paging ends");
        }

        var read = first.Tags.Select(t => t.Tag).Concat(rest.Where(tag => tag != "late")).ToList();
        read.Should().BeEquivalentTo(DistinctTags, "each tag in use the whole time is read once, the cursor's tag in the first page only");
        rest.Should().OnlyHaveUniqueItems().And.NotContain(cursorTag, "a tag that went out of use is listed no more");
    }

    public static async Task ATagIsListed_OnlyWhileItHasAnEntry_SoDeletionRetentionAndRemovalUnlistItAsync(ContinuationStore s)
    {
        var store = s.Store;

        // Retention first: aging may pass time for every finished job of the store.
        var expiring = await TaggedInAsync(s, JobState.Succeeded, "expiring");
        await s.AgeAsync(expiring, TimeSpan.FromDays(30));
        var week = TimeSpan.FromDays(7);
        (await store.RemoveExpiredJobsAsync(week, week, week, 100, "cleaner", Ct)).Jobs.Should().ContainSingle(j => j.Id == expiring);
        (await CountsAsync(store)).Should().BeEmpty("the tag of the job retention removed has no entry left");

        var deletedEnqueued = await TaggedInAsync(s, JobState.Enqueued, "gone");
        var deletedDeadLetter = await TaggedInAsync(s, JobState.DeadLettered, "gone", "kept");
        await TaggedInAsync(s, JobState.Succeeded, "kept");
        var plain = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
        (await store.AddAsync(plain, IJobIndex.TagIndex, "indexed", Ct)).Should().BeTrue();
        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("gone", 2L, 0L, 1L), ("kept", 2L, 1L, 1L), ("indexed", 1L, 0L, 0L)], "an entry added to the index under the tag index lists its tag");

        (await store.DeleteJobAsync(deletedEnqueued, "operator", Ct)).Should().NotBeNull();
        (await store.DeleteJobAsync(deletedDeadLetter, "operator", Ct)).Should().NotBeNull();
        (await store.RemoveAsync(plain, IJobIndex.TagIndex, "indexed", Ct)).Should().BeTrue();

        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("kept", 1L, 1L, 0L)], "a tag whose jobs were all deleted, or whose last entry was removed, is listed no more, and the others count their jobs left");

        await TaggedInAsync(s, JobState.Enqueued, "gone");
        (await CountsAsync(store)).Should().BeEquivalentTo(
            [("kept", 1L, 1L, 0L), ("gone", 1L, 0L, 0L)], "a tag back in use is listed again, counting only its new job");
    }

    public static async Task ATagOfA_IsNotListedInB_AndBCountsOnlyItsOwnJobsOfASharedTagAsync(IJobStore a, IJobStore b)
    {
        var inA = await CreateAsync(a, ["shared", "a-only"]);
        var token = (await a.ClaimJobByIdAsync(inA, "runner", ContinuationStore.Lease, Ct)).Claimed!.LeaseToken;
        (await a.MarkJobSucceededAsync(inA, token, "runner", null, Ct)).Should().NotBeNull();
        var inB = new[] { await CreateAsync(b, ["shared", "b-only"]), await CreateAsync(b, ["shared"]) };

        (await CountsAsync(a)).Should().BeEquivalentTo([("shared", 1L, 1L, 0L), ("a-only", 1L, 1L, 0L)], "A lists only its own jobs' tags");
        (await CountsAsync(b)).Should().BeEquivalentTo([("shared", 2L, 0L, 0L), ("b-only", 1L, 0L, 0L)], "B lists only its own jobs' tags");

        foreach (var id in inB)
        {
            (await b.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();
        }

        (await CountsAsync(b)).Should().BeEmpty("B's jobs are gone");
        (await CountsAsync(a)).Should().BeEquivalentTo([("shared", 1L, 1L, 0L), ("a-only", 1L, 1L, 0L)], "deleting B's jobs of a shared tag leaves A's");
    }

    public static async Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedExceptionAsync(IJobStore store)
    {
        await CreateAsync(store, ["kept"]);

        (await FluentActions.Awaiting(() => store.GetTagSummariesAsync(null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("page");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.GetTagSummariesAsync(new TagSummaryPage(10), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await CountsAsync(store)).Should().BeEquivalentTo([("kept", 1L, 0L, 0L)], "a refused read changes nothing");
    }

    private static async Task<JobId> CreateAsync(IJobStore store, IReadOnlyList<string> tags) =>
        (await store.CreateJobAsync(Tagged(tags), ContinuationStore.Client, Ct)).JobId;
}
