using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// <see cref="IJobClient.RequeueDeadLetteredAsync"/>: every matching dead letter is requeued in its own step, the ones
/// whose key is held or whose state changed meanwhile are skipped and counted, and a failure part-way leaves each job
/// as its own step left it. Hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class RequeueDeadLetteredTests
{
    private const string _key = KeyTest.Key;
    private const string _billing = "team:billing";

    private static readonly DateTimeOffset _start = JobNode.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A filter by one criterion or several, and the letters of the dead letters of <see cref="Letters"/> it matches.</summary>
    public static TheoryData<string, string> Filters => new()
    {
        { "name", "ad" },
        { "alias", "bc" },
        { "unregistered name", "e" },
        { "queue", "bd" },
        { "tag", "ac" },
        { "from", "cde" },
        { "before", "ab" },
        { "range", "bc" },
        { "all", "abcde" },
        { "queue and tag", "ac" },
        { "name, queue and range", "d" },
    };

    [Theory]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-101")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(Filters))]
    public async Task Bulk_RequeuesEveryMatchingDeadLetter_AtAttemptZeroWithTheRequestCleared_AndLeavesTheRestAsTheyWere(string filter, string matching)
    {
        await using var test = await KeyTest.StartAsync();
        var letters = await Letters.CreateAsync(test.Store, test.Clock);
        var before = letters.All.ToDictionary(id => id, test.Snapshot);
        test.Clock.Now = _start.AddDays(1);

        var result = await test.Node.Client.RequeueDeadLetteredAsync(FilterFor(filter), Ct);

        result.Should().Be(new DeadLetterRequeueResult(matching.Length, 0, 0));
        foreach (var (letter, id) in letters.DeadLetters)
        {
            var job = test.Store.Job(id);
            if (matching.Contains(letter, StringComparison.Ordinal))
            {
                (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false), $"dead letter {letter} matches");
                var requeued = test.Store.History(id)[^1];
                (requeued.From, requeued.Reason, requeued.Node, requeued.At)
                    .Should().Be((JobState.DeadLettered, JobTransitionReason.Requeued, test.Node.Id, test.Clock.Now));
                test.Store.History(id).Should().HaveCount(before[id].Transitions + 1);
            }
            else
            {
                test.Snapshot(id).Should().BeEquivalentTo(before[id], $"dead letter {letter} does not match, so it stays dead-lettered");
            }
        }

        test.Snapshot(letters.Succeeded).Should().BeEquivalentTo(before[letters.Succeeded], "only dead letters are requeued");
        test.Snapshot(letters.Enqueued).Should().BeEquivalentTo(before[letters.Enqueued]);
        var logged = test.Node.Logged("DeadLettersRequeued").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("Node"), logged.Value("Requeued"), logged.Value("SkippedStateChanged"), logged.Value("SkippedKeyHeld"))
            .Should().Be((2014, LogLevel.Information, (object?)test.Node.Id, (object?)matching.Length, (object?)0, (object?)0));
        logged.Message.Should().NotContain(_billing, "a tag can carry application data");
        test.Node.Logged("JobRequeued").Should().BeEmpty("the history records each job; the bulk logs its counts once");
        test.Events.All.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    public async Task Bulk_SkipsADeadLetterWhoseKeyAnotherActiveJobHolds_LeavingItDeadLettered_AndCountsIt()
    {
        await using var test = await KeyTest.StartAsync();
        var keyed = await DeadLetters.CreateAsync(test.Store, key: _key);
        var plain = await DeadLetters.CreateAsync(test.Store);
        var holder = await test.HolderAsync(JobState.Enqueued);
        var before = test.Snapshot(keyed);

        var result = await test.Node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(1, 0, 1));
        test.Snapshot(keyed).Should().BeEquivalentTo(before, "it stays dead-lettered, unchanged");
        test.Store.Job(plain).State.Should().Be(JobState.Enqueued);
        test.Store.Job(holder).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-100")]
    public async Task Bulk_OfTwoDeadLettersWithOneFreeKey_RequeuesOne_AndSkipsTheOther_WhichTheFirstNowHolds()
    {
        await using var test = await KeyTest.StartAsync();
        var first = await DeadLetters.CreateAsync(test.Store, key: _key);
        var second = await DeadLetters.CreateAsync(test.Store, key: _key);

        var result = await test.Node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(1, 0, 1));
        (test.Store.Job(first).State, test.Store.Job(second).State).Should().Be((JobState.Enqueued, JobState.DeadLettered));
        (await test.Node.Client.EnqueueAsync(new PlainJob("p", 1), new EnqueueOptions { UniqueKey = _key }, Ct))
            .Should().Be(new EnqueueResult(first, WasDuplicate: true));
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Bulk_DoesNotRequeueADeadLetterAnotherCallerRequeuedMeanwhile_AndCountsItAsStateChanged()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(3);
        await using var _ = node;
        var meanwhile = 1;
        node.Store.BeforeRequeue = id =>
        {
            if (id == ids[1] && Interlocked.Exchange(ref meanwhile, 0) == 1)
            {
                store.RequeueJobAsync(id, "operator", null, Ct).GetAwaiter().GetResult()!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
            }
        };

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(2, 1, 0));
        ids.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.Enqueued));
        var requeues = store.History(ids[1]).Where(t => t.Reason == JobTransitionReason.Requeued).ToList();
        requeues.Should().ContainSingle("the bulk did not requeue it again").Which.Node.Should().Be("operator");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Bulk_NeitherRequeuesNorRecreatesADeadLetterDeletedMeanwhile_AndCountsItAsStateChanged()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(3);
        await using var _ = node;
        node.Store.BeforeRequeue = id =>
        {
            if (id == ids[1])
            {
                store.DeleteJobAsync(id, "operator", Ct).GetAwaiter().GetResult();
            }
        };

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(2, 1, 0), "a deleted match left DeadLettered as surely as a requeued one");
        (await store.GetJobAsync(ids[1], Ct)).Should().BeNull("it is not recreated");
        (store.Job(ids[0]).State, store.Job(ids[2]).State).Should().Be((JobState.Enqueued, JobState.Enqueued));
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Bulk_StoreFailurePartWay_KeepsTheJobsAlreadyRequeued_LeavesTheRestDeadLettered_LogsTheCounts_AndThrows()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(5);
        await using var _ = node;
        var failure = new IOException("connection reset");
        node.Store.BeforeRequeue = id =>
        {
            if (id == ids[2])
            {
                throw failure;
            }
        };

        (await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct))
            .Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        ids.Select(id => store.Job(id).State).Should().Equal(
            JobState.Enqueued, JobState.Enqueued, JobState.DeadLettered, JobState.DeadLettered, JobState.DeadLettered);
        ids.Skip(2).Should().AllSatisfy(id => (store.Job(id).Attempt, store.Job(id).CancellationRequested).Should().Be((5, true)));
        var logged = node.Logged("DeadLetterRequeueFailed").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("Requeued"), logged.Value("SkippedStateChanged"), logged.Value("SkippedKeyHeld"), logged.Exception)
            .Should().Be((2015, LogLevel.Error, (object?)2, (object?)0, (object?)0, (Exception?)failure));
        logged.Value("JobId").Should().Be(ids[2].Value, "the failure names the job whose requeue failed");
        node.Logged("DeadLettersRequeued").Should().BeEmpty();

        node.Store.BeforeRequeue = null;
        (await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct))
            .Should().Be(new DeadLetterRequeueResult(3, 0, 0), "calling again requeues the rest, and nothing twice");
        ids.Should().AllSatisfy(id => store.History(id).Count(t => t.Reason == JobTransitionReason.Requeued).Should().Be(1));
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Bulk_StoreFailureReadingTheMatches_ChangesNothing_AndIsLoggedAndThrown()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(2);
        await using var _ = node;
        var failure = new IOException("connection reset");
        node.Store.DeadLetterQueryFailure = failure;

        (await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct))
            .Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        ids.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.DeadLettered));
        var logged = node.Logged("DeadLetterRequeueFailed").Should().ContainSingle().Subject;
        (logged.Value("Requeued"), logged.Value("JobId")).Should().Be(((object?)0, (object?)"none"), "no job was being requeued");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Bulk_OfMoreDeadLettersThanAPage_ReadsThemPageByPage_AndRequeuesEveryOne()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(230);
        await using var _ = node;

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { DeadLetteredFrom = DateTimeOffset.MinValue }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(230, 0, 0));
        ids.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.Enqueued));
        node.Store.DeadLetterPages.Select(p => p.After).Should().Equal(null, ids[99], ids[199]);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "NFR-51")]
    public async Task Bulk_OverAStoreWhosePageDoesNotMoveOn_FailsNamingTheStore_InsteadOfLoopingForever()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(2);
        await using var _ = node;
        node.Store.CorruptDeadLetterPage = page => [.. page.Reverse()];

        var refused = await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain(typeof(ObservedStore).FullName!).And.Contain("ascending");
        (store.Job(ids[1]).State, store.Job(ids[0]).State).Should().Be((JobState.Enqueued, JobState.DeadLettered));
        var logged = node.Logged("DeadLetterRequeueFailed").Should().ContainSingle().Subject;

        // The reversed page gives ids[1] first, then ids[0], which is not after it.
        (logged.Value("Requeued"), logged.Value("JobId")).Should().Be(((object?)1, (object?)ids[0].Value), "the failure names the job out of order");
    }

    public static TheoryData<string> UnusableFilters => new(
        "empty", "blank name", "long name", "blank queue", "empty tag", "long tag", "empty range", "reversed range");

    [Theory]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(UnusableFilters))]
    public async Task Bulk_WithAFilterThatSetsNoCriterionOrCannotMatch_IsRefused_AndChangesNothing(string which)
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(2);
        await using var _ = node;
        var filter = which switch
        {
            "empty" => new DeadLetterFilter(),
            "blank name" => new DeadLetterFilter { Name = " " },
            "long name" => new DeadLetterFilter { Name = new string('n', NewJob.MaxNameLength + 1) },
            "blank queue" => new DeadLetterFilter { Queue = string.Empty },
            "empty tag" => new DeadLetterFilter { Tag = string.Empty },
            "long tag" => new DeadLetterFilter { Tag = new string('t', IJobIndex.MaxValueLength + 1) },
            "empty range" => new DeadLetterFilter { DeadLetteredFrom = _start, DeadLetteredBefore = _start },
            _ => new DeadLetterFilter { DeadLetteredFrom = _start, DeadLetteredBefore = _start.AddDays(-1) },
        };

        var refused = await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(filter, Ct)).Should().ThrowAsync<ArgumentException>();

        refused.Which.ParamName.Should().Be("filter");
        ids.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.DeadLettered));
        node.Store.DeadLetterPages.Should().BeEmpty("the filter is refused before any store call");
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2014 || e.EventId.Id == 2015);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-19")]
    public async Task Bulk_RejectsANullFilter_HonoursCancellation_AndNeedsARunningNode()
    {
        var store = new InMemoryJobStore(new ManualClock(_start));
        var id = await DeadLetters.CreateAsync(store);
        await using var stopped = JobNode.Create(store);
        await using var node = await JobNode.StartAsync(store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var filter = new DeadLetterFilter { Queue = "default" };

        await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.RequeueDeadLetteredAsync(filter, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => stopped.Client.RequeueDeadLetteredAsync(filter, Ct)).Should().ThrowAsync<InvalidOperationException>();

        store.Job(id).State.Should().Be(JobState.DeadLettered);
        node.Logged("DeadLetterRequeueFailed").Should().BeEmpty("the caller's own cancellation is not the store's failure");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task TwoBulkRequeuesWithOverlappingFilters_RequeueEachJobOnce_AndNoReaderSeesAJobEnqueuedWithItsOldAttemptOrRequest()
    {
        for (var round = 0; round < 20; round++)
        {
            var store = new InMemoryJobStore(new ManualClock(_start));
            var ids = new List<JobId>();
            for (var i = 0; i < 40; i++)
            {
                var id = await DeadLetters.CreateAsync(store, queue: i % 2 == 0 ? "mail" : "default");
                if (i % 3 == 0)
                {
                    await store.AddAsync(id, IJobIndex.TagIndex, _billing, Ct);
                }

                ids.Add(id);
            }

            await using var a = await JobNode.StartAsync(store);
            await using var b = await JobNode.StartAsync(store);
            var byQueue = ids.Where((_, i) => i % 2 == 0).ToHashSet();
            var byTag = ids.Where((_, i) => i % 3 == 0).ToHashSet();
            var seenWrong = new ConcurrentQueue<string>();
            using var done = new CancellationTokenSource();
            using var start = new Barrier(3);

            var reader = Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    while (!done.IsCancellationRequested)
                    {
                        foreach (var id in ids)
                        {
                            if (await store.GetJobAsync(id, Ct) is { State: JobState.Enqueued } job && (job.Attempt != 0 || job.CancellationRequested))
                            {
                                seenWrong.Enqueue($"{id} enqueued at attempt {job.Attempt}, requested {job.CancellationRequested}");
                            }
                        }
                    }
                },
                Ct);
            var first = Task.Run(() => { start.SignalAndWait(Ct); return a.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "mail" }, Ct); }, Ct);
            var second = Task.Run(() => { start.SignalAndWait(Ct); return b.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Tag = _billing }, Ct); }, Ct);
            var (byA, byB) = (await first, await second);
            await done.CancelAsync();
            await reader;

            seenWrong.Should().BeEmpty($"round {round}");
            var union = byQueue.Union(byTag).ToList();
            (byA.Requeued + byB.Requeued).Should().Be(union.Count, $"round {round}: each matching job is requeued once across both calls");
            (byA.Requeued + byA.SkippedStateChanged + byA.SkippedKeyHeld).Should().BeLessThanOrEqualTo(byQueue.Count, $"round {round}");
            (byB.Requeued + byB.SkippedStateChanged + byB.SkippedKeyHeld).Should().BeLessThanOrEqualTo(byTag.Count, $"round {round}");
            (byA.SkippedKeyHeld, byB.SkippedKeyHeld).Should().Be((0, 0));
            foreach (var id in ids)
            {
                var requeues = store.History(id).Where(t => t.Reason == JobTransitionReason.Requeued).ToList();
                if (union.Contains(id))
                {
                    requeues.Should().ContainSingle($"round {round}: {id} is requeued once");
                    var job = store.Job(id);
                    (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false));
                }
                else
                {
                    (requeues.Count, store.Job(id).State).Should().Be((0, JobState.DeadLettered), $"round {round}: {id} matches neither filter");
                }
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-144")]
    public async Task BulkRequeueRacingSingleRequeuesAndDeletes_RequeuesEveryJobAtMostOnce_AndRecreatesNoDeletedJob()
    {
        for (var round = 0; round < 20; round++)
        {
            var store = new InMemoryJobStore(new ManualClock(_start));
            var ids = new List<JobId>();
            for (var i = 0; i < 60; i++)
            {
                ids.Add(await DeadLetters.CreateAsync(store));
            }

            await using var operatorNode = await JobNode.StartAsync(store);
            await using var bulkNode = await JobNode.StartAsync(store);
            var singlesRequeued = 0;
            var deleted = new ConcurrentBag<JobId>();
            using var start = new Barrier(3);

            var bulk = Task.Run(() => { start.SignalAndWait(Ct); return bulkNode.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = "default" }, Ct); }, Ct);
            var singles = Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    foreach (var id in ids.Where((_, i) => i % 2 == 1).Reverse())
                    {
                        try
                        {
                            if (await operatorNode.Client.RequeueAsync(id, Ct))
                            {
                                Interlocked.Increment(ref singlesRequeued);
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // The bulk requeued it first, or it was deleted and the call found nothing.
                        }
                    }
                },
                Ct);
            var deletes = Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    foreach (var id in ids.Where((_, i) => i % 3 == 0).Reverse())
                    {
                        if (await operatorNode.Client.DeleteAsync(id, Ct))
                        {
                            deleted.Add(id);
                        }
                    }
                },
                Ct);
            var result = await bulk;
            await singles;
            await deletes;

            deleted.Should().HaveCount(20, $"round {round}: nothing deleted runs, so every delete removes its job");
            foreach (var id in deleted)
            {
                (await store.GetJobAsync(id, Ct)).Should().BeNull($"round {round}: a deleted job is never recreated");
            }

            var survivors = ids.Except(deleted).ToList();
            foreach (var id in survivors)
            {
                var job = store.Job(id);
                (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false), $"round {round}: {id} was requeued");
                store.History(id).Count(t => t.Reason == JobTransitionReason.Requeued).Should().Be(1, $"round {round}: {id} is requeued once");
            }

            result.SkippedKeyHeld.Should().Be(0);
            (result.Requeued + singlesRequeued).Should().BeGreaterThanOrEqualTo(survivors.Count, $"round {round}");
            (result.Requeued + result.SkippedStateChanged).Should().BeLessThanOrEqualTo(ids.Count, $"round {round}");
        }
    }

    private static DeadLetterFilter FilterFor(string which) => which switch
    {
        "name" => new DeadLetterFilter { Name = "PlainJob" },
        "alias" => new DeadLetterFilter { Name = "SendWelcome" },
        "unregistered name" => new DeadLetterFilter { Name = "unregistered" },
        "queue" => new DeadLetterFilter { Queue = "mail" },
        "tag" => new DeadLetterFilter { Tag = _billing },
        "from" => new DeadLetterFilter { DeadLetteredFrom = _start.AddHours(2) },
        "before" => new DeadLetterFilter { DeadLetteredBefore = _start.AddHours(2) },
        "range" => new DeadLetterFilter { DeadLetteredFrom = _start.AddHours(1), DeadLetteredBefore = _start.AddHours(3) },
        "all" => new DeadLetterFilter { DeadLetteredFrom = DateTimeOffset.MinValue },
        "queue and tag" => new DeadLetterFilter { Queue = "default", Tag = _billing },
        "name, queue and range" => new DeadLetterFilter { Name = "PlainJob", Queue = "mail", DeadLetteredFrom = _start.AddHours(1) },
        _ => throw new ArgumentOutOfRangeException(nameof(which), which, "No such filter."),
    };

    /// <summary>How many dead letters match, the bound, and how many a bounded call requeues.</summary>
    public static TheoryData<int, int, int> Bounds => new()
    {
        { 1, 1, 1 },
        { 2, 1, 1 },
        { 2, 3, 2 },
        { 3, 3, 3 },
        { 4, 3, 3 },
        { 100, 100, 100 },
        { 101, 100, 100 },
        { 230, 150, 150 },
        { 230, 250, 230 },
    };

    [Theory]
    [MemberData(nameof(Bounds))]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-311")]
    public async Task Bounded_LooksAtNoMoreThanItsBound_AndSaysMore_ExactlyWhenMatchesRemain(int count, int bound, int requeued)
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(count);
        await using var _ = node;

        var batch = await ((JobClient)node.Client).RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, bound, after: null, Ct);

        batch.Should().Be(new DeadLetterRequeueBatch(new DeadLetterRequeueResult(requeued, 0, 0), count > bound ? ids[requeued - 1] : null));
        batch.More.Should().Be(count > bound);
        ids.Take(requeued).Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.Enqueued), "the first by id are requeued");
        ids.Skip(requeued).Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.DeadLettered), "the rest wait for the next call");
        node.Store.DeadLetterPages.Should().OnlyContain(p => p.Size <= 100, "a page is never larger than the client's page");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-311")]
    public async Task Bounded_CountsASkippedJobAgainstItsBound_AndAFreshCallLooksAtItAgain()
    {
        var store = new InMemoryJobStore(new ManualClock(_start));
        var keyed = await DeadLetters.CreateAsync(store, key: _key);
        var first = await DeadLetters.CreateAsync(store);
        var second = await DeadLetters.CreateAsync(store);
        await store.CreateJobAsync(new NewJob("HolderJob", "{}", "default", uniqueKey: _key), "client", Ct);
        await using var node = await JobNode.StartAsync(store);
        var client = (JobClient)node.Client;
        var filter = new DeadLetterFilter { Name = "PlainJob" };

        (await client.RequeueDeadLetteredAsync(filter, 2, after: null, Ct)).Should().Be(
            new DeadLetterRequeueBatch(new DeadLetterRequeueResult(1, 0, 1), Next: first), "the skipped job is one of the two looked at");
        (store.Job(keyed).State, store.Job(first).State, store.Job(second).State)
            .Should().Be((JobState.DeadLettered, JobState.Enqueued, JobState.DeadLettered));

        (await client.RequeueDeadLetteredAsync(filter, 2, after: null, Ct)).Should().Be(
            new DeadLetterRequeueBatch(new DeadLetterRequeueResult(1, 0, 1), Next: null), "a fresh run looks at the held job again, and the last one is requeued");
        store.Job(second).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-311")]
    public async Task Bounded_WhenTheBoundIsSpentOnJobsWhoseKeyIsHeld_TheNextCallStillGoesOnWithTheRest()
    {
        var store = new InMemoryJobStore(new ManualClock(_start));
        var keyed = await DeadLetters.CreateAsync(store, key: _key);
        var rest = await DeadLetters.CreateAsync(store);
        await store.CreateJobAsync(new NewJob("HolderJob", "{}", "default", uniqueKey: _key), "client", Ct);
        await using var node = await JobNode.StartAsync(store);
        var client = (JobClient)node.Client;
        var filter = new DeadLetterFilter { Name = "PlainJob" };

        var first = await client.RequeueDeadLetteredAsync(filter, 1, after: null, Ct);
        first.Should().Be(
            new DeadLetterRequeueBatch(new DeadLetterRequeueResult(0, 0, 1), Next: keyed), "the one job looked at has its key held");
        await client.RequeueDeadLetteredAsync(filter, 1, first.Next, Ct);

        store.Job(keyed).State.Should().Be(JobState.DeadLettered);
        store.Job(rest).State.Should().Be(
            JobState.Enqueued, "the call said more remain and that calling again goes on with them, so it must not look at the held job again");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task Unbounded_ThePublicCall_RequeuesEveryMatch_PastTheDashboardsBound()
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(1001);
        await using var _ = node;

        (await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct)).Should().Be(new DeadLetterRequeueResult(1001, 0, 0));
        ids.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.Enqueued));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [Trait("Req", "REQ-142")]
    public async Task Bounded_WithABoundBelowOne_IsRefused_AndChangesNothing(int bound)
    {
        var (node, store, ids) = await StartWithDeadLettersAsync(1);
        await using var _ = node;

        var act = () => ((JobClient)node.Client).RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, bound, after: null, Ct);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        store.Job(ids[0]).State.Should().Be(JobState.DeadLettered);
    }

    private static async Task<(JobNode Node, InMemoryJobStore Store, IReadOnlyList<JobId> Ids)> StartWithDeadLettersAsync(int count)
    {
        var store = new InMemoryJobStore(new ManualClock(_start));
        var ids = new List<JobId>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await DeadLetters.CreateAsync(store));
        }

        return (await JobNode.StartAsync(store), store, ids);
    }

    /// <summary>
    /// Five dead letters an hour apart, of several names, queues and tags, and two jobs that are not dead-lettered but
    /// match every filter's name, queue and tag.
    /// </summary>
    private sealed record Letters(IReadOnlyList<(char Letter, JobId Id)> DeadLetters, JobId Succeeded, JobId Enqueued)
    {
        public IEnumerable<JobId> All => DeadLetters.Select(d => d.Id).Append(Succeeded).Append(Enqueued);

        public static async Task<Letters> CreateAsync(InMemoryJobStore store, ManualClock clock)
        {
            (char Letter, string Name, string Queue, string? Tag)[] specs =
            [
                ('a', "PlainJob", "default", _billing),
                ('b', "send-welcome-email", "mail", null),
                ('c', "welcome-email", "default", _billing),
                ('d', "PlainJob", "mail", "team:ops"),
                ('e', "unregistered", "other", null),
            ];
            var letters = new List<(char, JobId)>();
            for (var i = 0; i < specs.Length; i++)
            {
                clock.Now = _start.AddHours(i);
                var id = await TestSupport.DeadLetters.CreateAsync(store, specs[i].Name, specs[i].Queue);
                if (specs[i].Tag is { } tag)
                {
                    await store.AddAsync(id, IJobIndex.TagIndex, tag, Ct);
                }

                letters.Add((specs[i].Letter, id));
            }

            clock.Now = _start.AddHours(1);
            var succeeded = await TestSupport.DeadLetters.SucceededAsync(store, new NewJob("PlainJob", "{}", "mail"));
            await store.AddAsync(succeeded, IJobIndex.TagIndex, _billing, Ct);
            var enqueued = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            await store.AddAsync(enqueued, IJobIndex.TagIndex, _billing, Ct);
            return new Letters(letters, succeeded, enqueued);
        }
    }
}
