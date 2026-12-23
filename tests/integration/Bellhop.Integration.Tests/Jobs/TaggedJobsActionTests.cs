using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// The tags page's bulk requeue, cancel and delete by tag (<see cref="JobClient"/>'s internal tagged methods): each takes
/// the jobs that have the tag when it starts, at most 1000, gives each its own store step, changes those whose state
/// allows it and skips and counts the rest, and leaves each job whole or untouched when it is cut off. Hosts over the
/// in-memory store, with fake clocks.
/// </summary>
public sealed class TaggedJobsActionTests
{
    private const string _tag = "campaign:spring";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Actions => new("requeue", "cancel", "delete");

    /// <summary>Each action, and a change another caller makes to a job before the action's step, after which the action may not change it.</summary>
    public static TheoryData<string, string> ChangesMeanwhile => new()
    {
        { "requeue", "requeued" },
        { "requeue", "deleted" },
        { "cancel", "cancelled" },
        { "cancel", "succeeded" },
        { "cancel", "deleted" },
        { "delete", "claimed" },
        { "delete", "deleted" },
    };

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    public async Task RequeueTagged_RequeuesTheFinishedJobsAtAttemptZeroWithTheRequestCleared_AndSkipsEveryOtherState()
    {
        await using var test = await TagTest.StartAsync();
        var jobs = await test.OneInEveryStateAsync();
        var untagged = await test.CreateAsync(JobState.DeadLettered, tag: null);
        var before = test.Snapshot();

        var result = await test.Client.RequeueTaggedAsync(_tag, null, Ct);

        result.Should().Be(new TaggedJobsBatch(3, 6, 0, null));
        result.More.Should().BeFalse();
        foreach (var (state, id) in jobs)
        {
            if (state is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled)
            {
                var job = test.Store.Job(id);
                (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false), "a {0} job is requeued", state);
                var requeued = test.Store.History(id)[^1];
                (requeued.From, requeued.Reason, requeued.Node).Should().Be(((JobState?)state, JobTransitionReason.Requeued, test.Node.Id));
            }
            else
            {
                test.Snapshot(id).Should().BeEquivalentTo(before[id], "a {0} job is skipped, unchanged", state);
            }
        }

        test.Snapshot(untagged).Should().BeEquivalentTo(before[untagged], "a job without the tag is not taken");
        test.Node.Logged("JobRequeued").Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(
            [jobs[JobState.Succeeded], jobs[JobState.DeadLettered], jobs[JobState.Cancelled]], "each requeue is logged");
        test.ShouldLogActed("requeue", count: 9, changed: 3, skipped: 6, keyHeld: 0, next: null);
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    public async Task CancelTagged_CancelsEveryJobNotStarted_RecordsAProcessingJobsRequest_AndSkipsTheFinishedAndTheAlreadyRequested()
    {
        await using var test = await TagTest.StartAsync();
        var jobs = await test.OneInEveryStateAsync();
        var requested = await test.CreateAsync(JobState.Processing);
        (await test.Store.CancelJobAsync(requested, "operator", Ct))!.Changed.Should().BeTrue();
        var before = test.Snapshot();

        var result = await test.Client.CancelTaggedAsync(_tag, null, Ct);

        result.Should().Be(new TaggedJobsBatch(6, 4, 0, null), "a processing job whose request was recorded already is not changed again");
        JobState[] notStarted = [JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable];
        foreach (var state in notStarted)
        {
            test.Store.Job(jobs[state]).State.Should().Be(JobState.Cancelled, "a {0} job is cancelled", state);
            var cancelled = test.Store.History(jobs[state])[^1];
            (cancelled.From, cancelled.Reason, cancelled.Node).Should().Be(((JobState?)state, JobTransitionReason.Cancelled, test.Node.Id));
        }

        var processing = test.Store.Job(jobs[JobState.Processing]);
        (processing.State, processing.CancellationRequested).Should().Be((JobState.Processing, true), "a processing job has its request recorded");
        foreach (var finished in new[] { JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled })
        {
            test.Snapshot(jobs[finished]).Should().BeEquivalentTo(before[jobs[finished]], "a {0} job is skipped", finished);
        }

        test.Snapshot(requested).Should().BeEquivalentTo(before[requested]);
        test.Node.Logged("JobCancelled").Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(notStarted.Select(s => jobs[s]));
        test.Node.Logged("JobCancellationRequested").Should().ContainSingle().Which.Value("JobId").Should().Be(jobs[JobState.Processing]);
        test.Events.All.Where(e => e.Event == "OnCancelled").Select(e => e.Job.JobId).Should().BeEquivalentTo(
            notStarted.Select(s => jobs[s]), "each cancelled job raises OnCancelled once");
        test.ShouldLogActed("cancel", count: 10, changed: 6, skipped: 4, keyHeld: 0, next: null);
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-135")]
    public async Task CancelTagged_OfAJobRunningOnAWorker_RecordsTheRequest_AndTheWorkerSignalsItsHandler()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var worker = ShutdownTesting.CreateWorker(store, log, storeClock);
        await using var client = await JobNode.StartAsync(store.Inner, clock: JobNode.Start);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        (await store.Inner.AddAsync(id, IJobIndex.TagIndex, _tag, Ct)).Should().BeTrue();
        try
        {
            await worker.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the worker started the handler");

            var result = await ((JobClient)client.Client).CancelTaggedAsync(_tag, null, Ct);

            result.Should().Be(new TaggedJobsBatch(1, 0, 0, null), "recording a running job's request changes it");
            store.Inner.Job(id).CancellationRequested.Should().BeTrue();
            worker.Clock.Advance(worker.PollInterval);
            await Eventually.Async(() => log.Run(1).Token.IsCancellationRequested, "the worker signalled the handler's token");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    public async Task DeleteTagged_RemovesEveryJobButTheProcessing_WithItsHistoryLogAndEntries_AndLogsEachRemoval()
    {
        await using var test = await TagTest.StartAsync();
        var jobs = await test.OneInEveryStateAsync();
        var before = test.Snapshot();
        foreach (var finished in new[] { JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled })
        {
            (await CapturedLog.MessagesAsync(test.Store, jobs[finished])).Should().Equal(["a captured line"], "the jobs that ran captured a line");
        }

        var result = await test.Client.DeleteTaggedAsync(_tag, null, Ct);

        result.Should().Be(new TaggedJobsBatch(8, 1, 0, null));
        foreach (var (state, id) in jobs.Where(j => j.Key != JobState.Processing))
        {
            (await test.Store.GetJobAsync(id, Ct)).Should().BeNull("a {0} job is removed, with its parameters", state);
            (await test.Store.GetJobHistoryAsync(id, Ct)).Should().BeNull("its history goes with it");
            (await test.Store.GetJobLogAsync(id, Ct)).Should().BeNull("its captured log goes with it");
        }

        test.Snapshot(jobs[JobState.Processing]).Should().BeEquivalentTo(before[jobs[JobState.Processing]], "a processing job is skipped, unchanged");
        (await test.Store.QueryAsync(IJobIndex.TagIndex, _tag, new JobIndexPage(100), Ct)).Should().Equal([jobs[JobState.Processing]]);
        var deleted = test.Node.Logged("JobDeleted");
        deleted.Select(e => (e.Value("JobId"), e.Value("State"))).Should().BeEquivalentTo(
            jobs.Where(j => j.Key != JobState.Processing).Select(j => ((object?)j.Value, (object?)j.Key)), "each removal is logged with the state it removed");
        deleted.Should().AllSatisfy(e => (e.EventId.Id, e.Value("Node")).Should().Be((2016, (object?)test.Node.Id)));
        test.ShouldLogActed("delete", count: 9, changed: 8, skipped: 1, keyHeld: 0, next: null);
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(Actions))]
    public async Task TaggedAction_TakesOnlyTheJobsTaggedWhenItStarts_AndNeitherTouchesNorCountsAJobTaggedMeanwhile(string action)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(ChangeableState(action), 3);
        var later = new Dictionary<JobId, (JobInfo Job, int Transitions)>();
        test.Steps.BeforeStep = async id =>
        {
            if (id == ids[0])
            {
                var created = await test.CreateAsync(ChangeableState(action));
                later[created] = test.Snapshot(created);
                var (handled, token) = await test.ClaimedAsync(tag: null);
                (await test.Store.AddJobTagAsync(handled, token, _tag, Ct)).Should().BeTrue("a running handler tags its job");
                later[handled] = test.Snapshot(handled);
            }
        };

        var result = await test.ActAsync(action, null);

        result.Should().Be(new TaggedJobsBatch(3, 0, 0, null), "only the jobs tagged when the action started are taken and counted");
        later.Should().HaveCount(2);
        foreach (var (id, before) in later)
        {
            test.Snapshot(id).Should().BeEquivalentTo(before, "a job tagged after the action started is not touched");
        }

        (await test.Store.CountAsync(IJobIndex.TagIndex, _tag, Ct)).Should().Be(action == "delete" ? 2 : 5);
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(ChangesMeanwhile))]
    public async Task TaggedAction_SkipsAndCountsAJobWhoseStateChangedBeforeItsStep_SoTheActionNoLongerApplies(string action, string change)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(ChangeableState(action), 3);
        test.Steps.BeforeStep = async id =>
        {
            if (id == ids[1])
            {
                await test.ChangeAsync(id, change);
            }
        };

        var result = await test.ActAsync(action, null);

        result.Should().Be(new TaggedJobsBatch(2, 1, 0, null), "the job changed meanwhile is skipped and counted");
        var changed = await test.Store.GetJobAsync(ids[1], Ct);
        switch (change)
        {
            case "deleted":
                changed.Should().BeNull("a job deleted meanwhile is not recreated");
                break;
            case "requeued":
                test.Store.History(ids[1]).Where(t => t.Reason == JobTransitionReason.Requeued).Should().ContainSingle()
                    .Which.Node.Should().Be("operator", "the action did not requeue it again");
                break;
            case "cancelled":
                test.Store.History(ids[1]).Where(t => t.To == JobState.Cancelled).Should().ContainSingle().Which.Node.Should().Be("operator");
                break;
            case "succeeded":
                changed!.State.Should().Be(JobState.Succeeded, "a finished job is not cancelled");
                break;
            default:
                changed!.State.Should().Be(JobState.Processing, "a processing job is not deleted");
                break;
        }
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "INV-129")]
    public async Task RequeueTagged_LeavesAJobWhoseUniqueKeyAnotherActiveJobHolds_AndCountsItAsSkippedForTheHeldKey()
    {
        await using var test = await TagTest.StartAsync();
        var held = await test.CreateAsync(JobState.DeadLettered, key: "order-42");
        await test.CreateAsync(JobState.Enqueued, key: "order-42", tag: null);
        var plain = await test.CreateAsync(JobState.DeadLettered);
        var pair = new[] { await test.CreateAsync(JobState.DeadLettered, key: "order-43"), await test.CreateAsync(JobState.DeadLettered, key: "order-43") };
        var before = test.Snapshot();

        var result = await test.Client.RequeueTaggedAsync(_tag, null, Ct);

        result.Should().Be(new TaggedJobsBatch(2, 2, 2, null), "of two dead letters with one free key the first requeued takes it, and the other finds it held");
        test.Snapshot(held).Should().BeEquivalentTo(before[held], "its key is held, so it stays dead-lettered, unchanged");
        test.Store.Job(plain).State.Should().Be(JobState.Enqueued);
        pair.Select(id => test.Store.Job(id).State).Should().BeEquivalentTo([JobState.Enqueued, JobState.DeadLettered]);
        test.ShouldLogActed("requeue", count: 4, changed: 2, skipped: 2, keyHeld: 2, next: null);
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [InlineData("cancel", 999)]
    [InlineData("cancel", 1000)]
    [InlineData("cancel", 1001)]
    [InlineData("delete", 1001)]
    public async Task TaggedAction_TakesAtMostAThousandJobs_NamesTheLast_AndAnActionAfterItTakesTheRest(string action, int count)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(JobState.Enqueued, count);
        var snapshot = await test.Store.QueryAsync(IJobIndex.TagIndex, _tag, new JobIndexPage(JobIndexPage.MaxSize), Ct);

        var first = await test.ActAsync(action, null);

        var taken = Math.Min(count, JobIndexPage.MaxSize);
        var next = count >= JobIndexPage.MaxSize ? snapshot[^1] : null;
        first.Should().Be(new TaggedJobsBatch(taken, 0, 0, next), "one action takes at most 1000 jobs, and names the last when it took that many");
        first.More.Should().Be(next is not null);
        test.ShouldLogActed(action, count: taken, changed: taken, skipped: 0, keyHeld: 0, next: next);
        (await test.ChangedAsync(action, ids)).Count(changed => changed).Should().Be(taken);

        if (next is not null)
        {
            var rest = await test.ActAsync(action, next);

            rest.Should().Be(new TaggedJobsBatch(count - JobIndexPage.MaxSize, 0, 0, null), "the action after the last job takes the rest");
        }

        (await test.ChangedAsync(action, ids)).Should().AllSatisfy(changed => changed.Should().BeTrue());
        if (action == "cancel")
        {
            ids.Should().AllSatisfy(id => test.Store.History(id).Count(t => t.To == JobState.Cancelled).Should().Be(1, "each job is cancelled once"));
        }
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(Actions))]
    public async Task TaggedAction_StoreFailurePartWay_KeepsTheJobsChanged_LeavesTheRest_LogsTheCountsAndTheJob_AndThrows(string action)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(ChangeableState(action), 5);
        var failure = new IOException("connection reset");
        test.Steps.BeforeStep = id => id == ids[2] ? Task.FromException(failure) : Task.CompletedTask;

        (await FluentActions.Awaiting(() => test.ActAsync(action, null)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        (await test.ChangedAsync(action, ids)).Should().Equal(true, true, false, false, false);
        var logged = test.Node.Logged("TaggedJobsActionFailed").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("Action"), logged.Value("Tag"), logged.Value("Node"), logged.Exception)
            .Should().Be((2487, LogLevel.Error, (object?)action, (object?)ConfigurationText.Quote(_tag), (object?)test.Node.Id, (Exception?)failure));
        (logged.Value("Changed"), logged.Value("Skipped"), logged.Value("SkippedKeyHeld"), logged.Value("JobId"))
            .Should().Be(((object?)2, (object?)0, (object?)0, (object?)ids[2].Value), "the failure names the counts so far and the job it came at");
        test.Node.Logged("TaggedJobsActed").Should().BeEmpty();

        test.Steps.BeforeStep = null;
        var again = await test.ActAsync(action, null);

        again.Should().Be(new TaggedJobsBatch(3, action == "delete" ? 0 : 2, 0, null), "running it again changes the rest and skips the jobs already changed");
        (await test.ChangedAsync(action, ids)).Should().AllSatisfy(changed => changed.Should().BeTrue());
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(Actions))]
    public async Task TaggedAction_StoreFailureReadingTheTaggedJobs_ChangesNothing_AndIsLoggedAndThrown(string action)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(ChangeableState(action), 2);
        var failure = new IOException("connection reset");
        test.Node.Store.IndexQueryFailure = failure;

        (await FluentActions.Awaiting(() => test.ActAsync(action, null)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        (await test.ChangedAsync(action, ids)).Should().AllSatisfy(changed => changed.Should().BeFalse());
        var logged = test.Node.Logged("TaggedJobsActionFailed").Should().ContainSingle().Subject;
        (logged.Value("Changed"), logged.Value("JobId")).Should().Be(((object?)0, (object?)"none"), "no job was being acted on");
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(Actions))]
    public async Task TaggedAction_CancelledByItsCallerPartWay_KeepsTheJobsChanged_LogsWhereItStopped_AndThrows(string action)
    {
        await using var test = await TagTest.StartAsync();
        var ids = await test.ManyAsync(ChangeableState(action), 4);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        test.Steps.BeforeStep = async id =>
        {
            if (id == ids[1])
            {
                await caller.CancelAsync();
            }
        };

        await FluentActions.Awaiting(() => test.ActAsync(action, null, caller.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await test.ChangedAsync(action, ids)).Should().Equal(true, false, false, false);
        var logged = test.Node.Logged("TaggedJobsActionStopped").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("Action"), logged.Value("Changed"), logged.Value("Skipped"), logged.Value("JobId"))
            .Should().Be((2488, LogLevel.Warning, (object?)action, (object?)1, (object?)0, (object?)ids[1].Value));
        test.Node.Logged("TaggedJobsActionFailed").Should().BeEmpty("the caller's own cancellation is not the store's failure");
        test.Node.Logged("TaggedJobsActed").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [InlineData("")]
    [InlineData("a\0b")]
    [InlineData("long")]
    public async Task TaggedAction_RefusesATagNoIndexCanHold_BeforeReadingAnything(string tag)
    {
        await using var test = await TagTest.StartAsync();
        var id = await test.CreateAsync(JobState.DeadLettered);
        tag = tag == "long" ? new string('t', IJobIndex.MaxValueLength + 1) : tag;

        foreach (var action in new[] { "requeue", "cancel", "delete" })
        {
            (await FluentActions.Awaiting(() => test.ActAsync(action, null, tag: tag)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("tag");
            (await FluentActions.Awaiting(() => test.ActAsync(action, null, tag: null!)).Should().ThrowAsync<ArgumentNullException>())
                .Which.ParamName.Should().Be("tag");
        }

        test.Store.Job(id).State.Should().Be(JobState.DeadLettered);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2486 && e.EventId.Id <= 2488, "nothing was read or done");
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    public async Task TaggedAction_CancelledBeforeItStarts_ChangesNothing_AndOnAStoppedNodeIsRefused()
    {
        await using var test = await TagTest.StartAsync();
        var id = await test.CreateAsync(JobState.DeadLettered);
        await using var stopped = JobNode.Create(test.Store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => test.ActAsync("requeue", null, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => ((JobClient)stopped.Client).RequeueTaggedAsync(_tag, null, Ct)).Should().ThrowAsync<InvalidOperationException>();

        test.Store.Job(id).State.Should().Be(JobState.DeadLettered);
        test.Node.Logged("TaggedJobsActionStopped").Should().ContainSingle().Which.Value("JobId").Should().Be("none", "it stopped while reading the tagged jobs");
        test.Node.Logged("TaggedJobsActionFailed").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-326")]
    [MemberData(nameof(Actions))]
    public async Task TaggedAction_RacingWorkersAndTaggers_ChangesEachJobOfItsSnapshotAtMostOnce_CountsEachOnce_AndTouchesNoLaterJob(string action)
    {
        for (var round = 0; round < 15; round++)
        {
            await using var test = await TagTest.StartAsync();
            var ids = new List<JobId>();
            for (var i = 0; i < 30; i++)
            {
                ids.Add(await test.CreateAsync(i % 3 == 0 ? JobState.DeadLettered : JobState.Enqueued));
            }

            using var start = new Barrier(2);
            var created = new ConcurrentBag<JobId>();
            var racer = Task.Run(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    for (var i = 0; i < ids.Count; i++)
                    {
                        var claim = (await test.Store.ClaimJobByIdAsync(ids[i], "worker", _lease, Ct)).Claimed;
                        if (claim is not null && i % 2 == 0)
                        {
                            await test.Store.EndRunAsync(ids[i], claim.LeaseToken, "worker", RunOutcome.Succeeded(), Ct);
                        }
                        else if (claim is not null)
                        {
                            await test.Store.EndRunAsync(ids[i], claim.LeaseToken, "worker", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                        }

                        // Filed under the tag only once it is in its state: the action may take it into its snapshot as
                        // soon as it is tagged, and change it under the helper that is still moving it there.
                        var made = await test.CreateAsync(ChangeableState(action), tag: null);
                        await test.Store.AddAsync(made, IJobIndex.TagIndex, _tag, Ct);
                        created.Add(made);
                        var (handled, token) = await test.ClaimedAsync(tag: null);
                        await test.Store.AddJobTagAsync(handled, token, _tag, Ct);
                        created.Add(handled);
                    }
                },
                Ct);
            var acting = Task.Run(() => { start.SignalAndWait(Ct); return test.ActAsync(action, null); }, Ct);
            var result = await acting;
            await racer;

            var snapshot = test.Steps.Snapshots.Should().ContainSingle($"round {round}").Subject;
            (result.Changed + result.Skipped).Should().Be(snapshot.Count, $"round {round}: every job of the snapshot is counted once");
            var changes = test.Changes(action);
            changes.Should().OnlyHaveUniqueItems($"round {round}: no job is changed twice").And.HaveCount(result.Changed, $"round {round}");
            changes.Should().BeSubsetOf(snapshot, $"round {round}: only jobs tagged when the action started are changed");
            foreach (var later in created.Where(id => !snapshot.Contains(id)))
            {
                var job = await test.Store.GetJobAsync(later, Ct);
                job.Should().NotBeNull($"round {round}: a job tagged later is not deleted");
                test.Store.History(later).Should().NotContain(t => t.Node == test.Node.Id, $"round {round}: a job tagged later is not touched");
            }

            if (action == "requeue")
            {
                changes.Should().AllSatisfy(id => test.Store.History(id).Where(t => t.Reason == JobTransitionReason.Requeued)
                    .Should().ContainSingle($"round {round}: a job is requeued once").Which.Node.Should().Be(test.Node.Id));
            }
        }
    }

    /// <summary>A state in which the action changes a job.</summary>
    private static JobState ChangeableState(string action) => action == "requeue" ? JobState.DeadLettered : JobState.Enqueued;

    /// <summary>
    /// A client node over an in-memory store whose clock only the test moves, behind a store that can run a hook before
    /// each job's step of a bulk action and records the jobs each action read.
    /// </summary>
    private sealed class TagTest : IAsyncDisposable
    {
        private readonly ConcurrentQueue<JobId> _created = new();

        private TagTest(ManualClock clock, InMemoryJobStore store, StepStore steps, JobNode node, EventLog events)
        {
            Clock = clock;
            Store = store;
            Steps = steps;
            Node = node;
            Events = events;
        }

        public ManualClock Clock { get; }

        public InMemoryJobStore Store { get; }

        public StepStore Steps { get; }

        public JobNode Node { get; }

        public EventLog Events { get; }

        public JobClient Client => (JobClient)Node.Client;

        public static async Task<TagTest> StartAsync()
        {
            var clock = new ManualClock(JobNode.Start);
            var store = new InMemoryJobStore(clock);
            var steps = new StepStore(store);
            var events = new EventLog();
            var node = await JobNode.StartAsync(steps, configure: b => b.AddObserver<RecordingObserver>(events));
            return new TagTest(clock, store, steps, node, events);
        }

        public Task<TaggedJobsBatch> ActAsync(string action, JobId? after, CancellationToken? ct = null, string tag = _tag) => action switch
        {
            "requeue" => Client.RequeueTaggedAsync(tag, after, ct ?? Ct),
            "cancel" => Client.CancelTaggedAsync(tag, after, ct ?? Ct),
            "delete" => Client.DeleteTaggedAsync(tag, after, ct ?? Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "No such action."),
        };

        /// <summary>Whether the action changed each job, as it would leave it.</summary>
        public async Task<IReadOnlyList<bool>> ChangedAsync(string action, IEnumerable<JobId> ids)
        {
            var changed = new List<bool>();
            foreach (var id in ids)
            {
                var job = await Store.GetJobAsync(id, Ct);
                changed.Add(action switch
                {
                    "requeue" => job?.State == JobState.Enqueued,
                    "cancel" => job?.State == JobState.Cancelled,
                    _ => job is null,
                });
            }

            return changed;
        }

        /// <summary>The job as stored, with how many transitions it has recorded.</summary>
        public (JobInfo Job, int Transitions) Snapshot(JobId id) => (Store.Job(id), Store.History(id).Count);

        /// <summary>Every job the test created, as stored.</summary>
        public IReadOnlyDictionary<JobId, (JobInfo Job, int Transitions)> Snapshot() => _created.ToDictionary(id => id, Snapshot);

        /// <summary>Creates an untagged job unless a tag is given, and claims it, so a run holds it under the returned token.</summary>
        public async Task<(JobId Id, string Token)> ClaimedAsync(string? tag = _tag)
        {
            var id = await CreateAsync(JobState.Enqueued, tag: tag);
            return (id, (await Store.ClaimJobByIdAsync(id, "node-a", _lease, Ct)).Claimed!.LeaseToken);
        }

        /// <summary>The jobs the action logged a change of, once per change.</summary>
        public IReadOnlyList<JobId> Changes(string action)
        {
            string[] events = action switch
            {
                "requeue" => ["JobRequeued"],
                "cancel" => ["JobCancelled", "JobCancellationRequested"],
                _ => ["JobDeleted"],
            };
            return [.. Node.Logs.Entries.Where(e => events.Contains(e.EventId.Name)).Select(e => (JobId)e.Value("JobId")!)];
        }

        /// <summary>One job with <see cref="TaggedJobsActionTests._tag"/> in each state.</summary>
        public async Task<IReadOnlyDictionary<JobState, JobId>> OneInEveryStateAsync()
        {
            var jobs = new Dictionary<JobState, JobId>();
            foreach (var state in Enum.GetValues<JobState>())
            {
                jobs[state] = await CreateAsync(state);
            }

            jobs.Should().HaveCount(9, "the checks name every state");
            return jobs;
        }

        public async Task<IReadOnlyList<JobId>> ManyAsync(JobState state, int count)
        {
            var ids = new List<JobId>();
            for (var i = 0; i < count; i++)
            {
                ids.Add(await CreateAsync(state));
            }

            return ids;
        }

        /// <summary>
        /// Creates a PlainJob with the tag and moves it into <paramref name="state"/>. One that ran is at its third attempt
        /// with a cancellation request recorded during the run and a captured line; a failed one retries an hour later.
        /// </summary>
        public async Task<JobId> CreateAsync(JobState state, string? key = null, string? tag = _tag)
        {
            var id = await CreateInAsync(state, key, tag);
            _created.Enqueue(id);
            return id;
        }

        private async Task<JobId> CreateInAsync(JobState state, string? key, string? tag)
        {
            var job = new NewJob(
                "PlainJob", DeadLetters.PlainPayload, "default", maxAttempts: 3, uniqueKey: key, tags: tag is null ? null : [tag],
                parameters: new Dictionary<string, string> { ["tenant"] = "\"acme\"" });
            switch (state)
            {
                case JobState.Scheduled:
                    return Store.InsertForTest(job, state, scheduledAt: Clock.Now.AddDays(1));
                case JobState.Failed:
                    return Store.InsertForTest(job, state, retryAt: Clock.Now.AddHours(1), attempt: 1);
                case JobState.Enqueued or JobState.Awaiting or JobState.Unroutable:
                    return Store.InsertForTest(job, state);
            }

            var id = Store.InsertForTest(job, JobState.Enqueued, attempt: 2);
            var token = (await Store.ClaimJobByIdAsync(id, "node-a", _lease, Ct)).Claimed!.LeaseToken;
            if (state == JobState.Processing)
            {
                return id;
            }

            await CapturedLog.AppendAsync(Store, id, token, "a captured line");
            (await Store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
            var ended = state switch
            {
                JobState.Succeeded => await Store.EndRunAsync(id, token, "node-a", RunOutcome.Succeeded(), Ct) is not null,
                JobState.DeadLettered => await Store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct) is not null,
                JobState.Cancelled => await Store.EndRunAsync(id, token, "node-a", RunOutcome.Cancelled(), Ct) is not null,
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
            };
            ended.Should().BeTrue();
            (Store.Job(id).State, Store.Job(id).Attempt, Store.Job(id).CancellationRequested).Should().Be((state, 3, true));
            return id;
        }

        /// <summary>Makes another caller's change to the job, as the operator or a worker would.</summary>
        public async Task ChangeAsync(JobId id, string change)
        {
            switch (change)
            {
                case "deleted":
                    (await Store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();
                    break;
                case "requeued":
                    (await Store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
                    break;
                case "cancelled":
                    (await Store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                    break;
                default:
                    var claim = (await Store.ClaimJobByIdAsync(id, "worker", _lease, Ct)).Claimed!;
                    if (change == "succeeded")
                    {
                        (await Store.EndRunAsync(id, claim.LeaseToken, "worker", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                    }

                    break;
            }
        }

        /// <summary>Checks the node logged one finished action by tag with these counts.</summary>
        public void ShouldLogActed(string action, int count, int changed, int skipped, int keyHeld, JobId? next)
        {
            var logged = Node.Logged("TaggedJobsActed").Should().ContainSingle().Subject;
            (logged.EventId.Id, logged.Level, logged.Value("Node"), logged.Value("Action"), logged.Value("Tag"))
                .Should().Be((2486, LogLevel.Information, (object?)Node.Id, (object?)action, (object?)ConfigurationText.Quote(_tag)));
            (logged.Value("Count"), logged.Value("Changed"), logged.Value("Skipped"), logged.Value("SkippedKeyHeld"), logged.Value("Next"))
                .Should().Be(((object?)count, (object?)changed, (object?)skipped, (object?)keyHeld, (object?)(next?.Value ?? "none")));
        }

        public ValueTask DisposeAsync() => Node.DisposeAsync();
    }

    /// <summary>
    /// Runs <see cref="BeforeStep"/> before each requeue, cancel and delete of a job, and records the jobs each read of
    /// the tag index returned, as a bulk action's snapshot.
    /// </summary>
    private sealed class StepStore(IJobStore inner) : ForwardingJobStore(inner)
    {
        public Func<JobId, Task>? BeforeStep { get; set; }

        public ConcurrentQueue<IReadOnlyList<JobId>> Snapshots { get; } = new();

        public override async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
        {
            var read = await base.QueryAsync(index, value, page, ct);
            Snapshots.Enqueue(read);
            return read;
        }

        public override async Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
        {
            await StepAsync(jobId);
            return await base.RequeueJobAsync(jobId, node, requiredState, ct);
        }

        public override async Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
        {
            await StepAsync(jobId);
            return await base.CancelJobAsync(jobId, node, ct);
        }

        public override async Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
        {
            await StepAsync(jobId);
            return await base.DeleteJobAsync(jobId, node, ct);
        }

        private Task StepAsync(JobId jobId) => BeforeStep?.Invoke(jobId) ?? Task.CompletedTask;
    }
}
