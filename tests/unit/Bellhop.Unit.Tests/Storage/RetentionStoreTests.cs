using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The store removing finished jobs past their state's retention: with everything they hold, by the store's clock, never
/// a job in another state or one held by a batch that has not succeeded, and each check and removal one atomic step
/// against every other call.
/// </summary>
public sealed class RetentionStoreTests
{
    private const string _tag = "team:billing";

    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);

    private static readonly IReadOnlyDictionary<string, string> _cursor = new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered);

    public static TheoryData<JobState> UnfinishedStates => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Awaiting, JobState.Unroutable);

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-119")]
    [MemberData(nameof(FinishedStates))]
    public async Task ExpiredJob_IsRemoved_WithItsHistoryParametersCapturedLogsAndIndexEntries_AndOthersStay(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await FinishedWithEverythingAsync(store, state);
        var bystander = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "elsewhere"), "client", Ct)).JobId;
        await store.AddAsync(bystander, IJobIndex.TagIndex, _tag, Ct);
        var bystanderRun = (await store.ClaimJobByIdAsync(bystander, "node-b", DeadLetters.Lease, Ct)).Claimed!;
        await CapturedLog.AppendAsync(store, bystander, bystanderRun.LeaseToken, "the bystander runs");
        var before = store.Job(id);
        clock.Now += RetentionOf(state) + TimeSpan.FromTicks(1);

        var removed = await RemoveAsync(store);

        removed.Should().ContainSingle().Which.Should().BeEquivalentTo(before, "the call answers the job as it found it");
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(id, Ct)).Should().BeNull("the history goes with the job");
        (await store.GetJobLogAsync(id, Ct)).Should().BeNull("the captured log goes with the job");
        (await store.CountAsync("correlation", "order-7", Ct)).Should().Be(0, "every index entry of the job goes with it");
        (await store.QueryAsync(IJobIndex.TagIndex, _tag, new JobIndexPage(10), Ct)).Should().Equal(bystander);
        store.Job(bystander).State.Should().Be(JobState.Processing);
        (await CapturedLog.MessagesAsync(store, bystander)).Should().Equal("the bystander runs");
        (await RemoveAsync(store)).Should().BeEmpty("a job is removed once");
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-104")]
    [MemberData(nameof(FinishedStates))]
    public async Task JobInItsStateForExactlyItsRetention_IsKept_AndRemovedOnceLongerHasPassed(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await DeadLetters.FinishedAsync(store, state);
        var finishedAt = store.History(id)[^1].At;

        clock.Now = finishedAt + RetentionOf(state);
        (await RemoveAsync(store)).Should().BeEmpty("only longer than the retention removes a job");
        store.Job(id).State.Should().Be(state);

        clock.Now = finishedAt + RetentionOf(state) + TimeSpan.FromTicks(1);
        (await RemoveAsync(store)).Select(j => j.Id).Should().Equal(id);
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-104")]
    [MemberData(nameof(FinishedStates))]
    public async Task EachState_IsJudgedByItsOwnRetention(JobState state)
    {
        var (store, clock) = NewStore();
        var jobs = new Dictionary<JobState, JobId>();
        foreach (var finished in new[] { JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered })
        {
            jobs[finished] = await DeadLetters.FinishedAsync(store, finished);
        }

        clock.Now += TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1);
        var oneDay = TimeSpan.FromDays(1);
        var removed = (await store.RemoveExpiredJobsAsync(
            state == JobState.Succeeded ? oneDay : _week,
            state == JobState.Cancelled ? oneDay : _week,
            state == JobState.DeadLettered ? oneDay : _month,
            500,
            "cleaner",
            Ct)).Jobs;

        removed.Select(j => j.Id).Should().Equal(jobs[state]);
        jobs.Where(pair => pair.Key != state).Should().OnlyContain(pair => store.Job(pair.Value).State == pair.Key);
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [MemberData(nameof(UnfinishedStates))]
    public async Task JobInAnyOtherState_IsNeverRemoved_HoweverOld(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await InStateAsync(store, clock, state);
        var before = store.Job(id);

        clock.Now += TimeSpan.FromDays(3650);
        (await store.RemoveExpiredJobsAsync(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 500, "cleaner", Ct)).Jobs.Should().BeEmpty();

        store.Job(id).Should().BeEquivalentTo(before);
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-141")]
    [MemberData(nameof(FinishedStates))]
    public async Task RequeuedJobThatFinishedAgain_CountsItsRetentionFromWhenItFinishedLast(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await DeadLetters.FinishedAsync(store, state);
        clock.Now += RetentionOf(state) - TimeSpan.FromDays(1);
        (await store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claimed = (await store.ClaimJobAsync(new JobClaim(DeadLetters.Node, ["default"], ["PlainJob"], DeadLetters.Lease), Ct))!;
        await EndAsync(store, claimed, state);
        var finishedAgain = store.History(id)[^1].At;

        clock.Now += TimeSpan.FromDays(2);
        (await RemoveAsync(store)).Should().BeEmpty("the retention counts from when it finished last, not first");

        clock.Now = finishedAgain + RetentionOf(state) + TimeSpan.FromTicks(1);
        (await RemoveAsync(store)).Select(j => j.Id).Should().Equal(id);
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [InlineData("Open", false)]
    [InlineData("Completed", false)]
    [InlineData("Succeeded", true)]
    public async Task ExpiredMemberOfABatch_IsKeptUnlessTheBatchSucceeded(string batchState, bool succeeded)
    {
        var (store, clock) = NewStore();

        // An open batch keeps a third member waiting; its members are in a queue of their own, so no other claim takes one.
        var batch = await store.CreateBatchAsync(
            new NewBatch("batch", [.. Enumerable.Range(0, batchState == "Open" ? 3 : 2).Select(_ => new NewJob("PlainJob", "{}", "batch"))], []),
            "client",
            Ct);
        var (member, other) = (batch.Members[0].JobId, batch.Members[1].JobId);
        await ClaimAndEndAsync(store, member, succeeded ? JobState.Succeeded : JobState.DeadLettered);
        await ClaimAndEndAsync(store, other, JobState.Succeeded);
        var loner = await DeadLetters.FinishedAsync(store, JobState.Succeeded);
        (await store.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(Enum.Parse<BatchState>(batchState));
        clock.Now += _month + TimeSpan.FromDays(1);

        var removed = (await RemoveAsync(store)).Select(j => j.Id).ToList();

        if (succeeded)
        {
            removed.Should().BeEquivalentTo([member, other, loner], "a succeeded batch holds no member back");
        }
        else
        {
            removed.Should().Equal([loner], $"a batch that is {batchState} keeps its members so it can still complete or succeed");
            store.Job(member).State.Should().Be(JobState.DeadLettered);
            (await store.RequeueJobAsync(member, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
            var finishing = batch.Members.Skip(2).Select(creation => creation.JobId).Append(member).ToList();
            foreach (var id in finishing)
            {
                await ClaimAndEndAsync(store, id, JobState.Succeeded);
            }

            (await store.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(BatchState.Succeeded);
            clock.Now += _week + TimeSpan.FromDays(1);
            (await RemoveAsync(store)).Select(j => j.Id).Should().BeEquivalentTo(
                finishing.Append(other), "once the batch has succeeded its members go");
        }
    }

    private static async Task ClaimAndEndAsync(InMemoryJobStore store, JobId id, JobState state) =>
        await EndAsync(store, (await store.ClaimJobByIdAsync(id, DeadLetters.Node, DeadLetters.Lease, Ct)).Claimed!, state);

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-109")]
    public async Task Call_RemovesAtMostMaxCount_InAscendingIdOrder_AndTheRestOnTheNextCalls()
    {
        var (store, clock) = NewStore();
        var ids = Enumerable.Range(0, 7)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Succeeded))
            .ToList();
        clock.Now += _week + TimeSpan.FromSeconds(1);

        var first = (await store.RemoveExpiredJobsAsync(_week, _week, _month, 3, "cleaner", Ct)).Jobs;
        var second = (await store.RemoveExpiredJobsAsync(_week, _week, _month, 3, "cleaner", Ct)).Jobs;
        var third = (await store.RemoveExpiredJobsAsync(_week, _week, _month, 3, "cleaner", Ct)).Jobs;

        first.Select(j => j.Id).Should().Equal(ids.Take(3));
        second.Select(j => j.Id).Should().Equal(ids.Skip(3).Take(3));
        third.Select(j => j.Id).Should().Equal(ids.Skip(6), "fewer than the most, when no more had expired");
        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 3, "cleaner", Ct)).Jobs.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-31")]
    public async Task Call_RejectsARetentionThatIsNotPositiveAndACountBelowOne_AndHonoursCancellation()
    {
        var (store, clock) = NewStore();
        var id = await DeadLetters.FinishedAsync(store, JobState.Succeeded);
        clock.Now += _month + TimeSpan.FromDays(1);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(TimeSpan.Zero, _week, _month, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, -_week, _month, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, TimeSpan.Zero, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, _month, 0, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, _month, 1, "cleaner", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        store.Job(id).State.Should().Be(JobState.Succeeded, "a refused or cancelled call removes nothing");
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [MemberData(nameof(FinishedStates))]
    public async Task CleanupRacingARequeue_EndsRemoved_OrEnqueuedAndStored_AndNeverRemovesTheEnqueuedJob(JobState state)
    {
        // Each order once for certain; the rounds below race them, and may reach only one order on a small machine.
        var (first, firstClock) = NewStore();
        var requeuedFirst = await DeadLetters.FinishedAsync(first, state);
        firstClock.Now += RetentionOf(state) + TimeSpan.FromSeconds(1);
        (await first.RequeueJobAsync(requeuedFirst, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await RemoveAsync(first)).Should().BeEmpty("a requeued job is never removed");
        var (second, secondClock) = NewStore();
        var removedFirst = await DeadLetters.FinishedAsync(second, state);
        secondClock.Now += RetentionOf(state) + TimeSpan.FromSeconds(1);
        (await RemoveAsync(second)).Select(j => j.Id).Should().Equal(removedFirst);
        (await second.RequeueJobAsync(removedFirst, "operator", null, Ct)).Should().BeNull("a removed job is not requeued");

        for (var round = 0; round < 100; round++)
        {
            var (store, clock) = NewStore();
            var id = await DeadLetters.FinishedAsync(store, state);
            clock.Now += RetentionOf(state) + TimeSpan.FromSeconds(1);
            var random = new Random(round);
            var (cleanupSpin, requeueSpin) = (random.Next(2000), random.Next(2000));
            using var start = new Barrier(2);

            var cleanup = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(cleanupSpin);
                    return RemoveAsync(store);
                },
                Ct);
            var requeue = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(requeueSpin);
                    return store.RequeueJobAsync(id, "operator", null, Ct);
                },
                Ct);
            var (removed, requeued) = (await cleanup, await requeue);

            if (removed.Count == 1)
            {
                requeued.Should().BeNull($"round {round}: the cleanup came first, so the requeue found no job");
                (await store.GetJobAsync(id, Ct)).Should().BeNull($"round {round}");
            }
            else
            {
                removed.Should().BeEmpty($"round {round}");
                requeued!.Outcome.Should().Be(JobRequeueOutcome.Requeued, $"round {round}: the requeue came first");
                store.Job(id).State.Should().Be(JobState.Enqueued, $"round {round}: a requeued job is never removed");
                (await RemoveAsync(store)).Should().BeEmpty($"round {round}");
            }
        }

    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-164")]
    public async Task CallersOnSeveralNodesAtOnce_RemoveEachExpiredJobExactlyOnce()
    {
        var (store, clock) = NewStore();
        var expired = Enumerable.Range(0, 300)
            .Select(i => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), i % 3 == 0 ? JobState.DeadLettered : JobState.Succeeded))
            .ToHashSet();
        clock.Now += _month + TimeSpan.FromDays(1);

        var callers = Enumerable.Range(0, 4).Select(_ => Task.Run(
            async () =>
            {
                var mine = new List<JobId>();
                while (await store.RemoveExpiredJobsAsync(_week, _week, _month, 7, "cleaner", Ct) is { Jobs: { Count: > 0 } batch })
                {
                    mine.AddRange(batch.Select(j => j.Id));
                }

                return mine;
            },
            Ct));
        var removed = (await Task.WhenAll(callers)).SelectMany(ids => ids).ToList();

        removed.Should().OnlyHaveUniqueItems("no job is removed twice").And.BeEquivalentTo(expired);
        (await RemoveAsync(store)).Should().BeEmpty("every expired job was removed");
    }

    [Fact]
    [Trait("Req", "INV-119")]
    [Trait("Req", "REQ-145")]
    public async Task ReaderBesideCleanupAndDeletes_NeverSeesAStoredJobWithoutItsHistory_OrHistoryLogsOrIndexEntriesLeftBehind()
    {
        var (store, clock) = NewStore();
        var ids = new List<JobId>();
        for (var i = 0; i < 120; i++)
        {
            var id = await FinishedWithEverythingAsync(store, i % 2 == 0 ? JobState.Succeeded : JobState.DeadLettered, $"order-{i}");
            ids.Add(id);
        }

        using var done = new CancellationTokenSource();
        var passes = new int[1];
        var reader = Task.Run(
            async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    foreach (var id in ids)
                    {
                        // Read the parts first and the job last: a part missing while the job is still stored is a leak.
                        var history = await store.GetJobHistoryAsync(id, Ct);
                        var lines = await store.GetJobLogAsync(id, Ct);
                        var entries = await store.CountAsync("correlation", $"order-{ids.IndexOf(id)}", Ct);
                        var job = await store.GetJobAsync(id, Ct);
                        if (history is null || lines is null || entries == 0)
                        {
                            job.Should().BeNull($"job {id} lost a part while it was still stored");
                        }

                        if (job is not null)
                        {
                            job.Parameters.Should().BeEquivalentTo(_cursor);
                        }

                    }

                    Interlocked.Increment(ref passes[0]);
                }
            },
            Ct);

        var deleted = new List<JobId>();
        for (var step = 0; step < 60; step++)
        {
            clock.Now += TimeSpan.FromDays(1);
            await store.RemoveExpiredJobsAsync(_week, _week, _month, 3, "cleaner", Ct);
            if (step % 5 == 0 && ids.Except(deleted).ToList() is [var target, ..] && await store.DeleteJobAsync(target, "operator", Ct) is not null)
            {
                deleted.Add(target);
            }

            // Each step races the reader's next pass.
            var seen = Volatile.Read(ref passes[0]);
            await Eventually.Async(() => Volatile.Read(ref passes[0]) > seen || reader.IsCompleted, "the reader made another pass");
        }

        await done.CancelAsync();
        await reader;
        foreach (var (id, i) in ids.Select((id, i) => (id, i)))
        {
            (await store.GetJobAsync(id, Ct)).Should().BeNull("every job was removed by retention or deleted");
            (await store.GetJobHistoryAsync(id, Ct)).Should().BeNull();
            (await store.GetJobLogAsync(id, Ct)).Should().BeNull();
            (await store.CountAsync("correlation", $"order-{i}", Ct)).Should().Be(0);
        }

        deleted.Should().NotBeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-118")]
    [Trait("Req", "INV-119")]
    [Trait("Req", "REQ-145")]
    public async Task Property_ADeadLetterLeavesOnlyByItsRetentionOrADelete_AndEveryStoredJobKeepsItsParts()
    {
        var removedBy = new Dictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(40, async random =>
        {
            var (store, clock) = NewStore();
            var ids = new List<JobId>();
            var gone = new HashSet<JobId>();
            for (var step = 0; step < 80; step++)
            {
                var live = ids.Where(id => !gone.Contains(id)).Select(id => store.Job(id)).ToList();
                JobInfo? Pick(params JobState[] states)
                {
                    var candidates = live.Where(job => states.Length == 0 || states.Contains(job.State)).ToList();
                    return candidates.Count == 0 ? null : random.Pick(candidates);
                }

                switch (random.Next(9))
                {
                    case 0 or 1:
                        // A queue of its own, so the claim that finishes it cannot take a requeued job instead.
                        var fresh = new NewJob("PlainJob", "{}", $"q{ids.Count}");
                        var (id, token) = await DeadLetters.ClaimedAsync(store, fresh);
                        await CapturedLog.AppendAsync(store, id, token, "attempt 1 started");
                        await EndAsync(store, new ClaimedJob(store.Job(id), token, TimeSpan.Zero), random.Pick([JobState.DeadLettered, JobState.Succeeded, JobState.Cancelled]));
                        await store.AddAsync(id, "correlation", $"order-{ids.Count}", Ct);
                        ids.Add(id);
                        break;
                    case 2 when Pick(JobState.DeadLettered, JobState.Succeeded, JobState.Cancelled) is { } finished:
                        await store.RequeueJobAsync(finished.Id, "operator", random.Chance() ? null : JobState.DeadLettered, Ct);
                        break;
                    case 3 when Pick(JobState.Enqueued) is { } waiting:
                        var claimed = await store.ClaimJobAsync(new JobClaim(DeadLetters.Node, [waiting.Queue], [waiting.Name], DeadLetters.Lease), Ct);
                        if (claimed is not null)
                        {
                            await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, DeadLetters.Node, RunOutcome.Failed(DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                        }

                        break;
                    case 4 when Pick() is { } target:
                        await store.DeleteJobAsync(target.Id, "operator", Ct);
                        gone.Add(target.Id);
                        removedBy["delete"] = removedBy.GetValueOrDefault("delete") + 1;
                        break;
                    case 5 or 6:
                        clock.Now += TimeSpan.FromDays(random.Next(1, 12));
                        break;
                    default:
                        var now = clock.Now;
                        var expected = live
                            .Where(job => job.State is JobState.Succeeded or JobState.Cancelled or JobState.DeadLettered
                                && now - store.History(job.Id)[^1].At > RetentionOf(job.State))
                            .Select(job => job.Id)
                            .ToList();
                        var removed = await RemoveAsync(store);
                        removed.Select(j => j.Id).Should().BeEquivalentTo(expected, $"step {step}: exactly the expired finished jobs are removed");
                        foreach (var job in removed)
                        {
                            gone.Add(job.Id);
                            removedBy[job.State.ToString()] = removedBy.GetValueOrDefault(job.State.ToString()) + 1;
                        }

                        break;
                }

                for (var i = 0; i < ids.Count; i++)
                {
                    var stored = await store.GetJobAsync(ids[i], Ct);
                    if (gone.Contains(ids[i]))
                    {
                        stored.Should().BeNull($"step {step}: job {ids[i]} left only by retention or a delete");
                        (await store.GetJobHistoryAsync(ids[i], Ct)).Should().BeNull($"step {step}");
                        (await store.GetJobLogAsync(ids[i], Ct)).Should().BeNull($"step {step}");
                        (await store.CountAsync("correlation", $"order-{i}", Ct)).Should().Be(0, $"step {step}");
                    }
                    else
                    {
                        stored.Should().NotBeNull($"step {step}: job {ids[i]} was neither expired and cleaned up nor deleted");
                        (await store.GetJobHistoryAsync(ids[i], Ct)).Should().NotBeNullOrEmpty($"step {step}");
                        (await CapturedLog.MessagesAsync(store, ids[i])).Should().Equal(["attempt 1 started"], $"step {step}: a requeue keeps the log");
                        (await store.CountAsync("correlation", $"order-{i}", Ct)).Should().Be(1, $"step {step}");
                    }
                }
            }
        });

        removedBy.Should().ContainKeys("delete", nameof(JobState.DeadLettered), nameof(JobState.Succeeded), nameof(JobState.Cancelled));
        removedBy[nameof(JobState.DeadLettered)].Should().BeGreaterThan(20, "the runs must often remove dead letters by retention");
    }

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    private static async Task<IReadOnlyList<JobInfo>> RemoveAsync(InMemoryJobStore store) => (await store.RemoveExpiredJobsAsync(_week, _week, _month, 500, "cleaner", Ct)).Jobs;

    private static TimeSpan RetentionOf(JobState state) => state == JobState.DeadLettered ? _month : _week;

    /// <summary>A finished job with a history, parameters, a captured log line and entries in two indexes.</summary>
    private static async Task<JobId> FinishedWithEverythingAsync(InMemoryJobStore store, JobState state, string correlation = "order-7")
    {
        var (id, token) = await DeadLetters.ClaimedAsync(store, DeadLetters.Plain(), parameters: _cursor);
        await CapturedLog.AppendAsync(store, id, token, "attempt 1 started");
        await EndAsync(store, new ClaimedJob(store.Job(id), token, TimeSpan.Zero), state);
        await store.AddAsync(id, IJobIndex.TagIndex, _tag, Ct);
        await store.AddAsync(id, "correlation", correlation, Ct);
        store.Job(id).Parameters.Should().BeEquivalentTo(_cursor);
        return id;
    }

    private static async Task EndAsync(InMemoryJobStore store, ClaimedJob claimed, JobState state)
    {
        var (id, token) = (claimed.Job.Id, claimed.LeaseToken);
        if (state == JobState.Cancelled && !store.Job(id).CancellationRequested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        var ended = state switch
        {
            JobState.Succeeded => await store.EndRunAsync(id, token, DeadLetters.Node, RunOutcome.Succeeded(), Ct),
            JobState.DeadLettered => await store.EndRunAsync(id, token, DeadLetters.Node, RunOutcome.Failed(DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted), Ct),
            JobState.Cancelled => await store.EndRunAsync(id, token, DeadLetters.Node, RunOutcome.Cancelled(), Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not a finished state."),
        };
        ended.Should().NotBeNull();
        store.Job(id).State.Should().Be(state);
    }

    /// <summary>A job brought into <paramref name="state"/> through the store's own operations, or written directly when nothing creates it yet.</summary>
    private static async Task<JobId> InStateAsync(InMemoryJobStore store, ManualClock clock, JobState state)
    {
        switch (state)
        {
            case JobState.Awaiting:
                return store.InsertForTest(DeadLetters.Plain(), JobState.Awaiting);
            case JobState.Scheduled:
                return (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", scheduledAt: ConformanceTime.Start.AddDays(5000)), "client", Ct)).JobId;
            case JobState.Enqueued:
                return (await store.CreateJobAsync(DeadLetters.Plain(), "client", Ct)).JobId;
            case JobState.Unroutable:
                var unroutable = (await store.CreateJobAsync(DeadLetters.Plain(), "client", Ct)).JobId;
                clock.Now += TimeSpan.FromMinutes(2);
                (await store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "node-a", Ct)).Should().ContainSingle();
                return unroutable;
            case JobState.Processing:
                return (await DeadLetters.ClaimedAsync(store, DeadLetters.Plain())).Id;
            case JobState.Failed:
                var (failed, token) = await DeadLetters.ClaimedAsync(store, DeadLetters.Plain());
                await store.EndRunAsync(failed, token, DeadLetters.Node, RunOutcome.Failed(DeadLetters.Failure, TimeSpan.FromDays(5000), JobTransitionReason.Failed), Ct);
                return failed;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "Not an unfinished state.");
        }
    }
}
