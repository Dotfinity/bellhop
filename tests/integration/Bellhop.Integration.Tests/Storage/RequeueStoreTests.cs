using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The store requeuing a finished job for an application or operator: a fresh start under the same id, refused for an
/// unfinished job or one whose unique key another active job holds, one atomic step against every other call; and the
/// read of the dead letters a bulk requeue matches.
/// </summary>
public sealed class RequeueStoreTests
{
    private const string _key = KeyTest.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> FinishedStates => KeyHolders.FinishedStates;

    public static TheoryData<JobState> ActiveStates => KeyHolders.ActiveStates;

    public static TheoryData<JobState, JobState> FinishedStatesUnderEveryActiveHolder()
    {
        var data = new TheoryData<JobState, JobState>();
        foreach (var finished in KeyHolders.FinishedStates)
        {
            foreach (var holder in KeyHolders.ActiveStates)
            {
                data.Add(finished.Data, holder.Data);
            }
        }

        return data;
    }

    public static TheoryData<JobState, JobState> FinishedStatesUnderAnotherRequiredState()
    {
        var data = new TheoryData<JobState, JobState>();
        foreach (var state in KeyHolders.FinishedStates)
        {
            foreach (var required in KeyHolders.FinishedStates)
            {
                if (state.Data != required.Data)
                {
                    data.Add(state.Data, required.Data);
                }
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "INV-116")]
    [MemberData(nameof(FinishedStates))]
    public async Task Requeue_OfAFinishedJob_EnqueuesItUnderTheSameId_AtAttemptZero_WithTheRequestCleared_AfterItsHistory(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await DeadLetters.FinishedAsync(store, state);
        var before = store.Job(id);
        var history = store.History(id);
        clock.Now = JobNode.Start.AddHours(3);

        var requeue = await store.RequeueJobAsync(id, "operator", null, Ct);

        (requeue!.Outcome, requeue.PreviousState, requeue.KeyHolderId).Should().Be((JobRequeueOutcome.Requeued, state, (JobId?)null));
        requeue.Job.Should().BeEquivalentTo(store.Job(id), "the call answers the job as it left it");
        var job = store.Job(id);
        (job.Id, job.State, job.Attempt, job.CancellationRequested, job.RetryAt, job.LeaseOwner, job.LeaseExpiresAt)
            .Should().Be((id, JobState.Enqueued, 0, false, (DateTimeOffset?)null, (string?)null, (DateTimeOffset?)null));
        job.Should().BeEquivalentTo(
            before,
            o => o.Excluding(j => j.State).Excluding(j => j.Attempt).Excluding(j => j.CancellationRequested),
            "a requeue resets the attempt and the request and changes nothing else");
        var after = store.History(id);
        after.Take(history.Count).Should().BeEquivalentTo(history, o => o.WithStrictOrdering(), "the earlier history is kept");
        var requeued = after.Should().HaveCount(history.Count + 1).And.Subject.Last();
        (requeued.From, requeued.To, requeued.Reason, requeued.Node, requeued.At, requeued.Failure).Should().Be(
            (state, JobState.Enqueued, JobTransitionReason.Requeued, "operator", clock.Now, (JobFailure?)null));
    }

    [Fact]
    [Trait("Req", "SCN-112")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-123")]
    public async Task DeadLetterAfterFiveAttempts_Requeued_IsClaimedAtAttemptOne()
    {
        var (store, _) = NewStore();
        var id = await DeadLetters.CreateAsync(store, attempts: 5);

        await store.RequeueJobAsync(id, "operator", null, Ct);
        var claimed = await store.ClaimJobAsync(Claim("node-b"), Ct);

        claimed!.Job.Id.Should().Be(id);
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.CancellationRequested).Should().Be((JobState.Processing, 1, "node-b", false));
    }

    [Fact]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-123")]
    public async Task RequeuedJob_WaitsBehindTheJobsOfItsPriorityAlreadyEnqueued()
    {
        var (store, _) = NewStore();
        var id = await DeadLetters.CreateAsync(store);
        var waiting = (await store.CreateJobAsync(DeadLetters.Plain(), "client", Ct)).JobId;

        await store.RequeueJobAsync(id, "operator", null, Ct);

        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(waiting, "a requeued job takes a new place in its queue");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(id);
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [MemberData(nameof(ActiveStates))]
    public async Task Requeue_OfAJobThatIsNotFinished_IsRefused_AndLeavesEveryAttributeUnchanged(JobState state)
    {
        var (store, clock) = NewStore();
        var id = await KeyHolders.CreateAsync(store, clock, state, _key);
        var before = store.Job(id);
        var history = store.History(id);

        var requeue = await store.RequeueJobAsync(id, "operator", null, Ct);

        (requeue!.Outcome, requeue.PreviousState, requeue.KeyHolderId).Should().Be((JobRequeueOutcome.StateRefused, state, (JobId?)null));
        requeue.Job.Should().BeEquivalentTo(before);
        store.Job(id).Should().BeEquivalentTo(before);
        store.History(id).Should().BeEquivalentTo(history, o => o.WithStrictOrdering());
    }

    [Theory]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-129")]
    [MemberData(nameof(FinishedStatesUnderAnotherRequiredState))]
    public async Task Requeue_WithARequiredState_RefusesAJobInAnotherFinishedState(JobState state, JobState required)
    {
        var (store, _) = NewStore();
        var id = await DeadLetters.FinishedAsync(store, state);
        var before = store.Job(id);
        var transitions = store.History(id).Count;

        var requeue = await store.RequeueJobAsync(id, "operator", required, Ct);

        (requeue!.Outcome, requeue.PreviousState).Should().Be((JobRequeueOutcome.StateRefused, state));
        store.Job(id).Should().BeEquivalentTo(before);
        store.History(id).Should().HaveCount(transitions);
        (await store.RequeueJobAsync(id, "operator", state, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued, "its own state is allowed");
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [MemberData(nameof(FinishedStatesUnderEveryActiveHolder))]
    public async Task Requeue_OfAFinishedJobWhoseKeyAnotherActiveJobHolds_IsRefused_NamingTheHolder(JobState state, JobState holderState)
    {
        var (store, clock) = NewStore();
        var finished = await DeadLetters.FinishedAsync(store, state, DeadLetters.Plain(_key));
        var holder = await KeyHolders.CreateAsync(store, clock, holderState, _key);
        var (before, holderBefore) = (store.Job(finished), store.Job(holder));
        var transitions = store.History(finished).Count;

        var requeue = await store.RequeueJobAsync(finished, "operator", null, Ct);

        (requeue!.Outcome, requeue.PreviousState, requeue.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, state, holder));
        requeue.Job.Should().BeEquivalentTo(before);
        store.Job(finished).Should().BeEquivalentTo(before, "the job is unchanged, still finished");
        store.History(finished).Should().HaveCount(transitions);
        store.Job(holder).Should().BeEquivalentTo(holderBefore);
    }

    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(FinishedStates))]
    public async Task RequeuedJobWithAKey_HoldsItAgain(JobState state)
    {
        var (store, _) = NewStore();
        var first = await DeadLetters.FinishedAsync(store, state, DeadLetters.Plain(_key));
        var second = await DeadLetters.FinishedAsync(store, state, DeadLetters.Plain(_key));

        (await store.RequeueJobAsync(first, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        var created = await store.CreateJobAsync(DeadLetters.Plain(_key), "client", Ct);
        (created.Outcome, created.JobId).Should().Be((JobCreationOutcome.Duplicate, first), "the requeued job holds its key again");
        var refused = await store.RequeueJobAsync(second, "operator", null, Ct);
        (refused!.Outcome, refused.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, first));
    }

    [Fact]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    public async Task Requeue_ForAnIdNoJobHas_ReturnsNull()
    {
        var (store, _) = NewStore();

        (await store.RequeueJobAsync(new JobId("no-such-job"), "operator", null, Ct)).Should().BeNull();
        (await store.RequeueJobAsync(Payloads.NthId(1), "operator", JobState.DeadLettered, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task Requeue_RejectsInvalidArguments_AndHonoursCancellation_ChangingNothing()
    {
        var (store, _) = NewStore();
        var id = await DeadLetters.CreateAsync(store);
        var before = store.Job(id);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RequeueJobAsync(null!, "operator", null, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, null!, null, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, " ", null, Ct)).Should().ThrowAsync<ArgumentException>();
        foreach (var unfinished in new[] { JobState.Enqueued, JobState.Processing, JobState.Failed, (JobState)99 })
        {
            await FluentActions.Awaiting(() => store.RequeueJobAsync(id, "operator", unfinished, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, "operator", null, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        store.Job(id).Should().BeEquivalentTo(before);
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-141")]
    public async Task RequeuesOfOneJobAtOnce_RequeueItOnce_AndRefuseTheRest()
    {
        for (var round = 0; round < 50; round++)
        {
            var (store, _) = NewStore();
            var id = await DeadLetters.CreateAsync(store);
            using var start = new Barrier(4);

            var requeues = await Task.WhenAll(Enumerable.Range(0, 4).Select(n => Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    return store.RequeueJobAsync(id, $"node-{n}", null, Ct);
                },
                Ct)));

            requeues.Count(r => r!.Outcome == JobRequeueOutcome.Requeued).Should().Be(1, $"round {round}");
            requeues.Where(r => r!.Outcome != JobRequeueOutcome.Requeued)
                .Should().AllSatisfy(r => (r!.Outcome, r.PreviousState).Should().Be((JobRequeueOutcome.StateRefused, JobState.Enqueued)));
            store.History(id).Count(t => t.Reason == JobTransitionReason.Requeued).Should().Be(1, $"round {round}");
        }
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    public async Task RequeuesOfTwoFinishedJobsWithOneKeyAtOnce_MakeOneActive_AndRefuseTheOtherUnchanged()
    {
        for (var round = 0; round < 100; round++)
        {
            var (store, _) = NewStore();
            JobId[] ids = [await DeadLetters.CreateAsync(store, key: _key), await DeadLetters.SucceededAsync(store, DeadLetters.Plain(_key))];
            var before = ids.Select(store.Job).ToList();
            var random = new Random(round);
            var spins = ids.Select(_ => random.Next(2000)).ToList();
            using var start = new Barrier(2);

            var requeues = await Task.WhenAll(ids.Select((id, n) => Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(spins[n]);
                    return store.RequeueJobAsync(id, "operator", null, Ct);
                },
                Ct)));

            var won = requeues.Should().ContainSingle(r => r!.Outcome == JobRequeueOutcome.Requeued, $"round {round}").Subject!;
            var lost = requeues.Single(r => r!.Outcome != JobRequeueOutcome.Requeued)!;
            (lost.Outcome, lost.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, won.Job.Id), $"round {round}");
            store.Job(lost.Job.Id).Should().BeEquivalentTo(before[Array.IndexOf(ids, lost.Job.Id)], $"round {round}: the losing job is unchanged");
            ids.Count(id => KeyHolders.IsActive(store.Job(id).State)).Should().Be(1, $"round {round}");
        }
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    public async Task RequeueRacingANewEnqueueWithTheKey_LeavesOneActiveJobHoldingIt()
    {
        for (var round = 0; round < 200; round++)
        {
            var (store, _) = NewStore();
            var finished = await DeadLetters.CreateAsync(store, key: _key);
            var before = store.Job(finished);
            var random = new Random(round);
            var (requeueSpin, createSpin) = (random.Next(2000), random.Next(2000));
            using var start = new Barrier(2);

            var requeue = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(requeueSpin);
                    return store.RequeueJobAsync(finished, "operator", null, Ct);
                },
                Ct);
            var create = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(createSpin);
                    return store.CreateJobAsync(DeadLetters.Plain(_key), "client", Ct);
                },
                Ct);
            var (requeued, created) = (await requeue, await create);

            var active = (await KeyHolders.AllJobsAsync(store)).Where(job => KeyHolders.IsActive(job.State)).ToList();
            var holder = active.Should().ContainSingle($"round {round}: at most one active job holds the key").Subject;
            if (requeued!.Outcome == JobRequeueOutcome.Requeued)
            {
                (created.Outcome, created.JobId, holder.Id).Should().Be((JobCreationOutcome.Duplicate, finished, finished), $"round {round}");
            }
            else
            {
                (requeued.Outcome, requeued.KeyHolderId, created.Outcome, holder.Id)
                    .Should().Be((JobRequeueOutcome.KeyHeld, created.JobId, JobCreationOutcome.Created, created.JobId), $"round {round}");
                store.Job(finished).Should().BeEquivalentTo(before, $"round {round}: the refused job is unchanged");
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task QueryDeadLettered_ReadsOnlyTheDeadLetteredJobsThatMatchEveryCriterionGiven()
    {
        var (store, clock) = NewStore();
        var a = await DeadLetterAtAsync(store, clock, 0, "PlainJob", "default", "team:billing");
        var b = await DeadLetterAtAsync(store, clock, 1, "send-welcome-email", "mail");
        var c = await DeadLetterAtAsync(store, clock, 2, "welcome-email", "default", "team:billing");
        var d = await DeadLetterAtAsync(store, clock, 3, "PlainJob", "mail", "team:ops");
        var succeeded = await DeadLetters.SucceededAsync(store);
        await store.AddAsync(succeeded, IJobIndex.TagIndex, "team:billing", Ct);
        await store.AddAsync(b, "correlation", "team:billing", Ct);
        var at = JobNode.Start.AddHours(1);

        (await QueryAsync(store, new DeadLetterQuery())).Should().Equal(a, b, c, d);
        (await QueryAsync(store, new DeadLetterQuery(names: ["PlainJob"]))).Should().Equal(a, d);
        (await QueryAsync(store, new DeadLetterQuery(names: ["send-welcome-email", "welcome-email"]))).Should().Equal(b, c);
        (await QueryAsync(store, new DeadLetterQuery(queue: "mail"))).Should().Equal(b, d);
        (await QueryAsync(store, new DeadLetterQuery(tag: "team:billing"))).Should().Equal([a, c], "only the tag index is read, and only dead letters");
        (await QueryAsync(store, new DeadLetterQuery(tag: "team"))).Should().BeEmpty("a tag is compared exactly");
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: at))).Should().Equal(b, c, d);
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredBefore: at))).Should().Equal(a);
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: at, deadLetteredBefore: at.AddHours(2)))).Should().Equal(b, c);
        (await QueryAsync(store, new DeadLetterQuery(queue: "default", tag: "team:billing", deadLetteredFrom: at))).Should().Equal(c);
        (await QueryAsync(store, new DeadLetterQuery(names: ["PlainJob"], queue: "nowhere"))).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task QueryDeadLettered_RangeIsWhenTheJobWasDeadLettered_NotWhenItWasCreated()
    {
        var (store, clock) = NewStore();
        var (id, token) = await DeadLetters.ClaimedAsync(store, DeadLetters.Plain());
        clock.Now = JobNode.Start.AddDays(1);
        await store.EndRunAsync(id, token, DeadLetters.Node, RunOutcome.Failed(DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted), Ct);

        (await QueryAsync(store, new DeadLetterQuery(deadLetteredBefore: JobNode.Start.AddDays(1)))).Should().BeEmpty();
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: JobNode.Start.AddDays(1)))).Should().Equal(id);
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: JobNode.Start.AddDays(1).ToOffset(TimeSpan.FromHours(5)))))
            .Should().Equal([id], "the same instant at another offset");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task QueryDeadLettered_PagesInAscendingIdOrder_AfterTheCursor()
    {
        var (store, _) = NewStore();
        var ids = new List<JobId>();
        for (var i = 0; i < 7; i++)
        {
            ids.Add(await DeadLetters.CreateAsync(store));
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "elsewhere"), "client", Ct);
        }

        var first = await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3), Ct);
        var second = await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3, first[^1]), Ct);
        var third = await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3, second[^1]), Ct);

        first.Concat(second).Concat(third).Should().Equal(ids);
        third.Should().ContainSingle("fewer than the page size, so no more follow");
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3, third[^1]), Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    public async Task QueryDeadLettered_RejectsNullArguments_AndHonoursCancellation()
    {
        var (store, _) = NewStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.QueryDeadLetteredJobsAsync(null!, new JobIndexPage(10), Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(10), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    public static TheoryData<string> UnusableQueries => new("no names", "null name", "blank name", "long queue", "empty tag", "NUL in tag", "empty range", "reversed range");

    [Theory]
    [Trait("Req", "REQ-142")]
    [MemberData(nameof(UnusableQueries))]
    public void DeadLetterQuery_ThatNoStoreCouldMatchOrKeep_IsRejected(string which)
    {
        Action create = which switch
        {
            "no names" => () => _ = new DeadLetterQuery(names: []),
            "null name" => () => _ = new DeadLetterQuery(names: [null!]),
            "blank name" => () => _ = new DeadLetterQuery(names: ["PlainJob", " "]),
            "long queue" => () => _ = new DeadLetterQuery(queue: new string('q', NewJob.MaxQueueLength + 1)),
            "empty tag" => () => _ = new DeadLetterQuery(tag: string.Empty),
            "NUL in tag" => () => _ = new DeadLetterQuery(tag: "team\0billing"),
            "empty range" => () => _ = new DeadLetterQuery(deadLetteredFrom: JobNode.Start, deadLetteredBefore: JobNode.Start),
            _ => () => _ = new DeadLetterQuery(deadLetteredFrom: JobNode.Start, deadLetteredBefore: JobNode.Start.AddTicks(-1)),
        };

        create.Should().Throw<ArgumentException>();
    }

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], DeadLetters.Lease);

    /// <summary>A dead letter made <paramref name="hours"/> after the test's start, filed under the tag when one is given.</summary>
    private static async Task<JobId> DeadLetterAtAsync(InMemoryJobStore store, ManualClock clock, int hours, string name, string queue, string? tag = null)
    {
        clock.Now = JobNode.Start.AddHours(hours);
        var id = await DeadLetters.CreateAsync(store, name, queue);
        if (tag is not null)
        {
            await store.AddAsync(id, IJobIndex.TagIndex, tag, Ct);
        }

        return id;
    }

    private static Task<IReadOnlyList<JobId>> QueryAsync(InMemoryJobStore store, DeadLetterQuery query) =>
        store.QueryDeadLetteredJobsAsync(query, new JobIndexPage(JobIndexPage.MaxSize), Ct);
}
