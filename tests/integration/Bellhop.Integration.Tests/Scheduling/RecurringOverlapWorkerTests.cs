using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>A CRM sync whose handler records the slot of each run.</summary>
public sealed record SyncCrm(string Slot) : IJob;

/// <summary>The slots the SyncCrm handlers of one node ran, in order.</summary>
public sealed class SyncCrmRuns
{
    public ConcurrentQueue<string> Slots { get; } = new();
}

public sealed class SyncCrmHandler(SyncCrmRuns runs) : IJobHandler<SyncCrm>
{
    public Task HandleAsync(SyncCrm job, JobContext ctx, CancellationToken ct)
    {
        runs.Slots.Enqueue(job.Slot);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Occurrences decided by trigger now and run by worker nodes over one in-memory store: waiting occurrences started by
/// the workers' promotion duty one at a time, CancelPrevious signalling the earlier run's handler, and a newer
/// occurrence superseding an Unroutable one so that a worker registering the handler later runs only the newer job.
/// </summary>
public sealed class RecurringOverlapWorkerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IRecurringJobManager Manager(JobNode node) => node.Host.Services.GetRequiredService<IRecurringJobManager>();

    private static RecurringJobOptions Policy(OverlapPolicy policy, int max = 1) => new() { OverlapPolicy = policy, MaxQueuedOccurrences = max };

    [Fact]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "INV-204")]
    public async Task UnderQueue2_TheWorkerRunsTheOccurrencesOneAtATime_InTheOrderTheyWereCreated()
    {
        var gate = new WaitGate();
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(memory, worker: true, configure: b => b.AddWaitJobs(gate));
        var manager = Manager(worker);
        await manager.AddAsync("drain-queue", "0 * * * *", new WaitJob(0), Policy(OverlapPolicy.Queue, 2), Ct);
        try
        {
            var first = await manager.TriggerAsync("drain-queue", new WaitJob(1), Ct);
            var second = await manager.TriggerAsync("drain-queue", new WaitJob(2), Ct);
            var third = await manager.TriggerAsync("drain-queue", new WaitJob(3), Ct);
            (first.State, second.State, third.State).Should().Be(
                (RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting, RecurringOccurrenceState.Waiting));

            await worker.RunUntilAsync(() => gate.Started.Contains(1), "the first occurrence's job runs");
            await worker.RunPromotionAsync();
            gate.Started.Should().Equal([1], "the waiting occurrences wait while job 1 runs");

            gate.Release(1);
            await worker.RunUntilAsync(() => gate.Started.Contains(2), "the second occurrence started once job 1 succeeded");
            await worker.RunPromotionAsync();
            (await worker.Store.AllOccurrencesAsync("drain-queue", Ct))[2].State.Should().Be(RecurringOccurrenceState.Waiting, "job 2 is unfinished");

            gate.Release(2);
            await worker.RunUntilAsync(() => gate.Started.Contains(3), "the third occurrence started once job 2 succeeded");
            gate.Release(3);
            var occurrences = await worker.Store.AllOccurrencesAsync("drain-queue", Ct);
            await worker.RunUntilAsync(() => memory.Job(occurrences[2].JobId!).State == JobState.Succeeded, "job 3 succeeded");

            gate.Started.Should().Equal(1, 2, 3);
            gate.MaxRunning.Should().Be(1, "one runner at a time, whatever the maximum");
            worker.Logged("RecurringOccurrenceStarted").Select(e => e.Value("OccurrenceId")).Should().Equal(first.Id, second.Id, third.Id);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "SCN-215")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-125")]
    public async Task ANewerOccurrenceSupersedesAnUnroutableOne_SoAWorkerThatRegistersTheHandlerLaterRunsOnlyTheNewerJob()
    {
        var storeClock = new ManualClock(At(2026, 11, 10, 10, 0));
        var memory = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(memory, configure: b => b.AddJob<SyncCrm, SyncCrmHandler>());
        await using var other = await JobNode.StartAsync(memory, worker: true, claims: false);
        var manager = Manager(web);
        // Not due during the test, so only the trigger nows create occurrences.
        await manager.AddAsync("sync-crm", "0 0 1 1 *", new SyncCrm("scheduled"), Policy(OverlapPolicy.Skip), Ct);
        var at1000 = await manager.TriggerAsync("sync-crm", new SyncCrm("10:00"), Ct);
        storeClock.Now = At(2026, 11, 10, 10, 6);
        await other.RunHeartbeatsAsync();
        memory.Job(at1000.JobId!).State.Should().Be(JobState.Unroutable, "no running worker has the SyncCrm handler");

        var at1006 = await manager.TriggerAsync("sync-crm", new SyncCrm("10:06"), Ct);

        (at1006.State, at1006.ScheduledFor).Should().Be((RecurringOccurrenceState.Started, At(2026, 11, 10, 10, 6)), "the Unroutable job is not unfinished");
        var superseded = memory.History(at1000.JobId!)[^1];
        (superseded.From, superseded.To, superseded.Reason, superseded.At).Should().Be(
            (JobState.Unroutable, JobState.Cancelled, JobTransitionReason.Superseded, memory.History(at1006.JobId!)[0].At));
        memory.Job(at1006.JobId!).State.Should().Be(JobState.Enqueued);

        var runs = new SyncCrmRuns();
        await using var crm = await JobNode.StartAsync(memory, worker: true, configure: b =>
        {
            b.Services.AddSingleton(runs);
            b.AddJob<SyncCrm, SyncCrmHandler>();
        });
        await crm.RunUntilAsync(() => memory.Job(at1006.JobId!).State == JobState.Succeeded, "the worker with the handler ran the 10:06 job");
        await crm.RunHeartbeatsAsync();

        runs.Slots.Should().Equal("10:06");
        memory.Job(at1000.JobId!).State.Should().Be(JobState.Cancelled, "a superseded job never comes back when its handler does");
        (await crm.Store.AllOccurrencesAsync("sync-crm", Ct)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            (At(2026, 11, 10, 10, 0), RecurringOccurrenceState.Started), (At(2026, 11, 10, 10, 6), RecurringOccurrenceState.Started));
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-136")]
    public async Task UnderCancelPrevious_TheEarlierRunsHandlerIsSignalled_AndBothRunUntilItHonoursItsToken()
    {
        var log = new TimeoutLog();
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(memory, worker: true, configure: b => b.AddTimeoutJobs(log));
        var manager = Manager(worker);
        await manager.AddAsync<TimeoutJob>("cancel-previous", "0 * * * *", options: Policy(OverlapPolicy.CancelPrevious), ct: Ct);
        try
        {
            var first = await manager.TriggerAsync("cancel-previous", new TimeoutJob(1, TimeoutBehaviour.ThrowsWhenSignalled), Ct);
            await worker.RunUntilAsync(() => log.HasStarted(1), "the first occurrence's handler runs");

            var second = await manager.TriggerAsync("cancel-previous", new TimeoutJob(2, TimeoutBehaviour.Returns), Ct);

            second.State.Should().Be(RecurringOccurrenceState.Started);
            var requested = worker.Logged("RecurringPreviousCancellationRequested").Should().ContainSingle().Subject;
            (requested.Level, requested.EventId.Id, requested.Value("JobId"), requested.Value("LeaseOwner"))
                .Should().Be((LogLevel.Information, 2122, (object?)first.JobId, (object?)worker.Id));
            await worker.RunUntilAsync(
                () => memory.Job(first.JobId!).State == JobState.Cancelled && memory.Job(second.JobId!).State == JobState.Succeeded,
                "the first handler honoured its token and the second ran");
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
            memory.History(first.JobId!)[^1].Reason.Should().Be(JobTransitionReason.Cancelled);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task AWaitingOccurrence_StartsOnce_WhenSeveralWorkerNodesSeeTheEarlierJobFinish()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync("sync-crm", OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync("sync-crm", OverlapPolicy.Queue);
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                nodes.Add(await JobNode.StartAsync(store.Memory, worker: true, claims: false));
            }

            await store.MoveAsync(first, JobState.Succeeded);
            await RunWaitingStartsAsync(nodes);

            var occurrences = await store.OccurrencesAsync("sync-crm");
            occurrences[1].State.Should().Be(RecurringOccurrenceState.Started);
            (await store.JobsAsync()).Should().HaveCount(2, "the waiting occurrence got exactly one job");
            nodes.Sum(n => n.Logged("RecurringOccurrenceStarted").Count).Should().Be(1, "one node started it");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task WhenStartingWaitingOccurrencesFails_ItIsLoggedApart_PromotionGoesOn_AndTheyStartOnceTheStoreAnswers()
    {
        var gate = new WaitGate();
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var worker = await JobNode.StartAsync(memory, worker: true, configure: b => b.AddWaitJobs(gate));
        var manager = Manager(worker);
        await manager.AddAsync("drain-queue", "0 * * * *", new WaitJob(0), Policy(OverlapPolicy.Queue), Ct);
        try
        {
            var first = await manager.TriggerAsync("drain-queue", new WaitJob(1), Ct);
            await manager.TriggerAsync("drain-queue", new WaitJob(2), Ct);
            await worker.RunUntilAsync(() => gate.Started.Contains(1), "the first occurrence's job runs");
            var failure = new IOException("connection reset");
            worker.Store.WaitingStartFailure = failure;
            gate.Release(1);
            await worker.RunUntilAsync(() => memory.Job(first.JobId!).State == JobState.Succeeded, "job 1 succeeded");

            var promotions = worker.Store.PromoteCalls;
            var calls = worker.Store.WaitingStartCalls;
            await worker.RunUntilAsync(() => worker.Store.WaitingStartCalls >= calls + 3, "the worker tried three more times");

            worker.Store.PromoteCalls.Should().BeGreaterThan(promotions, "a failing waiting start does not hold promotion back");
            (await worker.Store.AllOccurrencesAsync("drain-queue", Ct))[1].State.Should().Be(RecurringOccurrenceState.Waiting);
            var warning = worker.Logged("WaitingOccurrencesStartFailed").Should().ContainSingle("then once a minute").Subject;
            (warning.Level, warning.EventId.Id, warning.Exception).Should().Be((LogLevel.Warning, 2123, (Exception?)failure));
            worker.Logged("WaitingOccurrencesStillFailing").Should().NotBeEmpty()
                .And.AllSatisfy(e => (e.Level, e.EventId.Id).Should().Be((LogLevel.Debug, 2124)));
            worker.Logged("PromotionFailed").Should().BeEmpty();

            worker.Store.WaitingStartFailure = null;
            await worker.RunUntilAsync(() => gate.Started.Contains(2), "the waiting occurrence started once the store answered");

            var recovered = worker.Logged("WaitingOccurrencesRecovered").Should().ContainSingle().Subject;
            (recovered.Level, recovered.EventId.Id).Should().Be((LogLevel.Information, 2125));
            ((int)recovered.Value("FailedPasses")!).Should().BeGreaterThanOrEqualTo(3);
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    /// <summary>
    /// Moves each node's clock on until two more of its waiting-start calls have answered, so at least one of them began
    /// after this call did and saw the store as it then stood.
    /// </summary>
    private static Task RunWaitingStartsAsync(IReadOnlyList<JobNode> nodes)
    {
        var before = nodes.Select(n => n.Store.WaitingStartCalls).ToList();
        bool Done(int i) => nodes[i].Store.WaitingStartCalls >= before[i] + 2;
        return Eventually.Async(
            () => Enumerable.Range(0, nodes.Count).All(Done),
            "every worker node tried to start waiting occurrences twice more",
            () =>
            {
                for (var i = 0; i < nodes.Count; i++)
                {
                    if (!Done(i))
                    {
                        nodes[i].Clock.Advance(nodes[i].PollInterval);
                    }
                }
            });
    }
}
