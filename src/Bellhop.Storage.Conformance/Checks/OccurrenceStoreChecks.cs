using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.RecurringStore;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Occurrences of recurring jobs, created and decided against the earlier occurrences of the same name, checked the same
/// way on every store: what is in the way, what each overlap policy does then, how waiting occurrences start, and how
/// every start supersedes an earlier occurrence's Unroutable job.
/// </summary>
internal static class OccurrenceStoreChecks
{
    private const string _name = "sync-crm";

    private static readonly (RecurringOccurrenceState State, RecurringOccurrenceSkipReason? Reason) _overlap =
        (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap);

    private static readonly (RecurringOccurrenceState State, RecurringOccurrenceSkipReason? Reason) _queueFull =
        (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull);

    private static readonly (RecurringOccurrenceState State, RecurringOccurrenceSkipReason? Reason) _waiting =
        (RecurringOccurrenceState.Waiting, null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task TheFirstOccurrence_StartsUnderEveryPolicy_EnqueuingItsJobInTheSameWriteAsync(RecurringStore store, OverlapPolicy policy)
    {
        var (decision, window) = await store.TimedAsync(() => store.CreateAsync(_name, policy, payload: "{\"To\":\"crm\",\"Count\":1}"));

        var job = decision.Job.Should().NotBeNull().And.Subject.As<JobInfo>();
        (job.Name, job.Payload, job.Queue, job.State, job.UniqueKey).Should().Be(
            ("PlainJob", "{\"To\":\"crm\",\"Count\":1}", _name, JobState.Enqueued, (string?)null));
        decision.Occurrence.Should().Be(new RecurringOccurrence
        {
            Id = decision.Occurrence.Id,
            RecurringJobName = _name,
            State = RecurringOccurrenceState.Started,
            ScheduledFor = decision.Occurrence.ScheduledFor,
            JobId = job.Id,
        });
        decision.Occurrence.ScheduledFor.Should().BeOnOrAfter(window.Earliest).And.BeOnOrBefore(window.Latest, "an occurrence without an instant is for the store's time");
        decision.Cancellations.Should().BeEmpty();
        (await store.JobAsync(job.Id)).Should().BeEquivalentTo(job, "the decision answers the job as stored");
        (await store.HistoryAsync(job.Id)).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            [((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, Trigger, decision.Occurrence.ScheduledFor)], "the call reads the store's clock once");
        (await store.OccurrencesAsync(_name)).Should().Equal(decision.Occurrence);
    }

    public static async Task AnOccurrenceForAGivenInstant_KeepsThatInstantInUtcAsync(RecurringStore store)
    {
        var instant = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.FromHours(2));

        var decision = await store.TriggerAsync(new NewOccurrence(_name, new NewJob("PlainJob", "{}", _name), OverlapPolicy.Skip, scheduledFor: instant));

        (decision.Occurrence.ScheduledFor, decision.Occurrence.ScheduledFor.Offset).Should().Be((instant, TimeSpan.Zero));
        var read = (await store.OccurrencesAsync(_name)).Should().ContainSingle().Subject;
        (read.ScheduledFor, read.ScheduledFor.Offset).Should().Be((instant, TimeSpan.Zero));
    }

    public static async Task UnderSkip_AnEarlierJobThatIsUnfinished_SkipsTheOccurrence_AndAFinishedOneLetsItStartAsync(
        RecurringStore store, JobState state, bool unfinished)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, state);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        if (unfinished)
        {
            Of(decision).Should().Be(_overlap, "a {0} job is unfinished, so it is in the way", state);
            (decision.Occurrence.JobId, decision.Job).Should().Be(((JobId?)null, (JobInfo?)null));
            (await store.JobsAsync()).Should().ContainSingle("no job was enqueued");
        }
        else
        {
            decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "a {0} job is finished for overlap", state);
            decision.Job!.State.Should().Be(JobState.Enqueued);
        }

        var expected = state == JobState.Unroutable ? JobState.Cancelled : state;
        (await store.JobAsync(earlier)).State.Should().Be(expected, "only a start supersedes an Unroutable job, and nothing else changes the earlier one");
    }

    public static async Task UnderQueue_AnEarlierJobThatIsUnfinished_MakesTheOccurrenceWait_AndAFinishedOneLetsItStartAsync(
        RecurringStore store, JobState state, bool unfinished)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, state);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue);

        decision.Occurrence.State.Should().Be(unfinished ? RecurringOccurrenceState.Waiting : RecurringOccurrenceState.Started, "the earlier job is {0}", state);
        (decision.Job is not null).Should().Be(!unfinished, "only a started occurrence has a job");
    }

    public static async Task AJobMarkedCancelledWhileItsHandlerMayStillRun_CountsAsFinishedAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        await store.Store.CancelJobAsync(earlier, "operator", Ct);

        // The lease ended: the store cancels the requested job, though its handler may still be running somewhere.
        await store.LoseLeaseAsync(earlier, JobState.Cancelled);
        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    public static async Task AnUnroutableJobThatAHandlerBringsBack_IsUnfinishedAgainAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Unroutable);
        await store.MoveAsync(earlier, JobState.Enqueued);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        Of(decision).Should().Be(_overlap);
        (await store.JobAsync(earlier)).State.Should().Be(JobState.Enqueued);
    }

    public static async Task AnEarlierJobNoLongerStored_CountsAsFinishedAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);
        (await store.Store.DeleteJobAsync(earlier, "operator", Ct)).Should().NotBeNull();

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    public static async Task ASkippedOccurrence_IsRecordedWithNoJob_AndLeavesTheProcessingJobTheOnlyOneAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        await store.PassTimeAsync(TimeSpan.FromMinutes(6));
        var before = await store.JobAsync(earlier);

        var (decision, window) = await store.TimedAsync(() => store.CreateAsync(_name, OverlapPolicy.Skip));

        decision.Occurrence.Should().Be(new RecurringOccurrence
        {
            Id = decision.Occurrence.Id,
            RecurringJobName = _name,
            State = RecurringOccurrenceState.Skipped,
            ScheduledFor = decision.Occurrence.ScheduledFor,
            SkipReason = RecurringOccurrenceSkipReason.Overlap,
        });
        decision.Occurrence.ScheduledFor.Should().BeOnOrAfter(window.Earliest).And.BeOnOrBefore(window.Latest);
        decision.Job.Should().BeNull();
        decision.Cancellations.Should().BeEmpty();
        (await store.JobsAsync()).Should().ContainSingle("no job was enqueued").Which.Should().BeEquivalentTo(before, "the earlier job is left as it was");
        var occurrences = await store.OccurrencesAsync(_name);
        occurrences.Select(o => o.State).Should().Equal(RecurringOccurrenceState.Started, RecurringOccurrenceState.Skipped);
        occurrences[1].Should().Be(decision.Occurrence);
    }

    public static async Task OccurrencesOfTwoRecurringJobsOfOneJobType_AreEachDecidedOnlyAgainstTheirOwnAsync(RecurringStore store)
    {
        await store.StartedAsync("tenant-1-export", OverlapPolicy.Skip, JobState.Processing, payload: "{\"To\":\"tenant-1\",\"Count\":1}");

        var other = await store.CreateAsync("tenant-2-export", OverlapPolicy.Skip, payload: "{\"To\":\"tenant-2\",\"Count\":2}");
        var same = await store.CreateAsync("tenant-1-export", OverlapPolicy.Skip);

        (other.Occurrence.State, other.Job!.Payload).Should().Be((RecurringOccurrenceState.Started, "{\"To\":\"tenant-2\",\"Count\":2}"));
        same.Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped);
        var first = (await store.OccurrencesAsync("tenant-1-export")).Select(o => o.Id).ToList();
        first.Should().HaveCount(2).And.BeInAscendingOrder();
        (await store.OccurrencesAsync("tenant-2-export")).Should().ContainSingle()
            .Which.Id.Should().BeInRange(first[0] + 1, first[1] - 1, "ids increase across every recurring job's occurrences, in creation order");
        (await store.OccurrencesAsync("never-triggered")).Should().BeEmpty();
    }

    public static async Task UnderSkip_AWaitingEarlierOccurrence_IsInTheWay_ThoughNoEarlierJobIsUnfinishedAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        (await store.CreateAsync(_name, OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        await store.MoveAsync(first, JobState.Succeeded);

        // The policy was edited from Queue to Skip while the occurrence waited.
        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        Of(decision).Should().Be(_overlap, "a new occurrence never starts ahead of a waiting one");
    }

    public static async Task UnderQueue2_TwoOccurrencesWaitWithNoJob_WhileTheEarlierJobProcessesAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);

        var second = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var third = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);

        foreach (var decision in new[] { second, third })
        {
            Of(decision).Should().Be(_waiting);
            (decision.Occurrence.JobId, decision.Job, decision.Cancellations.Count).Should().Be(((JobId?)null, (JobInfo?)null, 0));
        }

        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(earlier, "a waiting occurrence has no job yet");
    }

    public static async Task UnderQueue2_AnOccurrenceWaitsBehindAWaitingOne_ThoughTheEarlierJobSucceededAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        await store.MoveAsync(first, JobState.Succeeded);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "a waiting occurrence is in the way");
        (await store.OccurrencesAsync(_name)).Select(o => o.State).Should().Equal(
            RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting, RecurringOccurrenceState.Waiting);
    }

    public static async Task UnderPlainQueue_OneOccurrenceWaits_AndTheNextIsSkippedAsQueueFull_LeavingTheOthersAloneAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
        var processing = await store.JobAsync(earlier);

        var full = await store.CreateAsync(_name, OverlapPolicy.Queue);

        Of(full).Should().Be(_queueFull);
        full.Job.Should().BeNull();
        full.Cancellations.Should().BeEmpty();
        (await store.OccurrencesAsync(_name)).Skip(1).Should().Equal(waiting.Occurrence, full.Occurrence);
        (await store.JobsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(processing);
    }

    public static async Task UnderPlainQueue_AnOccurrenceIsSkippedAsQueueFull_ThoughTheEarlierJobSucceeded_WhileItsSuccessorStillWaitsAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);
        await store.MoveAsync(first, JobState.Succeeded);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue);

        Of(decision).Should().Be(_queueFull);
    }

    public static async Task Queue3AndPlainQueue_EachHoldTheirOwnMaximumOfWaitingOccurrences_ThenSkipAsQueueFullAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync("queue-3", OverlapPolicy.Queue, JobState.Processing, max: 3);
        await store.StartedAsync("plain-queue", OverlapPolicy.Queue, JobState.Processing);
        var processing = await store.JobAsync(earlier);

        var three = new List<OccurrenceDecision>();
        var plain = new List<OccurrenceDecision>();
        for (var i = 0; i < 4; i++)
        {
            three.Add(await store.CreateAsync("queue-3", OverlapPolicy.Queue, max: 3));
            plain.Add(await store.CreateAsync("plain-queue", OverlapPolicy.Queue));
        }

        three.Select(Of).Should().Equal(_waiting, _waiting, _waiting, _queueFull);
        plain.Select(Of).Should().Equal(_waiting, _queueFull, _queueFull, _queueFull);
        three.Concat(plain).Should().OnlyContain(d => d.Cancellations.Count == 0 && d.Occurrence.JobId == null && d.Job == null);
        (await store.JobAsync(earlier)).Should().BeEquivalentTo(processing);
        (await store.JobsAsync()).Should().HaveCount(2, "a waiting occurrence has no job yet");
    }

    public static async Task WaitingOccurrences_StartOneAtATime_InCreationOrder_EachWithTheJobItWasCreatedWithAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"second\",\"Count\":2}");
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"third\",\"Count\":3}");
        (await store.StartWaitingAsync()).Should().BeEmpty("the first job still processes");

        await store.MoveAsync(first, JobState.Succeeded);
        await store.PassTimeAsync(TimeSpan.FromMinutes(1));
        var waiting = await store.OccurrencesAsync(_name);
        var (starts, window) = await store.TimedAsync(() => store.StartWaitingAsync("node-b"));
        var started = starts.Should().ContainSingle().Subject;

        started.Occurrence.Should().Be(waiting[1] with { State = RecurringOccurrenceState.Started, JobId = started.Job!.Id });
        (started.Job.Payload, started.Job.State, started.Job.Queue).Should().Be(("{\"To\":\"second\",\"Count\":2}", JobState.Enqueued, _name));
        var created = (await store.HistoryAsync(started.Job.Id)).Should().ContainSingle().Subject;
        (created.From, created.To, created.Reason, created.Node).Should().Be(((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, "node-b"));
        created.At.Should().BeOnOrAfter(window.Earliest).And.BeOnOrBefore(window.Latest, "the job is created when the occurrence starts");
        started.Cancellations.Should().BeEmpty();
        (await store.OccurrencesAsync(_name))[2].Should().Be(waiting[2], "the third waits behind the second's job");
        (await store.StartWaitingAsync()).Should().BeEmpty("the second's job is unfinished");

        await store.MoveAsync(started.Job.Id, JobState.Succeeded);
        var last = (await store.StartWaitingAsync()).Should().ContainSingle().Subject;

        (last.Occurrence.Id, last.Job!.Payload).Should().Be((waiting[2].Id, "{\"To\":\"third\",\"Count\":3}"));
        (await store.StartWaitingAsync()).Should().BeEmpty("no occurrence waits any more");
    }

    public static async Task AWaitingOccurrence_StartsOnceTheEarlierJobFinishesAnyWay_ButNotWhileItWaitsForItsRetryAsync(
        RecurringStore store, JobState end, bool starts)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        await store.MoveAsync(first, end);
        var started = await store.StartWaitingAsync();

        started.Select(d => d.Occurrence.Id).Should().Equal(starts ? [waiting.Occurrence.Id] : [], "the earlier job is {0}", end);
        (await store.OccurrencesAsync(_name))[1].State.Should().Be(starts ? RecurringOccurrenceState.Started : RecurringOccurrenceState.Waiting);
    }

    public static async Task StartingWaitingOccurrences_StartsEachRecurringJobsEarliest_AndNoMoreThanAskedAsync(RecurringStore store)
    {
        foreach (var name in new[] { "a-job", "b-job" })
        {
            var first = await store.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            await store.CreateAsync(name, OverlapPolicy.Queue);
            await store.MoveAsync(first, JobState.Succeeded);
        }

        var one = await store.StartWaitingAsync(maxCount: 1);
        var rest = await store.StartWaitingAsync(maxCount: 1);

        one.Concat(rest).Select(d => d.Occurrence.RecurringJobName).Should().BeEquivalentTo("a-job", "b-job");
        (one.Count, rest.Count).Should().Be((1, 1));
        (await store.StartWaitingAsync()).Should().BeEmpty();
    }

    /// <summary>Each round, the nodes create an occurrence of one new name at once: one finds nothing in the way and starts.</summary>
    public static async Task OccurrencesOfOneNameCreatedFromSeveralNodesAtOnce_StartOneJob_AndSkipTheRestAsync(
        RecurringStore store, IReadOnlyList<IJobStore> nodes, int rounds)
    {
        // Skips the test on a store that keeps no occurrences, before any call races.
        await store.TriggerAsync(Occurrence("before-the-races", OverlapPolicy.Skip));
        for (var round = 0; round < rounds; round++)
        {
            var name = $"job-{round}";
            var decisions = await RaceGate.RunAsync(
                nodes.Count, n => nodes[n].CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Skip), $"node-{n}", Ct));

            decisions.Should().ContainSingle(d => d.Occurrence.State == RecurringOccurrenceState.Started, "round {0}: decisions for a name are made one after another", round);
            decisions.Count(d => Of(d) == _overlap).Should().Be(nodes.Count - 1, "round {0}", round);
            (await store.JobCountAsync(name)).Should().Be(1, "round {0}", round);
        }
    }

    public static async Task UnderAllow_AnOccurrenceStartsBesideAProcessingJob_AndLeavesItAloneAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var before = await store.JobAsync(earlier);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Allow);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Should().BeEmpty();
        (await store.JobAsync(earlier)).Should().BeEquivalentTo(before, "Allow asks nothing of the earlier run");
        await store.MoveAsync(decision.Job!.Id, JobState.Processing);
        (await store.JobAsync(earlier)).State.Should().Be(JobState.Processing, "both may process at once");
    }

    public static async Task UnderCancelPrevious_AnOccurrenceStarts_AndRequestsTheCancellationOfAProcessingEarlierJobAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var transitions = (await store.HistoryAsync(earlier)).Count;

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((earlier, JobState.Processing, true, JobState.Processing, true));
        (await store.HistoryAsync(earlier)).Should().HaveCount(transitions, "a request is not a transition");
        (await store.Store.GetCancellationRequestsAsync(Worker, Ct)).Should().Equal(earlier);
    }

    public static async Task UnderCancelPrevious_AnEnqueuedOrFailedEarlierJob_IsCancelledAtOnceAsync(RecurringStore store, JobState state)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, state);
        await store.PassTimeAsync(TimeSpan.FromSeconds(3));

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State)
            .Should().Be((earlier, state, true, JobState.Cancelled));
        var cancelled = (await store.HistoryAsync(earlier))[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.At).Should().Be(
            (state, JobState.Cancelled, JobTransitionReason.Cancelled, Trigger, (await store.HistoryAsync(decision.Job!.Id))[0].At));
        (await store.JobAsync(earlier)).RetryAt.Should().BeNull();
        await store.PassTimeAsync(TimeSpan.FromHours(2));
        (await store.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), Worker, Ct)).Promoted.Should().BeEmpty("a cancelled job is never retried");
        (await store.Store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct))!.Job.Id
            .Should().Be(decision.Job.Id, "only the new occurrence's job can be claimed");
    }

    public static async Task UnderCancelPrevious_AFinishedEarlierJob_GetsNoCancellationAsync(RecurringStore store, JobState state)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, state);
        var before = (await store.HistoryAsync(earlier)).Count;

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Should().BeEmpty();
        ((await store.HistoryAsync(earlier)).Count, (await store.JobAsync(earlier)).CancellationRequested).Should().Be((before, false));
    }

    public static async Task UnderCancelPrevious_EveryEarlierUnfinishedJob_IsAskedToStopAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);

        // The first handler ignores its token, so it is still processing when the third occurrence comes.
        var second = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Cancellations.Select(c => (c.Job.Id, c.PreviousState, c.Changed)).Should().BeEquivalentTo(
            [(first, JobState.Processing, false), (second, JobState.Processing, true)], "the first's request was already recorded");
        (await store.Store.GetCancellationRequestsAsync(Worker, Ct)).Should().BeEquivalentTo([first, second]);
    }

    public static async Task AStartUnderSkip_SupersedesTheEarlierUnroutableJob_InTheSameWriteAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Unroutable);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        await ShouldBeSupersededAsync(store, decision, earlier, Trigger);
    }

    public static async Task AStartUnderAllowOrCancelPrevious_SupersedesAnEarlierUnroutableJob_WhateverElseIsInTheWayAsync(RecurringStore store, OverlapPolicy policy)
    {
        var processing = await store.StartedAsync(_name, policy, JobState.Processing);
        var unroutable = await store.StartedAsync(_name, policy, JobState.Unroutable);

        var decision = await store.CreateAsync(_name, policy);

        await ShouldBeSupersededAsync(store, decision, unroutable, Trigger);
        (await store.JobAsync(processing)).State.Should().Be(JobState.Processing, "a job that is not Unroutable is never superseded");
        (await store.HistoryAsync(processing)).Should().NotContain(t => t.Reason == JobTransitionReason.Superseded);
    }

    public static async Task AWaitingOccurrenceThatStarts_SupersedesTheEarlierUnroutableJob_InTheSameWriteAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);

        // Released at a shutdown, then left without a live worker for its handler.
        await store.MoveAsync(first, JobState.Unroutable);
        var started = (await store.StartWaitingAsync("node-b")).Should().ContainSingle().Subject;

        await ShouldBeSupersededAsync(store, started, first, "node-b");
    }

    public static async Task AnOccurrenceThatIsSkippedOrWaits_SupersedesNothing_AndTheLaterStartDoesAsync(RecurringStore store)
    {
        // Started side by side under Allow, then the policy was edited to Queue.
        var processing = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var unroutable = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Unroutable);

        var skipped = await store.CreateAsync(_name, OverlapPolicy.Skip);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (skipped.Occurrence.State, waiting.Occurrence.State).Should().Be((RecurringOccurrenceState.Skipped, RecurringOccurrenceState.Waiting));
        (skipped.Cancellations.Count, waiting.Cancellations.Count).Should().Be((0, 0));
        (await store.JobAsync(unroutable)).State.Should().Be(JobState.Unroutable, "nothing started, so nothing is superseded");

        await store.MoveAsync(processing, JobState.Succeeded);
        var started = (await store.StartWaitingAsync()).Should().ContainSingle().Subject;
        await ShouldBeSupersededAsync(store, started, unroutable, "node-b");
    }

    public static async Task OccurrenceCalls_RejectBadArguments_AndACancelledToken_ChangingNothingAsync(RecurringStore view)
    {
        // An occurrence of another name first, which skips the test on a store that keeps none.
        var other = await view.TriggerAsync(Occurrence("other-sync", OverlapPolicy.Skip));
        var store = view.Store;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var occurrence = Occurrence(_name, OverlapPolicy.Skip);

        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(null!, Trigger, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(0, Trigger, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetOccurrencesAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.GetOccurrencesAsync(_name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await view.OccurrencesAsync(_name)).Should().BeEmpty();
        (await view.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(other.Job!.Id);
    }

    private static (RecurringOccurrenceState State, RecurringOccurrenceSkipReason? Reason) Of(OccurrenceDecision decision) =>
        (decision.Occurrence.State, decision.Occurrence.SkipReason);

    /// <summary>
    /// The earlier job was Cancelled with reason Superseded by the write that started the decision's occurrence, which
    /// reports it; a worker that registers the handler afterwards brings it back no more, and claims only the new job.
    /// </summary>
    private static async Task ShouldBeSupersededAsync(RecurringStore store, OccurrenceDecision decision, JobId superseded, string node)
    {
        var cancellation = decision.Cancellations.Should().ContainSingle(c => c.Job.Id == superseded).Subject;
        (cancellation.PreviousState, cancellation.Changed, cancellation.Job.State).Should().Be((JobState.Unroutable, true, JobState.Cancelled));
        var last = (await store.HistoryAsync(superseded))[^1];
        (last.From, last.To, last.Reason, last.Node, last.At).Should().Be(
            (JobState.Unroutable, JobState.Cancelled, JobTransitionReason.Superseded, node, (await store.HistoryAsync(decision.Job!.Id))[0].At));

        var heartbeat = new NodeHeartbeat("late-worker", ["PlainJob"]);
        await store.Store.RecordHeartbeatAsync(heartbeat, Ct);
        (await store.Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().NotContain(superseded);
        (await store.JobAsync(superseded)).State.Should().Be(JobState.Cancelled);
        var claimed = await store.Store.ClaimJobAsync(new JobClaim("late-worker", [_name], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull().And.Subject.As<ClaimedJob>().Job.Id.Should().NotBe(superseded);
    }
}
