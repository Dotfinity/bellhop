using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A Queue(2) recurring job with two waiting occurrences, stopped by an operator's pause or removal or by the scheduler's
/// orphaning or orphan-policy Delete: the waiting occurrences are skipped with the matching reason and never start, the
/// running one is left alone, and IRecurringJobManager's last outcome follows each occurrence as it ends.
/// </summary>
public sealed class RecurringStopTests
{
    private const string _name = "drain-queue";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecurringJobOptions Queue2 => new() { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 2 };

    private static IRecurringJobManager Manager(JobNode node) => node.Host.Services.GetRequiredService<IRecurringJobManager>();

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    public async Task AnOperatorsPause_SkipsBothWaitingOccurrencesAsPaused_TheRunningOneFinishes_AndNeitherStartsAfterTheResume()
    {
        var gate = new WaitGate();
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(memory, worker: true, configure: b => b.AddWaitJobs(gate));
        var manager = Manager(worker);
        await manager.AddAsync(_name, "0 * * * *", new WaitJob(0), Queue2, Ct);
        try
        {
            var first = await manager.TriggerAsync(_name, new WaitJob(1), Ct);
            var second = await manager.TriggerAsync(_name, new WaitJob(2), Ct);
            var third = await manager.TriggerAsync(_name, new WaitJob(3), Ct);
            await worker.RunUntilAsync(() => gate.Started.Contains(1), "the first occurrence's job runs");

            (await manager.PauseAsync(_name, Ct)).Should().BeTrue();

            var occurrences = await worker.Store.AllOccurrencesAsync(_name, Ct);
            occurrences.Select(o => (o.Id, o.State, o.SkipReason)).Should().Equal(
                (first.Id, RecurringOccurrenceState.Started, null),
                (second.Id, RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Paused),
                (third.Id, RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Paused));
            memory.Job(first.JobId!).State.Should().Be(JobState.Processing, "the pause leaves the running job alone");
            var skipped = await manager.GetLastOutcomeAsync(_name, Ct);
            (skipped!.Kind, skipped.OccurrenceId, skipped.SkipReason).Should().Be(
                (RecurringJobOutcomeKind.Skipped, third.Id, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Paused));
            var paused = worker.Logged("RecurringJobPaused").Should().ContainSingle().Subject;
            (paused.Level, paused.EventId.Id).Should().Be((LogLevel.Information, 2113));
            paused.Message.Should().Contain("waiting was skipped");

            (await manager.ResumeAsync(_name, Ct)).Should().BeTrue();
            gate.Release(1);
            await worker.RunUntilAsync(() => memory.Job(first.JobId!).State == JobState.Succeeded, "the running job succeeds");
            await worker.RunPromotionAsync();

            gate.Started.Should().Equal([1], "a skipped occurrence never starts, not even after a resume");
            (await manager.GetLastOutcomeAsync(_name, Ct)).Should().Be(new RecurringJobOutcome
            {
                Kind = RecurringJobOutcomeKind.Succeeded,
                OccurrenceId = first.Id,
                ScheduledFor = first.ScheduledFor,
                JobId = first.JobId,
                At = memory.History(first.JobId!)[^1].At,
            });
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-213")]
    public async Task AnOperatorsRemoval_SkipsTheWaitingOccurrencesAsRemoved_AndLeavesTheEnqueuedJob()
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(memory, worker: true, claims: false);
        var manager = Manager(node);
        await manager.AddAsync(_name, "0 * * * *", new PlainJob("ops", 1), Queue2, Ct);
        var first = await manager.TriggerAsync(_name, ct: Ct);
        await manager.TriggerAsync(_name, ct: Ct);
        await manager.TriggerAsync(_name, ct: Ct);

        (await manager.RemoveAsync(_name, Ct)).Should().BeTrue();

        (await node.Store.AllOccurrencesAsync(_name, Ct)).Skip(1).Select(o => o.SkipReason).Should().Equal(
            RecurringOccurrenceSkipReason.Removed, RecurringOccurrenceSkipReason.Removed);
        memory.Job(first.JobId!).State.Should().Be(JobState.Enqueued);
        node.Logged("RecurringJobRemovedByOperator").Should().ContainSingle().Which.Message.Should().Contain("waiting was skipped");
        (await FluentActions.Awaiting(() => manager.GetLastOutcomeAsync(_name, Ct)).Should().ThrowAsync<RecurringJobRejectedException>())
            .Which.Reason.Should().Be(RecurringJobRejection.NotFound, "a removed job's last outcome is not read through the manager");
        (await node.Store.LastOutcomeAsync(_name, Ct))!.SkipReason.Should().Be(RecurringOccurrenceSkipReason.Removed);
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [InlineData(OrphanPolicy.Orphan, RecurringOccurrenceSkipReason.Orphaned, "RecurringJobOrphaned")]
    [InlineData(OrphanPolicy.Delete, RecurringOccurrenceSkipReason.Removed, "RecurringJobRemoved")]
    public async Task TheSchedulersOrphaningOrDelete_SkipsTheWaitingOccurrences_WithTheMatchingReason(
        OrphanPolicy orphanPolicy, RecurringOccurrenceSkipReason reason, string logged)
    {
        var release = new Release((_name, Cron.Hourly(), new PlainJob("ops", 1), Queue2 with { OrphanPolicy = orphanPolicy }));
        var storeClock = new ManualClock(JobNode.Start);
        var memory = new InMemoryJobStore(storeClock);
        var old = await JobNode.StartAsync(memory, worker: true, claims: false, configure: release.Configure);
        await old.RunHeartbeatsAsync();
        var manager = Manager(old);
        var first = await manager.TriggerAsync(_name, ct: Ct);
        await manager.TriggerAsync(_name, ct: Ct);
        await manager.TriggerAsync(_name, ct: Ct);
        await using var next = await JobNode.StartAsync(memory, worker: true, claims: false, configure: new Release().Configure);
        await next.RunHeartbeatsAsync();
        await old.DisposeAsync();

        await PassAsync(storeClock, NodeLost, next);

        (await next.Store.AllOccurrencesAsync(_name, Ct)).Select(o => (o.State, o.SkipReason)).Should().Equal(
            (RecurringOccurrenceState.Started, null), (RecurringOccurrenceState.Skipped, reason), (RecurringOccurrenceState.Skipped, reason));
        memory.Job(first.JobId!).State.Should().Be(JobState.Enqueued, "the orphaning leaves the started occurrence's job alone");
        next.Logged(logged).Should().ContainSingle().Which.Message.Should().Contain("waiting was skipped");
        (await next.Store.LastOutcomeAsync(_name, Ct))!.SkipReason.Should().Be(reason);
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-224")]
    public async Task AWorkersWaitingStart_SkipsAndLogsAnOccurrenceALateTriggerLeftForARemovedJob_AndStartsNoJob()
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(memory, worker: true, claims: false);
        var manager = Manager(node);
        await manager.AddAsync(_name, "0 * * * *", new PlainJob("ops", 1), Queue2, Ct);
        var first = await manager.TriggerAsync(_name, ct: Ct);
        await manager.RemoveAsync(_name, Ct);

        // A trigger now that read the job just before the removal, and whose write landed just after it.
        var late = await node.Store.CreateOccurrenceAsync(
            new NewOccurrence(_name, new NewJob(PlainJobName, "{}", "default"), OverlapPolicy.Queue, 2), "trigger", Ct);
        late.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        memory.Job(first.JobId!).State.Should().Be(JobState.Enqueued);

        await node.RunPromotionAsync();

        (await node.Store.AllOccurrencesAsync(_name, Ct))[1].SkipReason.Should().Be(RecurringOccurrenceSkipReason.Removed);
        (await KeyHolders.AllJobsAsync(memory)).Should().ContainSingle("nothing starts for a removed job");
        var dropped = node.Logged("WaitingOccurrenceDropped").Should().ContainSingle().Subject;
        (dropped.Level, dropped.EventId.Id, dropped.Value("OccurrenceId")).Should().Be((LogLevel.Information, 2126, (object?)late.Occurrence.Id));
        node.Logged("RecurringOccurrenceStarted").Should().ContainSingle("only the first occurrence started");
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-222")]
    public async Task TheLastOutcome_FollowsEachOccurrenceAsItEnds_ASkipThenACancel()
    {
        var gate = new WaitGate();
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(memory, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Queues = ["held"]));
        var manager = Manager(worker);
        await manager.AddAsync(_name, "0 * * * *", new WaitJob(0), new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Skip }, Ct);
        try
        {
            (await manager.GetLastOutcomeAsync(_name, Ct)).Should().BeNull("no occurrence has ended");
            var cancelled = await manager.TriggerAsync(_name, new WaitJob(1), Ct);
            var skipped = await manager.TriggerAsync(_name, new WaitJob(2), Ct);
            (await manager.GetLastOutcomeAsync(_name, Ct))!.Should().Match<RecurringJobOutcome>(
                o => o.Kind == RecurringJobOutcomeKind.Skipped && o.OccurrenceId == skipped.Id && o.SkipReason == RecurringOccurrenceSkipReason.Overlap);

            await worker.Client.CancelAsync(cancelled.JobId!, Ct);
            (await manager.GetLastOutcomeAsync(_name, Ct))!.Should().Match<RecurringJobOutcome>(
                o => o.Kind == RecurringJobOutcomeKind.Cancelled && o.JobId == cancelled.JobId);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task WhenTheStoreFailsToReadTheLastOutcome_TheFailureIsLoggedAndThrown()
    {
        await using var op = await RecurringOperator.StartAsync(JobNode.Start);
        await op.Memory.AddDirectlyAsync(Declared(_name, JobNode.Start));
        op.Store.LastOutcomeFailure = new TimeoutException("the store did not answer");

        await FluentActions.Awaiting(() => op.Manager.GetLastOutcomeAsync(_name, Ct)).Should().ThrowAsync<TimeoutException>();

        var failed = op.Node.Logged("RecurringManagementFailed").Should().ContainSingle().Subject;
        (failed.Level, failed.EventId.Id).Should().Be((LogLevel.Error, 2116));
        failed.Message.Should().Contain($"read the last outcome of the recurring job \"{_name}\"");
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task WhenTheStoreReturnsNoLastOutcomes_TheFailureNamesTheStoreAndTheMember_AndIsLogged()
    {
        await using var op = await RecurringOperator.StartAsync(JobNode.Start);
        await op.Memory.AddDirectlyAsync(Declared(_name, JobNode.Start));
        op.Store.LastOutcomesMissing = true;

        (await FluentActions.Awaiting(() => op.Manager.GetLastOutcomeAsync(_name, Ct)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(typeof(ObservedStore).FullName).And.Contain(nameof(IJobStore.GetLastOutcomesAsync));

        var failed = op.Node.Logged("RecurringManagementFailed").Should().ContainSingle().Subject;
        (failed.Level, failed.EventId.Id).Should().Be((LogLevel.Error, 2116));
    }
}
