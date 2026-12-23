using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The Redis store's occurrence decisions beyond the conformance suite's: CancelPrevious and the superseding of an
/// Unroutable job in the script that starts an occurrence, the last outcome recorded by the scripts that finish, cancel
/// or skip, a requeued job in the way again, the skips of a pause and of a removal, and the numbers of an occurrence
/// created after a flush. Each test runs under a prefix of its own, whose commands and keys the scope checks.
/// </summary>
public sealed class RecurringOccurrenceTests(RedisServer server) : RedisTest(server)
{
    private const string _name = "nightly-sync";
    private const string _node = "node-1";
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    [Fact]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    public async Task UnderCancelPrevious_AnEnqueuedEarlierJobIsCancelled_AndAProcessingOneIsAskedToStop_InTheStartingScript()
    {
        var store = await StoreAsync();
        var enqueued = (await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Allow), _node, Ct)).Job!;
        var processing = (await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Allow), _node, Ct)).Job!;
        (await store.ClaimJobByIdAsync(processing.Id, _node, _lease, Ct)).Claimed.Should().NotBeNull();

        var decision = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.CancelPrevious), _node, Ct);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Select(c => (c.Job.Id, c.PreviousState, c.Changed, c.Job.State, c.Job.CancellationRequested)).Should().Equal(
            (enqueued.Id, JobState.Enqueued, true, JobState.Cancelled, false),
            (processing.Id, JobState.Processing, true, JobState.Processing, true));
        (await store.GetJobHistoryAsync(enqueued.Id, Ct))![^1].Reason.Should().Be(JobTransitionReason.Cancelled);
        var outcome = await store.LastOutcomeAsync(_name, Ct);
        (outcome!.Kind, outcome.JobId).Should().Be((RecurringJobOutcomeKind.Cancelled, enqueued.Id));
    }

    [Fact]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "REQ-240")]
    public async Task AStart_SupersedesAnEarlierUnroutableJob_InTheStartingScript()
    {
        var conformance = await RedisConformanceStore.CreateAsync(Scope);
        var store = conformance.Store;
        var unroutable = (await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), _node, Ct)).Job!;
        await conformance.SetJobStateAsync(unroutable.Id, JobState.Unroutable, Ct);

        var started = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), _node, Ct);

        started.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "an Unroutable job holds nothing back");
        started.Cancellations.Should().ContainSingle().Which.Job.Should().Match<JobInfo>(j => j.Id == unroutable.Id && j.State == JobState.Cancelled);
        (await store.GetJobHistoryAsync(unroutable.Id, Ct))![^1].Reason.Should().Be(JobTransitionReason.Superseded);
    }

    [Fact]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-225")]
    public async Task ATriggerOfTwoInstantsUnderCancelPrevious_CancelsTheJobItsFirstOccurrenceStarted()
    {
        var store = await StoreAsync();
        var now = await store.GetUtcNowAsync(Ct);
        var due = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddMinutes(-2);
        (await store.AddRecurringJobAsync(Recurring(due, OverlapPolicy.CancelPrevious), Ct)).Should().BeTrue();
        var read = (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle().Subject;

        var written = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(
                read,
                due.AddHours(1),
                null,
                [Occurrence(OverlapPolicy.CancelPrevious, due), Occurrence(OverlapPolicy.CancelPrevious, due.AddMinutes(1))],
                new MissedInstants(due, due.AddMinutes(1), 2, 0, null, catchUpOccurrences: 2)),
            _node,
            Ct);

        written!.Occurrences.Select(d => d.Occurrence.State).Should().Equal(RecurringOccurrenceState.Started, RecurringOccurrenceState.Started);
        var first = written.Occurrences[0].Job!;
        first.State.Should().Be(JobState.Enqueued, "the decision answers the job as it left it");
        written.Occurrences[1].Cancellations.Should().ContainSingle().Which.Job.Should().Match<JobInfo>(j => j.Id == first.Id && j.State == JobState.Cancelled);
        written.Miss!.Occurrences.Should().Equal(written.Occurrences.Select(d => d.Occurrence));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(written.Miss);
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().BeEmpty("the next run moved an hour on");
    }

    [Fact]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-239")]
    public async Task ASuccess_RecordsTheOutcome_AndARequeue_PutsTheJobBackInTheWay()
    {
        var store = await StoreAsync();
        var started = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), _node, Ct);
        var job = started.Job!;
        var claim = (await store.ClaimJobByIdAsync(job.Id, _node, _lease, Ct)).Claimed!;
        (await store.EndRunAsync(job.Id, claim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        var outcome = await store.LastOutcomeAsync(_name, Ct);
        (outcome!.Kind, outcome.JobId, outcome.OccurrenceId).Should().Be((RecurringJobOutcomeKind.Succeeded, job.Id, started.Occurrence.Id));

        (await store.RequeueJobAsync(job.Id, _node, null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var skipped = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), _node, Ct);

        (skipped.Occurrence.State, skipped.Occurrence.SkipReason).Should().Be((RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap));
        outcome = await store.LastOutcomeAsync(_name, Ct);
        (outcome!.Kind, outcome.SkipReason, outcome.OccurrenceId).Should().Be((RecurringJobOutcomeKind.Skipped, RecurringOccurrenceSkipReason.Overlap, skipped.Occurrence.Id));
        skipped.Occurrence.Id.Should().BeGreaterThan(started.Occurrence.Id);
    }

    [Fact]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-224")]
    public async Task APause_SkipsTheWaitingOccurrences_AndAfterARemovalTheStartSkipsThemAsRemoved()
    {
        var store = await StoreAsync();
        var now = await store.GetUtcNowAsync(Ct);
        (await store.AddRecurringJobAsync(Recurring(now.AddDays(1), OverlapPolicy.Queue, maxQueued: 2), Ct)).Should().BeTrue();
        await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Queue, maxQueued: 2), _node, Ct);
        await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Queue, maxQueued: 2), _node, Ct);
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();

        var paused = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }), _node, Ct);

        (await store.AllOccurrencesAsync(_name, Ct)).Select(o => (o.State, o.SkipReason)).Should().Equal(
            (RecurringOccurrenceState.Started, null), (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Paused));
        (await store.LastOutcomeAsync(_name, Ct))!.SkipReason.Should().Be(RecurringOccurrenceSkipReason.Paused);

        await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Queue, maxQueued: 2), _node, Ct);
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(paused!.Written!, null), _node, Ct)).Should().NotBeNull();
        var waiting = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Queue, maxQueued: 2), _node, Ct);
        var started = await store.StartWaitingOccurrencesAsync(10, _node, Ct);

        started.Select(d => (d.Occurrence.Id, d.Occurrence.SkipReason)).Should().Equal((waiting.Occurrence.Id, RecurringOccurrenceSkipReason.Removed));
        (await store.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    public async Task AfterAFlush_ANewOccurrenceAndItsJob_AreNumberedAboveTheOccurrenceOfARunThatSurvived()
    {
        var store = Scope.CreateStore();
        store.WorkerStarting();
        var started = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Allow), _node, Ct);
        var job = started.Job!.Id;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        (await store.RenewLeaseAsync(job, token, _lease, Ct)).Should().NotBeNull("the run re-created its record, occurrence and all");
        var generation = await Scope.GenerationAsync();
        await Scope.WriteGenerationAsync(generation.Marker!.Value, null, generation.LastReset!.Value);

        var next = await store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Allow), _node, Ct);

        next.Occurrence.Id.Should().BeGreaterThan(started.Occurrence.Id, "the erased occurrence counter starts again above every id given before");
        string.CompareOrdinal(next.Job!.Id.Value, job.Value).Should().BePositive("so does the job sequence");
        (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Processing, "the surviving run keeps its occurrence");
    }

    private async Task<IJobStore> StoreAsync() => (await RedisConformanceStore.CreateAsync(Scope)).Store;

    private static NewOccurrence Occurrence(OverlapPolicy policy, DateTimeOffset? at = null, int maxQueued = 1) =>
        new(_name, new NewJob("PlainJob", "{}", "recurring"), policy, maxQueued, at);

    private static RecurringJobRecord Recurring(DateTimeOffset nextRunAt, OverlapPolicy policy, int maxQueued = 1) => new()
    {
        Name = _name,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = policy,
        MaxQueuedOccurrences = maxQueued,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };
}
