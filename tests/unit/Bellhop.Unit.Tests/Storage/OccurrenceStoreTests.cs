using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.TestSupport.OccurrenceStore;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store creating occurrences of recurring jobs and deciding each one, in one write, against the earlier
/// occurrences of the same name: what is in the way, what each overlap policy does then, how waiting occurrences start,
/// and how an earlier occurrence's Unroutable job is superseded by every start.
/// </summary>
public sealed class OccurrenceStoreTests
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<OverlapPolicy> Policies => new(Enum.GetValues<OverlapPolicy>());

    public static TheoryData<JobState, bool> EarlierJobStates => new()
    {
        { JobState.Enqueued, true },
        { JobState.Processing, true },
        { JobState.Failed, true },
        { JobState.Succeeded, false },
        { JobState.DeadLettered, false },
        { JobState.Cancelled, false },
        { JobState.Unroutable, false },
    };

    [Theory]
    [Trait("Req", "REQ-221")]
    [MemberData(nameof(Policies))]
    public async Task TheFirstOccurrence_StartsUnderEveryPolicy_EnqueuingItsJobInTheSameWrite(OverlapPolicy policy)
    {
        var store = new OccurrenceStore();
        store.Clock.Now = ConformanceTime.Start.AddMinutes(6);

        var decision = await store.CreateAsync(_name, policy, payload: "{\"To\":\"crm\",\"Count\":1}");

        var job = decision.Job.Should().NotBeNull().And.Subject.As<JobInfo>();
        (job.Name, job.Payload, job.Queue, job.State).Should().Be(("PlainJob", "{\"To\":\"crm\",\"Count\":1}", _name, JobState.Enqueued));
        decision.Occurrence.Should().Be(new RecurringOccurrence
        {
            Id = 1,
            RecurringJobName = _name,
            State = RecurringOccurrenceState.Started,
            ScheduledFor = store.Clock.Now,
            JobId = job.Id,
        });
        decision.Cancellations.Should().BeEmpty();
        store.Memory.Job(job.Id).Should().BeEquivalentTo(job, "the decision answers the job as stored");
        store.Memory.History(job.Id).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            ((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, Trigger, store.Clock.Now));
        (await store.OccurrencesAsync(_name)).Should().Equal(decision.Occurrence);
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task AnOccurrenceForAGivenInstant_KeepsThatInstantInUtc()
    {
        var store = new OccurrenceStore();
        var instant = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.FromHours(2));

        var decision = await store.Store.CreateOccurrenceAsync(
            new NewOccurrence(_name, new NewJob("PlainJob", "{}", _name), OverlapPolicy.Skip, scheduledFor: instant), Trigger, Ct);

        (decision.Occurrence.ScheduledFor, decision.Occurrence.ScheduledFor.Offset).Should().Be((instant, TimeSpan.Zero));
    }

    [Theory]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [MemberData(nameof(EarlierJobStates))]
    public async Task UnderSkip_AnEarlierJobThatIsUnfinished_SkipsTheOccurrence_AndAFinishedOneLetsItStart(JobState state, bool unfinished)
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, state);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        if (unfinished)
        {
            (decision.Occurrence.State, decision.Occurrence.SkipReason, decision.Occurrence.JobId, decision.Job).Should().Be(
                (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap, (JobId?)null, (JobInfo?)null),
                $"a {state} job is unfinished, so it is in the way");
        }
        else
        {
            decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"a {state} job is finished for overlap");
            decision.Job!.State.Should().Be(JobState.Enqueued);
        }

        var expected = state == JobState.Unroutable ? JobState.Cancelled : state;
        store.Memory.Job(earlier).State.Should().Be(expected, "only a start supersedes an Unroutable job, and nothing else changes the earlier one");
    }

    [Theory]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-221")]
    [MemberData(nameof(EarlierJobStates))]
    public async Task UnderQueue_AnEarlierJobThatIsUnfinished_MakesTheOccurrenceWait_AndAFinishedOneLetsItStart(JobState state, bool unfinished)
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Queue, state);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue);

        decision.Occurrence.State.Should().Be(unfinished ? RecurringOccurrenceState.Waiting : RecurringOccurrenceState.Started, $"the earlier job is {state}");
        (decision.Job is not null).Should().Be(!unfinished, "only a started occurrence has a job");
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    public async Task AJobMarkedCancelledWhileItsHandlerMayStillRun_CountsAsFinished()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        await store.Store.CancelJobAsync(earlier, "operator", Ct);
        store.Clock.Now += Lease + TimeSpan.FromSeconds(1);

        // The lease ended: the store cancels the requested job, though its handler may still be running somewhere.
        (await store.Store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Should().ContainSingle().Which.State.Should().Be(JobState.Cancelled);
        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-125")]
    public async Task AnUnroutableJobThatAHandlerBringsBack_IsUnfinishedAgain_FromThenOn()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Unroutable);
        await store.MoveAsync(earlier, JobState.Enqueued);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        (decision.Occurrence.State, decision.Occurrence.SkipReason).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap));
        store.Memory.Job(earlier).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    public async Task AnEarlierJobNoLongerStored_CountsAsFinished()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        store.Memory.RemoveForTest(earlier).Should().BeTrue();

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "a deleted job would otherwise hold the recurring job back for good");
    }

    [Fact]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    public async Task ASkippedOccurrence_IsRecordedWithNoJob_AndLeavesTheProcessingJobTheOnlyOne()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Processing);
        var before = store.Memory.Job(earlier);
        store.Clock.Now += TimeSpan.FromMinutes(6);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.Should().Be(new RecurringOccurrence
        {
            Id = 2,
            RecurringJobName = _name,
            State = RecurringOccurrenceState.Skipped,
            ScheduledFor = store.Clock.Now,
            SkipReason = RecurringOccurrenceSkipReason.Overlap,
        });
        decision.Job.Should().BeNull();
        decision.Cancellations.Should().BeEmpty();
        (await store.JobsAsync()).Should().ContainSingle("no job was enqueued").Which.Should().BeEquivalentTo(before, "the earlier job is left as it was");
        (await store.OccurrencesAsync(_name)).Select(o => o.State).Should().Equal(RecurringOccurrenceState.Started, RecurringOccurrenceState.Skipped);
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task OccurrencesOfTwoRecurringJobsOfOneJobType_AreEachDecidedOnlyAgainstTheirOwn()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync("tenant-1-export", OverlapPolicy.Skip, JobState.Processing, payload: "{\"To\":\"tenant-1\",\"Count\":1}");

        var other = await store.CreateAsync("tenant-2-export", OverlapPolicy.Skip, payload: "{\"To\":\"tenant-2\",\"Count\":2}");
        var same = await store.CreateAsync("tenant-1-export", OverlapPolicy.Skip);

        (other.Occurrence.State, other.Job!.Payload).Should().Be((RecurringOccurrenceState.Started, "{\"To\":\"tenant-2\",\"Count\":2}"));
        same.Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped);
        (await store.OccurrencesAsync("tenant-1-export")).Select(o => o.Id).Should().Equal([1L, 3L], "ids count every recurring job's occurrences, in creation order");
        (await store.OccurrencesAsync("tenant-2-export")).Select(o => o.Id).Should().Equal(2L);
        (await store.OccurrencesAsync("never-triggered")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-221")]
    public async Task UnderSkip_AWaitingEarlierOccurrence_IsInTheWay_ThoughNoEarlierJobIsUnfinished()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        (await store.CreateAsync(_name, OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        await store.MoveAsync(first, JobState.Succeeded);

        // The policy was edited from Queue to Skip while the occurrence waited.
        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        (decision.Occurrence.State, decision.Occurrence.SkipReason).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap), "a new occurrence never starts ahead of a waiting one");
    }

    [Fact]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-233")]
    public async Task UnderQueue2_TwoOccurrencesWaitWithNoJob_WhileTheEarlierJobProcesses()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);

        var second = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var third = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);

        foreach (var decision in new[] { second, third })
        {
            (decision.Occurrence.State, decision.Occurrence.JobId, decision.Occurrence.SkipReason, decision.Job)
                .Should().Be((RecurringOccurrenceState.Waiting, (JobId?)null, (RecurringOccurrenceSkipReason?)null, (JobInfo?)null));
            decision.Cancellations.Should().BeEmpty();
        }

        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(earlier, "a waiting occurrence has no job yet");
    }

    [Fact]
    [Trait("Req", "REQ-223")]
    public async Task UnderQueue2_AnOccurrenceWaitsBehindAWaitingOne_ThoughTheEarlierJobSucceeded()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        await store.MoveAsync(first, JobState.Succeeded);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "a waiting occurrence is in the way");
        (await store.OccurrencesAsync(_name)).Select(o => o.State).Should().Equal(
            RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting, RecurringOccurrenceState.Waiting);
    }

    [Fact]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "INV-205")]
    public async Task UnderPlainQueue_OneOccurrenceWaits_AndTheNextIsSkippedAsQueueFull_LeavingTheOthersAlone()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
        var processing = store.Memory.Job(earlier);

        var full = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (full.Occurrence.State, full.Occurrence.SkipReason, full.Job).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.QueueFull, (JobInfo?)null));
        full.Cancellations.Should().BeEmpty();
        (await store.OccurrencesAsync(_name)).Skip(1).Should().Equal(waiting.Occurrence, full.Occurrence);
        store.Memory.Job(earlier).Should().BeEquivalentTo(processing);
        (await store.JobsAsync()).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-235")]
    public async Task UnderQueue1_AnOccurrenceIsSkippedAsQueueFull_ThoughTheEarlierJobSucceeded_WhileItsSuccessorStillWaits()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);
        await store.MoveAsync(first, JobState.Succeeded);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (decision.Occurrence.State, decision.Occurrence.SkipReason).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.QueueFull));
    }

    [Fact]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-235")]
    public async Task Queue3AndPlainQueue_EachHoldTheirOwnMaximumOfWaitingOccurrences()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync("queue-3", OverlapPolicy.Queue, JobState.Processing, max: 3);
        await store.StartedAsync("plain-queue", OverlapPolicy.Queue, JobState.Processing);

        var three = new List<RecurringOccurrence>();
        var plain = new List<RecurringOccurrence>();
        for (var i = 0; i < 4; i++)
        {
            three.Add((await store.CreateAsync("queue-3", OverlapPolicy.Queue, max: 3)).Occurrence);
            plain.Add((await store.CreateAsync("plain-queue", OverlapPolicy.Queue)).Occurrence);
        }

        three.Select(o => (o.State, o.SkipReason)).Should().Equal(
            (RecurringOccurrenceState.Waiting, null),
            (RecurringOccurrenceState.Waiting, null),
            (RecurringOccurrenceState.Waiting, null),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
        plain.Select(o => (o.State, o.SkipReason)).Should().Equal(
            (RecurringOccurrenceState.Waiting, null),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task WaitingOccurrences_StartOneAtATime_InCreationOrder_EachWithTheJobItWasCreatedWith()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        var second = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"second\",\"Count\":2}");
        var third = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"third\",\"Count\":3}");
        (await store.StartWaitingAsync()).Should().BeEmpty("the first job still processes");

        await store.MoveAsync(first, JobState.Succeeded);
        store.Clock.Now += TimeSpan.FromSeconds(1);
        var started = (await store.StartWaitingAsync("node-b")).Should().ContainSingle().Subject;

        started.Occurrence.Should().Be(second.Occurrence with { State = RecurringOccurrenceState.Started, JobId = started.Job!.Id });
        (started.Job.Payload, started.Job.State, started.Job.Queue).Should().Be(("{\"To\":\"second\",\"Count\":2}", JobState.Enqueued, _name));
        store.Memory.History(started.Job.Id).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            ((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, "node-b", store.Clock.Now));
        started.Cancellations.Should().BeEmpty();
        (await store.OccurrencesAsync(_name))[2].Should().Be(third.Occurrence, "the third waits behind the second's job");
        (await store.StartWaitingAsync()).Should().BeEmpty("the second's job is unfinished");

        await store.MoveAsync(started.Job.Id, JobState.Succeeded);
        var last = (await store.StartWaitingAsync()).Should().ContainSingle().Subject;

        (last.Occurrence.Id, last.Job!.Payload).Should().Be((third.Occurrence.Id, "{\"To\":\"third\",\"Count\":3}"));
        (await store.StartWaitingAsync()).Should().BeEmpty("no occurrence waits any more");
    }

    [Theory]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-239")]
    [InlineData(JobState.Succeeded, true)]
    [InlineData(JobState.DeadLettered, true)]
    [InlineData(JobState.Cancelled, true)]
    [InlineData(JobState.Unroutable, true)]
    [InlineData(JobState.Failed, false)]
    public async Task AWaitingOccurrence_StartsOnceTheEarlierJobFinishesAnyWay_ButNotWhileItWaitsForItsRetry(JobState end, bool starts)
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        await store.MoveAsync(first, end);
        var started = await store.StartWaitingAsync();

        started.Select(d => d.Occurrence.Id).Should().Equal(starts ? [waiting.Occurrence.Id] : [], $"the earlier job is {end}");
        (await store.OccurrencesAsync(_name))[1].State.Should().Be(starts ? RecurringOccurrenceState.Started : RecurringOccurrenceState.Waiting);
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task StartingWaitingOccurrences_StartsEachRecurringJobsEarliest_AndNoMoreThanAsked()
    {
        var store = new OccurrenceStore();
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

    [Fact]
    [Trait("Req", "REQ-225")]
    public async Task UnderAllow_AnOccurrenceStartsBesideAProcessingJob_AndLeavesItAlone()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var before = store.Memory.Job(earlier);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Allow);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Should().BeEmpty();
        store.Memory.Job(earlier).Should().BeEquivalentTo(before, "Allow asks nothing of the earlier run");
        await store.MoveAsync(decision.Job!.Id, JobState.Processing);
        (store.Memory.Job(earlier).State, store.Memory.Job(decision.Job.Id).State).Should().Be((JobState.Processing, JobState.Processing), "both may process at once");
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-135")]
    public async Task UnderCancelPrevious_AnOccurrenceStarts_AndRequestsTheCancellationOfAProcessingEarlierJob()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var transitions = store.Memory.History(earlier).Count;

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((earlier, JobState.Processing, true, JobState.Processing, true));
        store.Memory.History(earlier).Should().HaveCount(transitions, "a request is not a transition");
        (await store.Store.GetCancellationRequestsAsync(Worker, Ct)).Should().Equal(earlier);
    }

    [Theory]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-134")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.Failed)]
    public async Task UnderCancelPrevious_AnEnqueuedOrFailedEarlierJob_IsCancelledAtOnce_WithReasonCancelled(JobState state)
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, state);
        store.Clock.Now += TimeSpan.FromSeconds(3);

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State)
            .Should().Be((earlier, state, true, JobState.Cancelled));
        var cancelled = store.Memory.History(earlier)[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.At)
            .Should().Be((state, JobState.Cancelled, JobTransitionReason.Cancelled, Trigger, store.Clock.Now));
        store.Memory.Job(earlier).RetryAt.Should().BeNull();
        store.Clock.Now += TimeSpan.FromHours(2);
        (await store.Store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), Worker, Ct)).Promoted.Should().BeEmpty("a cancelled job is never retried");
        (await store.Store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct))!.Job.Id
            .Should().Be(decision.Job!.Id, "only the new occurrence's job can be claimed");
    }

    [Theory]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-221")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public async Task UnderCancelPrevious_AFinishedEarlierJob_GetsNoCancellation(JobState state)
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, state);
        var before = store.Memory.History(earlier).Count;

        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Should().BeEmpty();
        (store.Memory.History(earlier).Count, store.Memory.Job(earlier).CancellationRequested).Should().Be((before, false));
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    public async Task UnderCancelPrevious_EveryEarlierUnfinishedJob_IsAskedToStop()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);

        // The first handler ignores its token, so it is still processing when the third occurrence comes.
        var second = await store.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var decision = await store.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Cancellations.Select(c => (c.Job.Id, c.PreviousState, c.Changed)).Should().BeEquivalentTo(
            [(first, JobState.Processing, false), (second, JobState.Processing, true)], "the first's request was already recorded");
        (await store.Store.GetCancellationRequestsAsync(Worker, Ct)).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "SCN-215")]
    [Trait("Req", "REQ-221")]
    public async Task AStartUnderSkip_SupersedesTheEarlierUnroutableJob_InTheSameWrite()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Unroutable);

        var decision = await store.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        await ShouldBeSupersededAsync(store, decision, earlier, Trigger);
    }

    [Theory]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-225")]
    [InlineData(OverlapPolicy.Allow)]
    [InlineData(OverlapPolicy.CancelPrevious)]
    public async Task AStartUnderAllowOrCancelPrevious_SupersedesAnEarlierUnroutableJob_WhateverElseIsInTheWay(OverlapPolicy policy)
    {
        var store = new OccurrenceStore();
        var processing = await store.StartedAsync(_name, policy, JobState.Processing);
        var unroutable = await store.StartedAsync(_name, policy, JobState.Unroutable);
        var processingState = store.Memory.Job(processing).State;

        var decision = await store.CreateAsync(_name, policy);

        await ShouldBeSupersededAsync(store, decision, unroutable, Trigger);
        store.Memory.Job(processing).State.Should().Be(processingState, "a job that is not Unroutable is never superseded");
        store.Memory.History(processing).Should().NotContain(t => t.Reason == JobTransitionReason.Superseded);
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-224")]
    public async Task AWaitingOccurrenceThatStarts_SupersedesTheEarlierUnroutableJob_InTheSameWrite()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);

        // Released at a shutdown, then left without a live worker for its handler.
        await store.MoveAsync(first, JobState.Unroutable);
        var started = (await store.StartWaitingAsync("node-b")).Should().ContainSingle().Subject;

        await ShouldBeSupersededAsync(store, started, first, "node-b");
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    public async Task AnOccurrenceThatIsSkippedOrWaits_SupersedesNothing_AndTheLaterStartDoes()
    {
        var store = new OccurrenceStore();

        // Started side by side under Allow, then the policy was edited to Queue.
        var processing = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var unroutable = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Unroutable);

        var skipped = await store.CreateAsync(_name, OverlapPolicy.Skip);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (skipped.Occurrence.State, waiting.Occurrence.State).Should().Be((RecurringOccurrenceState.Skipped, RecurringOccurrenceState.Waiting));
        (skipped.Cancellations.Count, waiting.Cancellations.Count).Should().Be((0, 0));
        store.Memory.Job(unroutable).State.Should().Be(JobState.Unroutable, "nothing started, so nothing is superseded");

        await store.MoveAsync(processing, JobState.Succeeded);
        var started = (await store.StartWaitingAsync()).Should().ContainSingle().Subject;
        await ShouldBeSupersededAsync(store, started, unroutable, "node-b");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-221")]
    public async Task OccurrenceCalls_RejectBadArguments_AndACancelledToken_ChangingNothing()
    {
        var store = new OccurrenceStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var occurrence = Occurrence(_name, OverlapPolicy.Skip);

        await FluentActions.Awaiting(() => store.Store.CreateOccurrenceAsync(null!, Trigger, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.CreateOccurrenceAsync(occurrence, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.CreateOccurrenceAsync(occurrence, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.Store.CreateOccurrenceAsync(occurrence, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.Store.StartWaitingOccurrencesAsync(0, Trigger, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.Store.StartWaitingOccurrencesAsync(1, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.StartWaitingOccurrencesAsync(1, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.Store.StartWaitingOccurrencesAsync(1, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.Store.GetOccurrencesAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.GetOccurrencesAsync(_name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.OccurrencesAsync(_name)).Should().BeEmpty();
        (await store.JobsAsync()).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-233")]
    [InlineData("null name", typeof(ArgumentNullException))]
    [InlineData("null job", typeof(ArgumentNullException))]
    [InlineData("blank name", typeof(ArgumentException))]
    [InlineData("job with a time", typeof(ArgumentException))]
    [InlineData("job with a delay", typeof(ArgumentException))]
    [InlineData("job with a unique key", typeof(ArgumentException))]
    [InlineData("undefined policy", typeof(ArgumentOutOfRangeException))]
    [InlineData("maximum of 0", typeof(ArgumentOutOfRangeException))]
    public void ANewOccurrence_ThatNoStoreCouldDecide_IsRefused(string what, Type exception)
    {
        var job = new NewJob("PlainJob", "{}", "default");
        Func<NewOccurrence> create = what switch
        {
            "null name" => () => new NewOccurrence(null!, job, OverlapPolicy.Skip),
            "null job" => () => new NewOccurrence(_name, null!, OverlapPolicy.Skip),
            "blank name" => () => new NewOccurrence(" ", job, OverlapPolicy.Skip),
            "job with a time" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", scheduledAt: ConformanceTime.Start), OverlapPolicy.Skip),
            "job with a delay" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromMinutes(1)), OverlapPolicy.Skip),
            "job with a unique key" => () => new NewOccurrence(_name, new NewJob("PlainJob", "{}", "default", uniqueKey: "k"), OverlapPolicy.Skip),
            "undefined policy" => () => new NewOccurrence(_name, job, (OverlapPolicy)9),
            _ => () => new NewOccurrence(_name, job, OverlapPolicy.Queue, 0),
        };

        FluentActions.Invoking(create).Should().Throw<ArgumentException>(what).Which.Should().BeOfType(exception);
    }

    /// <summary>
    /// The earlier job was Cancelled with reason Superseded by the write that started the decision's occurrence, which
    /// reports it; a worker that registers the handler afterwards brings it back no more, and claims only the new job.
    /// </summary>
    private static async Task ShouldBeSupersededAsync(OccurrenceStore store, OccurrenceDecision decision, JobId superseded, string node)
    {
        var cancellation = decision.Cancellations.Should().ContainSingle(c => c.Job.Id == superseded).Subject;
        (cancellation.PreviousState, cancellation.Changed, cancellation.Job.State).Should().Be((JobState.Unroutable, true, JobState.Cancelled));
        var last = store.Memory.History(superseded)[^1];
        (last.From, last.To, last.Reason, last.Node, last.At).Should().Be(
            (JobState.Unroutable, JobState.Cancelled, JobTransitionReason.Superseded, node, store.Memory.History(decision.Job!.Id)[0].At));

        var heartbeat = new NodeHeartbeat("late-worker", ["PlainJob"]);
        await store.Store.RecordHeartbeatAsync(heartbeat, Ct);
        (await store.Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().NotContain(superseded);
        store.Memory.Job(superseded).State.Should().Be(JobState.Cancelled);
        var claimed = await store.Store.ClaimJobAsync(new JobClaim("late-worker", [_name], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull().And.Subject.As<ClaimedJob>().Job.Id.Should().NotBe(superseded);
    }
}
