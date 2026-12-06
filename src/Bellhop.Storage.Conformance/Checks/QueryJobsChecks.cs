using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The jobs-list read (<see cref="IJobStore.QueryJobsAsync"/>) checked the same way on every store: each store's tests
/// call these with its own <see cref="QueryStore"/>.
/// </summary>
internal static class QueryJobsChecks
{
    public const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly JobQuery _any = new();
    private static readonly TimeSpan _microsecond = TimeSpan.FromMicroseconds(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");
    private static readonly Comparer<JobId> _ordinal = Comparer<JobId>.Create((x, y) => string.CompareOrdinal(x.Value, y.Value));

    private static readonly ImmutableArray<string> _names = ["PlainJob", "send-email", "Send-Email", "send-email-v2"];
    private static readonly ImmutableArray<string> _queues = ["default", "mail", "Mail"];
    private static readonly ImmutableArray<string> _values = ["vip", "VIP", " ", "vip "];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ReadsNewestFirstAsync(QueryStore s)
    {
        var ids = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await s.CreateAsync(createdAt: ConformanceTime.Start.AddMinutes(i)));
        }

        var page = await s.Store.QueryJobsAsync(_any, new JobIndexPage(JobIndexPage.MaxSize), Ct);

        ids.Should().BeInAscendingOrder(_ordinal, "the store gives ids in the order the jobs were created");
        page.Select(j => j.Id).Should().Equal(Enumerable.Reverse(ids));
    }

    public static async Task StartsAfterTheCursor_WhetherOrNotItIsAStoredIdAsync(QueryStore s)
    {
        var ids = new List<JobId>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await s.CreateAsync());
        }

        (await s.Store.DeleteJobAsync(ids[3], "operator", Ct)).Should().NotBeNull();
        JobId[] kept = [ids[5], ids[4], ids[2], ids[1], ids[0]];

        (await ReadAsync(s, ids[4])).Should().Equal([ids[2], ids[1], ids[0]], "the cursor itself is not on the page");
        (await ReadAsync(s, ids[3])).Should().Equal([ids[2], ids[1], ids[0]], "an id between stored ids, of no stored job");
        (await ReadAsync(s, ids[0])).Should().BeEmpty("no id comes after the lowest");
        (await ReadAsync(s, new JobId(ids[1].Value + "5"))).Should().Equal(
            [ids[1], ids[0]], "a longer id sorts ordinally just after the id it starts with");
        (await ReadAsync(s, new JobId("z"))).Should().Equal(kept, "\"z\" sorts after every digit");
        (await ReadAsync(s, new JobId("1"))).Should().Equal(kept, "\"1\" is compared as text, not as the number 1");
        (await ReadAsync(s, new JobId("9999999999999999999"))).Should().Equal(kept, "a 19-digit id beyond any stored number");
        (await ReadAsync(s, new JobId("-"))).Should().BeEmpty("\"-\" sorts before every digit");
        (await ReadAsync(s, null)).Should().Equal(kept);

        static async Task<IReadOnlyList<JobId>> ReadAsync(QueryStore s, JobId? after) =>
            (await s.Store.QueryJobsAsync(_any, new JobIndexPage(JobIndexPage.MaxSize, after), Ct)).Select(j => j.Id).ToList();
    }

    public static async Task PagesOfEverySize_ReturnEachJobOnce_InOrderAsync(QueryStore s)
    {
        var all = new List<JobId>();
        for (var i = 0; i < 7; i++)
        {
            all.Add(await s.CreateAsync(queue: i % 2 == 0 ? "even" : "odd"));
        }

        all.Reverse();
        var even = all.Where((_, i) => i % 2 == 0).ToList();
        for (var size = 1; size <= all.Count + 1; size++)
        {
            (await ReadAllPagesAsync(s.Store, _any, size)).Select(j => j.Id).Should().Equal(all, "pages of {0}", size);
            (await ReadAllPagesAsync(s.Store, new JobQuery(queue: "even"), size)).Select(j => j.Id).Should().Equal(even, "pages of {0}", size);
        }
    }

    public static async Task EachState_ReadsExactlyTheJobsInItAsync(QueryStore s)
    {
        var states = Enum.GetValues<JobState>();
        var inState = new Dictionary<JobState, List<JobId>>();
        foreach (var (state, i) in states.Select((state, i) => (state, i)))
        {
            // One or two jobs in each state, so a state read in place of another shows.
            inState[state] = [];
            for (var n = 0; n <= i % 2; n++)
            {
                inState[state].Add(await s.CreateAsync(state));
            }
        }

        foreach (var state in states)
        {
            (await ReadIdsAsync(s.Store, new JobQuery(state: state))).Should().Equal(Enumerable.Reverse(inState[state]), "only the jobs in {0}", state);
        }
    }

    public static async Task Names_MatchAnyOfThem_Exactly_AndQueue_MatchesExactlyAsync(QueryStore s)
    {
        var plain = await s.CreateAsync(name: "PlainJob", queue: "mail");
        var send = await s.CreateAsync(name: "send-email", queue: "Mail");
        var upper = await s.CreateAsync(name: "Send-Email", queue: "mail2");
        var longer = await s.CreateAsync(name: "send-email-v2", queue: "default");
        var other = await s.CreateAsync(name: "Other", queue: "mail");

        (await ReadIdsAsync(s.Store, new JobQuery(names: ["send-email", "PlainJob"]))).Should().Equal(
            [send, plain], "a name is compared exactly: not by case or prefix");
        (await ReadIdsAsync(s.Store, new JobQuery(names: ["Send-Email"]))).Should().Equal(upper);
        (await ReadIdsAsync(s.Store, new JobQuery(names: ["send-email-v2", "send-email-v2"]))).Should().Equal(longer);
        (await ReadIdsAsync(s.Store, new JobQuery(queue: "mail"))).Should().Equal([other, plain], "a queue is compared exactly");
        (await ReadIdsAsync(s.Store, new JobQuery(queue: "Mail"))).Should().Equal(send);
    }

    public static async Task Tag_MatchesTheJobsFiledUnderItInTheTagIndexAsync(QueryStore s)
    {
        var a = await s.CreateAsync();
        var b = await s.CreateAsync();
        var c = await s.CreateAsync(JobState.Succeeded);
        var d = await s.CreateAsync();
        await s.Store.AddAsync(a, IJobIndex.TagIndex, "team:billing", Ct);
        await s.Store.AddAsync(c, IJobIndex.TagIndex, "team:billing", Ct);
        await s.Store.AddAsync(c, IJobIndex.TagIndex, "vip", Ct);
        await s.Store.AddAsync(b, IJobIndex.CorrelationIdIndex, "team:billing", Ct);
        await s.Store.AddAsync(d, "customer", "team:billing", Ct);
        await s.Store.AddAsync(d, IJobIndex.TagIndex, " ", Ct);

        (await ReadIdsAsync(s.Store, new JobQuery(tag: "team:billing"))).Should().Equal(
            [c, a], "only the tag index is read, and a job in any state");
        (await ReadIdsAsync(s.Store, new JobQuery(tag: "vip"))).Should().Equal(c);
        (await ReadIdsAsync(s.Store, new JobQuery(tag: " "))).Should().Equal([d], "a blank tag is a value like any other");
        (await ReadIdsAsync(s.Store, new JobQuery(tag: "team"))).Should().BeEmpty("a tag is compared exactly");
        (await ReadIdsAsync(s.Store, new JobQuery(tag: "Team:Billing"))).Should().BeEmpty();
        (await ReadIdsAsync(s.Store, new JobQuery(tag: "team:billing", correlationId: "team:billing"))).Should().BeEmpty(
            "no job is filed under both");
    }

    public static async Task CorrelationId_MatchesTheJobsFiledUnderItInTheCorrelationIdIndexAsync(QueryStore s)
    {
        var a = await s.CreateAsync();
        var b = await s.CreateAsync(JobState.DeadLettered);
        var c = await s.CreateAsync();
        await s.Store.AddAsync(a, IJobIndex.CorrelationIdIndex, "order-42", Ct);
        await s.Store.AddAsync(b, IJobIndex.CorrelationIdIndex, "order-42", Ct);
        await s.Store.AddAsync(c, IJobIndex.TagIndex, "order-42", Ct);
        await s.Store.AddAsync(c, "correlation", "order-42", Ct);

        (await ReadIdsAsync(s.Store, new JobQuery(correlationId: "order-42"))).Should().Equal(
            [b, a], "only the correlation id index is read");
        (await ReadIdsAsync(s.Store, new JobQuery(correlationId: "order-4"))).Should().BeEmpty("compared exactly");
        (await ReadIdsAsync(s.Store, new JobQuery(correlationId: "order-42", tag: "order-42"))).Should().BeEmpty();
    }

    public static async Task AnIndexEntryOfNoStoredJob_MatchesNothingAsync(QueryStore s)
    {
        var tagged = await s.CreateAsync();
        var deleted = await s.CreateAsync(JobState.Succeeded);
        await s.Store.AddAsync(tagged, IJobIndex.TagIndex, "t", Ct);
        (await s.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        foreach (var id in new[] { deleted, new JobId("nosuchjob"), new JobId("0000000000000099999") })
        {
            (await s.Store.AddAsync(id, IJobIndex.TagIndex, "t", Ct)).Should().BeTrue();
            (await s.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, "c", Ct)).Should().BeTrue();
        }

        (await ReadIdsAsync(s.Store, new JobQuery(tag: "t"))).Should().Equal([tagged], "only the stored job of the entries");
        (await ReadIdsAsync(s.Store, new JobQuery(correlationId: "c"))).Should().BeEmpty("no entry is of a stored job");
    }

    public static async Task ParentId_MatchesTheJobsItCreatedAsync(QueryStore s)
    {
        var parent = await s.CreateAsync(JobState.Processing);
        var first = await s.CreateAsync(parentId: parent);
        var other = await s.CreateAsync(parentId: first);
        var second = await s.CreateAsync(JobState.Succeeded, parentId: parent);
        await s.CreateAsync();

        (await ReadIdsAsync(s.Store, new JobQuery(parentId: parent))).Should().Equal([second, first], "neither the parent nor a grandchild");
        (await ReadIdsAsync(s.Store, new JobQuery(parentId: first))).Should().Equal(other);
        (await ReadIdsAsync(s.Store, new JobQuery(parentId: new JobId("nosuchjob")))).Should().BeEmpty();
    }

    public static async Task CreatedRange_IncludesItsStart_AndExcludesItsEndAsync(QueryStore s)
    {
        var from = ConformanceTime.Start.AddHours(1);
        var before = from.AddHours(1);
        var justBeforeFrom = await s.CreateAsync(createdAt: from - _microsecond);
        var atFrom = await s.CreateAsync(createdAt: from);
        var justBeforeEnd = await s.CreateAsync(createdAt: before - _microsecond);
        var atEnd = await s.CreateAsync(createdAt: before);

        (await ReadIdsAsync(s.Store, new JobQuery(createdFrom: from))).Should().Equal([atEnd, justBeforeEnd, atFrom], "the start is inclusive");
        (await ReadIdsAsync(s.Store, new JobQuery(createdBefore: before))).Should().Equal([justBeforeEnd, atFrom, justBeforeFrom], "the end is exclusive");
        (await ReadIdsAsync(s.Store, new JobQuery(createdFrom: from, createdBefore: before))).Should().Equal(justBeforeEnd, atFrom);
        (await ReadIdsAsync(s.Store, new JobQuery(createdFrom: from.ToOffset(TimeSpan.FromHours(5)), createdBefore: before.ToOffset(TimeSpan.FromHours(-3)))))
            .Should().Equal([justBeforeEnd, atFrom], "the same instants at other offsets");
        (await ReadIdsAsync(s.Store, new JobQuery(createdFrom: before + _microsecond))).Should().BeEmpty();
    }

    public static async Task EveryCriterionGiven_MustMatchAsync(QueryStore s)
    {
        var parent = await s.CreateAsync(JobState.Succeeded);
        var from = ConformanceTime.Start.AddHours(1);
        var before = from.AddHours(1);
        var inside = from.AddMinutes(30);

        // One job that matches every criterion, and for each criterion one that matches all the others but it.
        var match = await MatchingAsync();
        await MatchingAsync(state: JobState.Scheduled);
        await MatchingAsync(name: "Other");
        await MatchingAsync(queue: "default");
        await MatchingAsync(tag: "other");
        await MatchingAsync(correlationId: "other");
        await MatchingAsync(parentId: match);
        await MatchingAsync(createdAt: from - _microsecond);
        await MatchingAsync(createdAt: before);

        var query = new JobQuery(JobState.Enqueued, ["PlainJob", "send-email"], "mail", "vip", "order-42", parent, from, before);

        (await ReadIdsAsync(s.Store, query)).Should().Equal([match], "every criterion must match");
        (await ReadIdsAsync(s.Store, new JobQuery(JobState.Enqueued, queue: "mail", tag: "vip"))).Should().HaveCount(6, "only the criteria given count");

        async Task<JobId> MatchingAsync(
            JobState state = JobState.Enqueued,
            string name = "send-email",
            string queue = "mail",
            string tag = "vip",
            string correlationId = "order-42",
            JobId? parentId = null,
            DateTimeOffset? createdAt = null)
        {
            var id = await s.CreateAsync(state, createdAt ?? inside, name, queue, parentId ?? parent);
            await s.Store.AddAsync(id, IJobIndex.TagIndex, tag, Ct);
            await s.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, correlationId, Ct);
            return id;
        }
    }

    public static async Task AQueryMatchingNothing_ReadsAnEmptyPageAsync(QueryStore s)
    {
        (await ReadIdsAsync(s.Store, _any)).Should().BeEmpty("the store is empty");
        await s.CreateAsync(name: "PlainJob", queue: "default");
        await s.Store.AddAsync(await s.CreateAsync(JobState.Failed), IJobIndex.TagIndex, "vip", Ct);

        foreach (var query in new JobQuery[]
        {
            new(state: JobState.Cancelled), new(names: ["Nothing"]), new(queue: "nowhere"), new(tag: "never"),
            new(correlationId: "never"), new(parentId: new JobId("nosuchjob")), new(createdFrom: ConformanceTime.Start.AddDays(1)),
            new(createdBefore: ConformanceTime.Start), new(state: JobState.Enqueued, tag: "vip"),
        })
        {
            (await ReadIdsAsync(s.Store, query)).Should().BeEmpty();
        }
    }

    public static async Task EachSummary_HoldsWhatGetJobReadsAsync(QueryStore s)
    {
        var parameters = new Dictionary<string, string> { ["step"] = "2", ["label"] = "\"done\"" };
        var parent = await s.CreateAsync(JobState.Succeeded, parameters: parameters, uniqueKey: "key-1");
        await s.CreateAsync(JobState.Scheduled, parentId: parent, traceParent: TraceParent, traceState: "congo=t61rcWkgMzE");
        await s.CreateAsync(JobState.Failed, parameters: parameters, name: "send-email", queue: "mail");
        var cancelling = await s.CreateAsync(JobState.Processing, traceParent: TraceParent);
        (await s.Store.CancelJobAsync(cancelling, "operator", Ct))!.Changed.Should().BeTrue();
        await s.CreateAsync(JobState.DeadLettered, parentId: parent);
        await s.CreateAsync(JobState.Cancelled);
        await s.CreateAsync(JobState.Unroutable);
        await s.CreateAsync(JobState.Awaiting);

        var page = await s.Store.QueryJobsAsync(_any, new JobIndexPage(JobIndexPage.MaxSize), Ct);

        page.Should().HaveCount(8);
        foreach (var summary in page)
        {
            var job = (await s.Store.GetJobAsync(summary.Id, Ct))!;
            summary.Should().BeEquivalentTo(
                new
                {
                    job.Id,
                    job.Name,
                    job.State,
                    job.Queue,
                    job.Priority,
                    job.CreatedAt,
                    job.ScheduledAt,
                    job.RetryAt,
                    job.Attempt,
                    job.MaxAttempts,
                    job.ParentId,
                },
                "each summary field of {0} is as GetJobAsync reads it",
                summary.Id);
        }

        page.Where(j => j.ParentId == parent).Should().HaveCount(2);
        page.Should().Contain(j => j.ScheduledAt != null).And.Contain(j => j.RetryAt != null).And.Contain(j => j.Attempt > 0);
    }

    /// <summary>
    /// Each summary carries the job's latest progress, every field of it as GetJobAsync reads it, and null for a job
    /// that never reported any; read with or without criteria, and through the tag and correlation id indexes, which
    /// each store reads by another statement.
    /// </summary>
    public static async Task EachSummary_HoldsTheJobsLatestProgress_ReadByCriteriaOrThroughAnIndex_AndNullWithoutAsync(QueryStore s)
    {
        var replaced = await s.CreateAsync();
        var run = await ClaimAsync(s, replaced);
        (await s.Store.SetJobProgressAsync(replaced, run.LeaseToken, 0.25, "first", Ct)).Should().BeTrue();
        (await s.Store.SetJobProgressAsync(replaced, run.LeaseToken, 0.6, "second", Ct)).Should().BeTrue();

        var finished = await s.CreateAsync();
        run = await ClaimAsync(s, finished);
        (await s.Store.SetJobProgressAsync(finished, run.LeaseToken, 1.0 / 3, null, Ct)).Should().BeTrue();
        (await s.Store.MarkJobSucceededAsync(finished, run.LeaseToken, QueryStore.Node, null, Ct)).Should().NotBeNull();

        var retried = await s.CreateAsync();
        run = await ClaimAsync(s, retried);
        (await s.Store.SetJobProgressAsync(retried, run.LeaseToken, 0.9, "attempt 1", Ct)).Should().BeTrue();
        (await s.Store.MarkJobFailedAsync(
            retried, run.LeaseToken, QueryStore.Node, _failure, TimeSpan.Zero, JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
        await s.PassTimeAsync(TimeSpan.FromSeconds(1));
        (await s.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Contain(retried, "its retry is due once time passes");
        run = await ClaimAsync(s, retried);
        (await s.Store.SetJobProgressAsync(retried, run.LeaseToken, 0.1, "attempt 2", Ct)).Should().BeTrue();

        var zero = await s.CreateAsync();
        run = await ClaimAsync(s, zero);
        (await s.Store.SetJobProgressAsync(zero, run.LeaseToken, 0, string.Empty, Ct)).Should().BeTrue();

        var none = await s.CreateAsync();
        var ranWithout = await s.CreateAsync(JobState.Succeeded);
        foreach (var id in new[] { replaced, finished, none })
        {
            await s.Store.AddAsync(id, IJobIndex.TagIndex, "vip", Ct);
        }

        foreach (var id in new[] { retried, zero, ranWithout })
        {
            await s.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, "order-7", Ct);
        }

        var expected = new Dictionary<JobId, (double Fraction, string? Message, int Attempt)?>
        {
            [replaced] = (0.6, "second", 1),
            [finished] = (1.0 / 3, null, 1),
            [retried] = (0.1, "attempt 2", 2),
            [zero] = (0, string.Empty, 1),
            [none] = null,
            [ranWithout] = null,
        };
        var reads = new (string What, JobQuery Query, JobId[] Matched)[]
        {
            ("every job", _any, [ranWithout, none, zero, retried, finished, replaced]),
            ("the processing jobs", new JobQuery(state: JobState.Processing), [zero, retried, replaced]),
            ("the tag", new JobQuery(tag: "vip"), [none, finished, replaced]),
            ("the tag and a state", new JobQuery(tag: "vip", state: JobState.Succeeded), [finished]),
            ("the correlation id", new JobQuery(correlationId: "order-7"), [ranWithout, zero, retried]),
        };

        foreach (var (what, query, matched) in reads)
        {
            var page = await s.Store.QueryJobsAsync(query, new JobIndexPage(JobIndexPage.MaxSize), Ct);

            page.Select(j => j.Id).Should().Equal(matched, "the jobs of {0}", what);
            foreach (var summary in page)
            {
                var stored = (await s.Store.GetJobAsync(summary.Id, Ct))!.Progress;
                summary.Progress.Should().BeEquivalentTo(stored, "the summary of {0}, read by {1}, holds the progress GetJobAsync reads", summary.Id, what);
                if (expected[summary.Id] is { } progress)
                {
                    summary.Progress.Should().NotBeNull("{0} reported progress ({1})", summary.Id, what);
                    (summary.Progress!.Fraction, summary.Progress.Message, summary.Progress.Attempt).Should().Be(
                        progress, "the latest report of {0} ({1})", summary.Id, what);
                }
                else
                {
                    summary.Progress.Should().BeNull("{0} never reported progress ({1})", summary.Id, what);
                }
            }
        }
    }

    public static async Task NullArguments_AndACancelledToken_AreRefusedAsync(QueryStore s)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => s.Store.QueryJobsAsync(null!, new JobIndexPage(10), Ct))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("query");
        await FluentActions.Awaiting(() => s.Store.QueryJobsAsync(_any, null!, Ct))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("page");
        await FluentActions.Awaiting(() => s.Store.QueryJobsAsync(_any, new JobIndexPage(10), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// For a generated set of jobs, each single criterion reads, page by page, exactly the jobs the store's own data
    /// says match it, in descending id order.
    /// </summary>
    public static async Task EachCriterion_ReadsTheJobsTheStoresDataMatchesAsync(QueryStore s, Random random)
    {
        var times = Enumerable.Range(0, 4).Select(i => ConformanceTime.Start.AddSeconds(i)).ToArray();
        var states = Enum.GetValues<JobState>();
        var created = new List<JobId>();
        var count = random.Next(0, 14);
        for (var i = 0; i < count; i++)
        {
            var parent = created.Count > 0 && random.Chance() ? random.Pick(created) : null;
            var id = await s.CreateAsync(random.Pick(states), random.Pick(times), random.Pick(_names), random.Pick(_queues), parent);
            created.Add(id);
            for (var tags = random.Next(3); tags > 0; tags--)
            {
                await s.Store.AddAsync(id, IJobIndex.TagIndex, random.Pick(_values), Ct);
            }

            if (random.Chance())
            {
                await s.Store.AddAsync(id, IJobIndex.CorrelationIdIndex, random.Pick(_values), Ct);
            }
        }

        if (created.Count > 0 && random.Chance())
        {
            var removed = random.Pick(created);
            if ((await s.Store.GetJobAsync(removed, Ct))!.State != JobState.Processing)
            {
                (await s.Store.DeleteJobAsync(removed, "operator", Ct)).Should().NotBeNull();
            }
        }

        await s.Store.AddAsync(new JobId("nosuchjob"), IJobIndex.TagIndex, random.Pick(_values), Ct);
        await s.Store.AddAsync(new JobId("0000000000000099999"), IJobIndex.CorrelationIdIndex, random.Pick(_values), Ct);

        var jobs = await s.AllJobsAsync();
        var cases = new List<(string What, JobQuery Query, Func<JobInfo, bool> Matches)> { ("no criterion", _any, _ => true) };
        cases.AddRange(states.Select(state => ($"state {state}", new JobQuery(state: state), (Func<JobInfo, bool>)(j => j.State == state))));
        var names = _names.Where(_ => random.Chance()).DefaultIfEmpty(random.Pick(_names)).ToList();
        cases.Add(($"names {string.Join(",", names)}", new JobQuery(names: names), j => names.Contains(j.Name, StringComparer.Ordinal)));
        cases.AddRange(_queues.Select(queue => ($"queue {queue}", new JobQuery(queue: queue), (Func<JobInfo, bool>)(j => j.Queue == queue))));
        foreach (var value in _values)
        {
            var tagged = await FiledAsync(s.Store, IJobIndex.TagIndex, value);
            var correlated = await FiledAsync(s.Store, IJobIndex.CorrelationIdIndex, value);
            cases.Add(($"tag '{value}'", new JobQuery(tag: value), j => tagged.Contains(j.Id)));
            cases.Add(($"correlation id '{value}'", new JobQuery(correlationId: value), j => correlated.Contains(j.Id)));
        }

        foreach (var parent in created.Take(4).Append(new JobId("nosuchjob")))
        {
            cases.Add(($"parent {parent}", new JobQuery(parentId: parent), j => j.ParentId == parent));
        }

        foreach (var at in times)
        {
            cases.Add(($"from {at:O}", new JobQuery(createdFrom: at), j => j.CreatedAt >= at));
            cases.Add(($"before {at:O}", new JobQuery(createdBefore: at), j => j.CreatedAt < at));
        }

        foreach (var (what, query, matches) in cases)
        {
            var expected = jobs.Where(matches).Select(j => j.Id).OrderDescending(_ordinal).ToList();
            var size = random.Next(1, 6);

            var read = await ReadAllPagesAsync(s.Store, query, size);

            read.Select(j => j.Id).Should().Equal(expected, "{0} in pages of {1}", what, size);
        }
    }

    private static async Task<ClaimedJob> ClaimAsync(QueryStore s, JobId id)
    {
        var claimed = (await s.Store.ClaimJobByIdAsync(id, QueryStore.Node, QueryStore.Lease, Ct)).Claimed;
        claimed.Should().NotBeNull("{0} is enqueued", id);
        return claimed!;
    }

    private static async Task<IReadOnlyList<JobId>> ReadIdsAsync(IJobStore store, JobQuery query) =>
        (await store.QueryJobsAsync(query, new JobIndexPage(JobIndexPage.MaxSize), Ct)).Select(j => j.Id).ToList();

    /// <summary>Every page of the query, each started after the last id of the one before, until one is not full.</summary>
    private static async Task<List<JobSummary>> ReadAllPagesAsync(IJobStore store, JobQuery query, int size)
    {
        var read = new List<JobSummary>();
        JobId? after = null;
        IReadOnlyList<JobSummary> page;
        do
        {
            page = await store.QueryJobsAsync(query, new JobIndexPage(size, after), Ct);
            page.Count.Should().BeLessThanOrEqualTo(size);
            read.AddRange(page);
            after = page.Count > 0 ? page[^1].Id : after;
        }
        while (page.Count == size && read.Count <= 1000);

        read.Select(j => j.Id).Should().OnlyHaveUniqueItems();
        return read;
    }

    private static async Task<HashSet<JobId>> FiledAsync(IJobStore store, string index, string value)
    {
        var filed = new HashSet<JobId>();
        JobId? after = null;
        IReadOnlyList<JobId> page;
        do
        {
            page = await store.QueryAsync(index, value, new JobIndexPage(JobIndexPage.MaxSize, after), Ct);
            filed.UnionWith(page);
            after = page.Count > 0 ? page[^1] : after;
        }
        while (page.Count == JobIndexPage.MaxSize);

        return filed;
    }
}
