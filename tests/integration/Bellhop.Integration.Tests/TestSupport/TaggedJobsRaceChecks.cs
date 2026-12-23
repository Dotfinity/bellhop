using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>What a <see cref="TagRaceJob"/>'s handler does when it runs.</summary>
public enum TagRaceStep
{
    Succeed,
    Fail,
    Hold,
    Spawn,
    TagItself,
}

/// <summary>A job a worker node runs while a bulk action by its tag is under way.</summary>
public sealed record TagRaceJob(string Tag, TagRaceStep Step) : IJob;

/// <summary>The jobs the race jobs' handlers gave the tag while they ran: the jobs they created with it, and themselves.</summary>
public sealed class TagRaceLedger
{
    public ConcurrentBag<JobId> Tagged { get; } = [];
}

public sealed class TagRaceJobHandler(IJobClient client, TagRaceLedger ledger) : IJobHandler<TagRaceJob>
{
    public async Task HandleAsync(TagRaceJob job, JobContext ctx, CancellationToken ct)
    {
        switch (job.Step)
        {
            case TagRaceStep.Fail:
                throw new InvalidOperationException("The race job failed.");
            case TagRaceStep.Hold:
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
                break;
            case TagRaceStep.Spawn:
                var created = await client.EnqueueAsync(new TagRaceJob(job.Tag, TagRaceStep.Succeed), TaggedJobsRaceChecks.Options(job.Tag), ct);
                ledger.Tagged.Add(created.JobId);
                break;
            case TagRaceStep.TagItself:
                await ctx.AddTagAsync(job.Tag, ct);
                ledger.Tagged.Add(ctx.JobId);
                break;
        }
    }
}

/// <summary>
/// The tags page's bulk requeue, cancel and delete by tag on a real store, shared by every store's tests: the action runs
/// through Bellhop's own client while two worker nodes claim, finish, fail and hold the tagged jobs and their handlers
/// create jobs with the tag and tag themselves. Afterwards every job of the action's snapshot (the one read of the tag's
/// jobs it starts with) is counted once, each job it changed was changed once and wholly, and no job that got the tag
/// later was touched. Each round uses a tag of its own on the same store.
/// </summary>
internal static class TaggedJobsRaceChecks
{
    /// <summary>The queue the worker nodes drain.</summary>
    public const string RaceQueue = "tag-race";

    /// <summary>A queue no worker node drains, so its jobs stay in the state the check puts them in.</summary>
    private const string _parkedQueue = "tag-parked";

    private const int _rounds = 3;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(30);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static readonly JobState[] _notStarted = [JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable];

    private static readonly JobState[] _finished = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A race job's options: in the worker nodes' queue unless another is given, with a retry an hour away and a timeout no run reaches.</summary>
    public static EnqueueOptions Options(string? tag, string queue = RaceQueue, int maxAttempts = 1) => new()
    {
        Queue = queue,
        Tags = tag is null ? null : [tag],
        MaxAttempts = maxAttempts,
        RetryDelays = [TimeSpan.FromHours(1)],
        Timeout = TimeSpan.FromHours(1),
    };

    public static async Task TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJobAsync(
        ConformanceStore store, string action)
    {
        for (var round = 0; round < _rounds; round++)
        {
            await RoundAsync(store, action, $"race:{action}-{round}", round);
        }
    }

    private static async Task RoundAsync(ConformanceStore store, string action, string tag, int round)
    {
        var ledger = new TagRaceLedger();
        var steps = new ActionSteps(store.Store, tag, round);
        await using (var seeder = await JobNode.StartAsync(store.Store, configure: b => Register(b, ledger)))
        {
            await SeedAsync(store.Store, seeder.Client, tag);
        }

        await using var actor = await JobNode.StartAsync(steps, configure: b => Register(b, ledger));

        TaggedJobsBatch result;
        var workers = new[] { await StartWorkerAsync(store.Store, ledger), await StartWorkerAsync(await store.OpenNodeAsync(Ct), ledger) };
        try
        {
            using var stop = new CancellationTokenSource();
            var pump = PumpAsync(workers, stop.Token);
            try
            {
                result = await ActAsync((JobClient)actor.Client, action, tag);
            }
            finally
            {
                await stop.CancelAsync();
                await pump;
            }
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.DisposeAsync();
            }
        }

        var because = $"round {round} of {action}";
        var snapshot = steps.Snapshots.Should().ContainSingle(because).Subject;
        snapshot.Should().OnlyHaveUniqueItems(because).And.HaveCountLessThan(JobIndexPage.MaxSize, because);
        result.Should().Be(new TaggedJobsBatch(result.Changed, snapshot.Count - result.Changed, 0, null), $"{because}: every job of the snapshot is counted once");
        var changes = Changes(actor, action);
        changes.Select(c => c.Id).Should().OnlyHaveUniqueItems($"{because}: no job is changed twice")
            .And.HaveCount(result.Changed, because)
            .And.BeSubsetOf(snapshot, $"{because}: only jobs tagged when the action started are changed");

        var changed = changes.ToDictionary(c => c.Id, c => c.Event);
        foreach (var id in snapshot)
        {
            await ShouldBeWholeAsync(store.Store, actor.Id, action, tag, id, changed.GetValueOrDefault(id), because);
        }

        var stillTagged = await store.Store.QueryAsync(IJobIndex.TagIndex, tag, new JobIndexPage(JobIndexPage.MaxSize), Ct);
        if (action == "delete")
        {
            stillTagged.Should().NotIntersectWith(changed.Keys, $"{because}: a deleted job leaves no index entry behind");
        }

        var later = ledger.Tagged.Concat(stillTagged).Except(snapshot).Distinct().ToList();
        foreach (var id in later)
        {
            (await store.Store.GetJobAsync(id, Ct)).Should().NotBeNull($"{because}: a job tagged later is not deleted");
            (await store.Store.GetJobHistoryAsync(id, Ct)).Should().NotContain(t => t.Node == actor.Id, $"{because}: a job tagged later is not touched");
        }

        actor.Logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error, because);
    }

    /// <summary>Checks one job of the snapshot: one the action changed shows that change once and in full, any other none of it.</summary>
    private static async Task ShouldBeWholeAsync(IJobStore store, string actor, string action, string tag, JobId id, string? change, string because)
    {
        var job = await store.GetJobAsync(id, Ct);
        var history = await store.GetJobHistoryAsync(id, Ct);
        var byActor = history?.Where(t => t.Node == actor).ToList() ?? [];
        if (change is null)
        {
            job.Should().NotBeNull($"{because}: a skipped job is not deleted");
            byActor.Should().BeEmpty($"{because}: a skipped job is left unchanged");
            return;
        }

        switch (change)
        {
            case "JobRequeued":
                var requeue = byActor.Should().ContainSingle($"{because}: a job is requeued once").Subject;
                (requeue.To, requeue.Reason).Should().Be((JobState.Enqueued, JobTransitionReason.Requeued), because);
                _finished.Should().Contain(requeue.From!.Value, because);
                var claimsSince = history!.SkipWhile(t => !ReferenceEquals(t, requeue)).Count(t => t.To == JobState.Processing);
                job!.Attempt.Should().Be(claimsSince, $"{because}: a requeue resets the attempt, and each claim after it counts one");
                job.CancellationRequested.Should().BeFalse($"{because}: a requeue clears the cancellation request");
                job.Tags.Should().Contain(tag, because);
                break;
            case "JobCancelled":
                var cancel = byActor.Should().ContainSingle($"{because}: a job is cancelled once").Subject;
                (cancel.To, cancel.Reason).Should().Be((JobState.Cancelled, JobTransitionReason.Cancelled), because);
                _notStarted.Should().Contain(cancel.From!.Value, $"{because}: only a job not started is cancelled at once");
                job!.State.Should().Be(JobState.Cancelled, because);
                break;
            case "JobCancellationRequested":
                byActor.Should().BeEmpty($"{because}: a running job's request is recorded, not a transition");
                job!.CancellationRequested.Should().BeTrue($"{because}: the request is recorded on the job");
                history.Should().Contain(t => t.To == JobState.Processing, because);
                break;
            default:
                job.Should().BeNull($"{because}: a deleted job is gone");
                history.Should().BeNull($"{because}: its history goes with it");
                break;
        }
    }

    /// <summary>The jobs the actor logged a change of, each with the event, once per change.</summary>
    private static IReadOnlyList<(JobId Id, string Event)> Changes(JobNode actor, string action)
    {
        string[] events = action switch
        {
            "requeue" => ["JobRequeued"],
            "cancel" => ["JobCancelled", "JobCancellationRequested"],
            _ => ["JobDeleted"],
        };
        return [.. actor.Logs.Entries.Where(e => events.Contains(e.EventId.Name)).Select(e => ((JobId)e.Value("JobId")!, e.EventId.Name!))];
    }

    private static Task<TaggedJobsBatch> ActAsync(JobClient client, string action, string tag) => action switch
    {
        "requeue" => client.RequeueTaggedAsync(tag, null, Ct),
        "cancel" => client.CancelTaggedAsync(tag, null, Ct),
        "delete" => client.DeleteTaggedAsync(tag, null, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "No such action."),
    };

    /// <summary>
    /// Puts jobs with the tag in every state a client can reach without a worker, in a queue no worker drains (finished
    /// ones with a cancellation request recorded during their run), and jobs that the worker nodes will run in their
    /// queue: tagged ones that succeed, fail, hold their slot a while or create a job with the tag, and untagged ones that
    /// tag themselves.
    /// </summary>
    private static async Task SeedAsync(IJobStore store, IJobClient client, string tag)
    {
        var parked = Options(tag, _parkedQueue, maxAttempts: 3);
        for (var i = 0; i < 2; i++)
        {
            await client.ScheduleAsync(new TagRaceJob(tag, TagRaceStep.Succeed), TimeSpan.FromDays(1), parked, Ct);
            await client.EnqueueAsync(new TagRaceJob(tag, TagRaceStep.Succeed), parked, Ct);
        }

        var parent = await client.ScheduleAsync(new TagRaceJob(tag, TagRaceStep.Succeed), TimeSpan.FromDays(1), Options(null, _parkedQueue), Ct);
        await client.ContinueWithAsync(parent.JobId, new TagRaceJob(tag, TagRaceStep.Succeed), ContinuationCondition.OnSuccess, parked, Ct);

        await ClaimedAsync(store, client, parked);
        var failed = await ClaimedAsync(store, client, parked);
        (await store.EndRunAsync(failed.Id, failed.Token, "seeder", RunOutcome.Failed(_failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        foreach (var state in _finished)
        {
            for (var i = 0; i < 2; i++)
            {
                var (id, token) = await ClaimedAsync(store, client, parked);
                (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                var ended = state switch
                {
                    JobState.Succeeded => await store.EndRunAsync(id, token, "seeder", RunOutcome.Succeeded(), Ct),
                    JobState.DeadLettered => await store.EndRunAsync(id, token, "seeder", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct),
                    _ => await store.EndRunAsync(id, token, "seeder", RunOutcome.Cancelled(), Ct),
                };
                ended.Should().NotBeNull();
            }
        }

        TagRaceStep[] steps = [TagRaceStep.Succeed, TagRaceStep.Fail, TagRaceStep.Hold, TagRaceStep.Spawn];
        for (var i = 0; i < 24; i++)
        {
            var step = steps[i % steps.Length];
            await client.EnqueueAsync(new TagRaceJob(tag, step), Options(tag, maxAttempts: step == TagRaceStep.Fail && i % 8 == 1 ? 2 : 1), Ct);
            if (i % 4 == 0)
            {
                await client.EnqueueAsync(new TagRaceJob(tag, TagRaceStep.TagItself), Options(null), Ct);
            }
        }
    }

    /// <summary>Enqueues a parked job and claims it, so a run that never ends holds it.</summary>
    private static async Task<(JobId Id, string Token)> ClaimedAsync(IJobStore store, IJobClient client, EnqueueOptions options)
    {
        var id = (await client.EnqueueAsync(new TagRaceJob("unused", TagRaceStep.Succeed), options, Ct)).JobId;
        return (id, (await store.ClaimJobByIdAsync(id, "seeder", _lease, Ct)).Claimed!.LeaseToken);
    }

    private static BellhopBuilder Register(BellhopBuilder bellhop, TagRaceLedger ledger)
    {
        bellhop.Services.AddSingleton(ledger);
        return bellhop.AddJob<TagRaceJob, TagRaceJobHandler>();
    }

    private static Task<JobNode> StartWorkerAsync(IJobStore store, TagRaceLedger ledger) =>
        JobNode.StartAsync(store, client: false, configure: b => Register(b, ledger).AddWorker(o =>
        {
            o.Queues = [RaceQueue];
            o.Concurrency = 4;
        }));

    /// <summary>Moves each worker node's clock on a poll interval at a time until stopped, so no worker waits long for its next claim or cancellation check.</summary>
    private static Task PumpAsync(IReadOnlyList<JobNode> workers, CancellationToken stop) => Task.Run(
        async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var worker in workers)
                {
                    worker.Clock.Advance(worker.PollInterval);
                }

                await Task.Delay(1, CancellationToken.None);
            }
        },
        CancellationToken.None);

    /// <summary>
    /// Records each read of the tag's jobs, which is a bulk action's snapshot, and pauses for a moment before some of the
    /// action's steps, so the worker nodes change jobs between the snapshot and their steps.
    /// </summary>
    private sealed class ActionSteps(IJobStore inner, string tag, int seed) : ForwardingJobStore(inner)
    {
        // The action takes its steps one after another, so one generator serves them all.
        private readonly Random _random = new(seed);

        public ConcurrentQueue<IReadOnlyList<JobId>> Snapshots { get; } = new();

        public override async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
        {
            var read = await base.QueryAsync(index, value, page, ct);
            if (index == IJobIndex.TagIndex && value == tag)
            {
                Snapshots.Enqueue(read);
            }

            return read;
        }

        public override async Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
        {
            await PauseAsync();
            return await base.RequeueJobAsync(jobId, node, requiredState, ct);
        }

        public override async Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
        {
            await PauseAsync();
            return await base.CancelJobAsync(jobId, node, ct);
        }

        public override async Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
        {
            await PauseAsync();
            return await base.DeleteJobAsync(jobId, node, ct);
        }

        private async Task PauseAsync()
        {
            if (_random.Next(3) == 0)
            {
                await Task.Delay(1, CancellationToken.None);
            }
            else
            {
                await Task.Yield();
            }
        }
    }
}
