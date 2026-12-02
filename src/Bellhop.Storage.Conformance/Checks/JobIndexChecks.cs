using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The secondary index (<see cref="IJobIndex"/>), checked the same way on every store: entries held once, added and removed
/// without a job record, paged in one strict order of the store's own, counted as paged, compared exactly, refused when
/// they break the argument rules, and kept apart from the tags and correlation id the job holds.
/// </summary>
/// <remarks>The checks never assume which order a store pages in: only that it is strict and the same for every read.</remarks>
internal static class JobIndexChecks
{
    public const string Index = "customer";

    public const string Value = "42";

    private static readonly JobIndexPage FirstPage = new(JobIndexPage.MaxSize);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Ids of jobs no store holds, which an entry may still name.</summary>
    public static JobId Id(int n) => new($"zq-{n:D3}");

    public static async Task AnEntry_IsAddedOnce_AndRemovedOnce_AndNeedsNoJobRecordAsync(IJobStore store)
    {
        (await store.AddAsync(Id(1), Index, Value, Ct)).Should().BeTrue("the entry is new, and the index does not check the job exists");
        (await store.AddAsync(Id(1), Index, Value, Ct)).Should().BeFalse("an entry is held at most once");
        (await store.AddAsync(Id(2), Index, Value, Ct)).Should().BeTrue();
        (await store.AddAsync(Id(1), Index, "7", Ct)).Should().BeTrue("another value is another entry");
        (await store.CountAsync(Index, Value, Ct)).Should().Be(2);

        (await store.RemoveAsync(Id(1), Index, Value, Ct)).Should().BeTrue();
        (await store.RemoveAsync(Id(1), Index, Value, Ct)).Should().BeFalse("the entry is gone, so nothing changes");
        (await store.RemoveAsync(Id(3), Index, Value, Ct)).Should().BeFalse("there never was such an entry");

        (await store.QueryAsync(Index, Value, FirstPage, Ct)).Should().Equal([Id(2)], "removing one entry leaves the others under the value");
        (await store.QueryAsync(Index, "7", FirstPage, Ct)).Should().Equal([Id(1)], "removing one entry leaves the job's other entries");
        (await store.CountAsync(Index, Value, Ct)).Should().Be(1);
        (await store.CountAsync(Index, "unused", Ct)).Should().Be(0);
        (await store.QueryAsync(Index, "unused", FirstPage, Ct)).Should().BeEmpty();
    }

    /// <summary>
    /// The ids under one value, paged several sizes at a time, come back each exactly once, in pages of the size asked for
    /// until the last, in one strict order that every read repeats and that a page starting after any of them continues.
    /// </summary>
    public static async Task PagingThroughAValue_ReturnsEachIdOnce_InPagesOfTheSize_InOneStrictOrderEveryReadRepeatsAsync(IJobStore store, int count)
    {
        var ids = Enumerable.Range(0, count).Select(Id).ToList();
        foreach (var id in ids.AsEnumerable().Reverse())
        {
            (await store.AddAsync(id, Index, Value, Ct)).Should().BeTrue();
            (await store.AddAsync(id, Index, "other", Ct)).Should().BeTrue();
        }

        var order = await PagesAsync(store, 7);
        order.SelectMany(p => p).Should().OnlyHaveUniqueItems("each id comes once")
            .And.BeEquivalentTo(ids, "every id under the value comes, and only those");
        order.Select(p => p.Count).Should().Equal(PageSizes(count, 7), "every page but the last is full");
        var sequence = order.SelectMany(p => p).ToList();
        foreach (var size in new[] { 1, 3, count, JobIndexPage.MaxSize })
        {
            (await PagesAsync(store, size)).SelectMany(p => p).Should().Equal(sequence, "pages of {0} follow the same order", size);
        }

        for (var k = 0; k < count; k++)
        {
            (await store.QueryAsync(Index, Value, new JobIndexPage(JobIndexPage.MaxSize, sequence[k]), Ct)).Should()
                .Equal(sequence.Skip(k + 1), "a page after {0} holds the ids that follow it", sequence[k]);
        }

        (await store.CountAsync(Index, Value, Ct)).Should().Be(count, "the count is the number of ids paging returns");
        (await store.QueryAsync(Index, Value, new JobIndexPage(5, Id(999)), Ct)).Should()
            .BeSubsetOf(sequence, "a page may start after an id that is not in the index").And.OnlyHaveUniqueItems();
    }

    /// <summary>Index names and values are compared ordinally and exactly as given: case, white space and length all tell entries apart.</summary>
    public static async Task NamesAndValues_AreComparedOrdinallyAndExactlyAsGivenAsync(IJobStore store)
    {
        (string Index, string Value)[] keys =
        [
            (Index, "acme"), (Index, "Acme"), (Index, " acme"), (Index, "acme "), (Index, " "), ("Customer", "acme"), ("customer ", "acme"),
            (new string('i', IJobIndex.MaxIndexLength), new string('v', IJobIndex.MaxValueLength)),
            (Index, "café"), (Index, "cafe" + (char)0x301),
        ];
        for (var i = 0; i < keys.Length; i++)
        {
            (await store.AddAsync(Id(i), keys[i].Index, keys[i].Value, Ct)).Should().BeTrue("({0}, {1}) is an entry of its own", keys[i].Index, keys[i].Value);
        }

        for (var i = 0; i < keys.Length; i++)
        {
            (await store.QueryAsync(keys[i].Index, keys[i].Value, FirstPage, Ct)).Should()
                .Equal([Id(i)], "only the entry under exactly ({0}, {1}) matches", keys[i].Index, keys[i].Value);
            (await store.CountAsync(keys[i].Index, keys[i].Value, Ct)).Should().Be(1);
        }
    }

    /// <summary>A name or value that breaks the argument rules, a null argument and a cancelled call are refused by every call, and change nothing.</summary>
    public static async Task ArgumentsBreakingTheRules_AndCancelledCalls_AreRefusedByEveryCall_AndChangeNothingAsync(IJobStore store)
    {
        (await store.AddAsync(Id(1), Index, Value, Ct)).Should().BeTrue();
        (string Index, string Value)[] broken =
        [
            ("", Value), ("   ", Value), (new string('i', IJobIndex.MaxIndexLength + 1), Value), ("cust" + (char)0 + "omer", Value),
            ("cust" + (char)0xD800 + "omer", Value), (Index, ""), (Index, new string('v', IJobIndex.MaxValueLength + 1)),
            (Index, "4" + (char)0 + "2"), (Index, "42" + (char)0xDC00),
        ];
        foreach (var (index, value) in broken)
        {
            await FluentActions.Awaiting(() => store.AddAsync(Id(2), index, value, Ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => store.RemoveAsync(Id(1), index, value, Ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => store.QueryAsync(index, value, FirstPage, Ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => store.CountAsync(index, value, Ct)).Should().ThrowAsync<ArgumentException>();
        }

        await FluentActions.Awaiting(() => store.AddAsync(null!, Index, Value, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AddAsync(Id(2), null!, Value, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AddAsync(Id(2), Index, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RemoveAsync(null!, Index, Value, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.QueryAsync(Index, Value, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CountAsync(null!, Value, Ct)).Should().ThrowAsync<ArgumentNullException>();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.AddAsync(Id(2), Index, Value, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RemoveAsync(Id(1), Index, Value, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.QueryAsync(Index, Value, FirstPage, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.CountAsync(Index, Value, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.QueryAsync(Index, Value, FirstPage, Ct)).Should().Equal([Id(1)], "no refused call changed an entry");
    }

    /// <summary>
    /// Entries added and removed directly under the tag and correlation-id indexes change only the index: the job keeps its
    /// tags and correlation id.
    /// </summary>
    public static async Task EntriesAddedOrRemovedDirectly_UnderTheTagAndCorrelationIdIndexes_LeaveTheJobsTagsAndCorrelationIdAsync(IJobStore store)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "indexed", tags: ["vip"], correlationId: "flow-1"), "client", Ct)).JobId;

        (await store.AddAsync(id, IJobIndex.TagIndex, "added", Ct)).Should().BeTrue();
        (await store.RemoveAsync(id, IJobIndex.TagIndex, "vip", Ct)).Should().BeTrue("the store filed the job under its tag");
        (await store.AddAsync(id, IJobIndex.CorrelationIdIndex, "flow-2", Ct)).Should().BeTrue();
        (await store.RemoveAsync(id, IJobIndex.CorrelationIdIndex, "flow-1", Ct)).Should().BeTrue("the store filed the job under its correlation id");

        var job = await store.GetJobAsync(id, Ct);
        job!.Tags.Should().Equal(["vip"], "an entry changed directly does not change the job's tags");
        job.CorrelationId.Should().Be("flow-1", "nor its correlation id");
        (await store.QueryAsync(IJobIndex.TagIndex, "added", FirstPage, Ct)).Should().Equal([id]);
        (await store.CountAsync(IJobIndex.TagIndex, "vip", Ct)).Should().Be(0);
    }

    /// <summary>
    /// Each round, <paramref name="callers"/> callers spread over <paramref name="nodes"/> add one entry at once: exactly one
    /// adds it and it is held once; then they remove it at once: exactly one removes it and it is gone.
    /// </summary>
    public static async Task ManyCallersAddingOrRemovingOneEntryAtOnce_ChangeItOnceAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            var (id, value) = (Id(round), $"race-{round}");
            var added = await RaceAsync(callers, c => nodes[c % nodes.Count].AddAsync(id, Index, value, Ct));
            added.Count(a => a).Should().Be(1, "round {0}: exactly one add finds the entry absent", round);
            (await store.CountAsync(Index, value, Ct)).Should().Be(1, "round {0}: the entry is held once", round);

            var removed = await RaceAsync(callers, c => nodes[c % nodes.Count].RemoveAsync(id, Index, value, Ct));
            removed.Count(r => r).Should().Be(1, "round {0}: exactly one remove finds the entry", round);
            (await store.CountAsync(Index, value, Ct)).Should().Be(0, "round {0}", round);
        }
    }

    private static async Task<T[]> RaceAsync<T>(int callers, Func<int, Task<T>> call)
    {
        using var go = new ManualResetEventSlim();
        var calls = Enumerable.Range(0, callers)
            .Select(c => Task.Run(
                async () =>
                {
                    go.Wait(Ct);
                    return await call(c);
                },
                Ct))
            .ToList();
        go.Set();
        return await Task.WhenAll(calls);
    }

    private static async Task<List<IReadOnlyList<JobId>>> PagesAsync(IJobStore store, int size)
    {
        var pages = new List<IReadOnlyList<JobId>>();
        JobId? after = null;
        while (true)
        {
            var page = await store.QueryAsync(Index, Value, new JobIndexPage(size, after), Ct);
            page.Count.Should().BeLessThanOrEqualTo(size);
            if (page.Count == 0)
            {
                return pages;
            }

            pages.Add(page);
            after = page[^1];
        }
    }

    private static IEnumerable<int> PageSizes(int count, int size)
    {
        for (var left = count; left > 0; left -= size)
        {
            yield return Math.Min(left, size);
        }
    }
}
