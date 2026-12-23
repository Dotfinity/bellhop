using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// An in-memory store whose clock the test sets, for deciding occurrences directly. It creates occurrences as a
/// trigger now does, and moves their jobs into any state through the store's own operations, as worker nodes would.
/// Each recurring job's occurrences enqueue PlainJobs into a queue named after it, so a claim of that queue takes the
/// recurring job's earliest enqueued job and no other.
/// </summary>
internal sealed class OccurrenceStore
{
    /// <summary>The node that creates occurrences, as recorded with the transitions a decision makes.</summary>
    public const string Trigger = "trigger";

    /// <summary>The worker node that claims and runs the occurrences' jobs.</summary>
    public const string Worker = "node-a";

    /// <summary>Long enough that no lease ends unless a test moves the clock past it on purpose.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromHours(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private readonly Dictionary<JobId, string> _tokens = [];

    public OccurrenceStore()
    {
        Clock = new ManualClock(ConformanceTime.Start);
        Memory = new InMemoryJobStore(Clock);
    }

    public ManualClock Clock { get; }

    public InMemoryJobStore Memory { get; }

    public IJobStore Store => Memory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An occurrence of <paramref name="name"/> whose job is a PlainJob with <paramref name="payload"/>, in the queue named after it.</summary>
    public static NewOccurrence Occurrence(string name, OverlapPolicy policy, int max = 1, string payload = "{}") =>
        new(name, new NewJob("PlainJob", payload, name), policy, max);

    /// <summary>
    /// Creates an occurrence as a trigger now does, first storing <paramref name="name"/> as an Active recurring job when
    /// it is not stored, since a waiting occurrence of a name that is not stored never starts.
    /// </summary>
    public async Task<OccurrenceDecision> CreateAsync(string name, OverlapPolicy policy, int max = 1, string payload = "{}")
    {
        await StoreRecurringAsync(name, policy, max);
        return await Store.CreateOccurrenceAsync(Occurrence(name, policy, max, payload), Trigger, Ct);
    }

    /// <summary>Stores <paramref name="name"/> as an Active runtime recurring job of PlainJob, unless it is stored.</summary>
    public async Task StoreRecurringAsync(string name, OverlapPolicy policy = OverlapPolicy.Skip, int max = 1) =>
        await Store.AddRecurringJobAsync(Recurring(name, policy, max), Ct);

    /// <summary>The stored recurring job with the name; null when there is none.</summary>
    public async Task<RecurringJobRecord?> RecurringAsync(string name) =>
        (await Store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name);

    /// <summary>An Active runtime recurring job of PlainJob, next due an hour after the store's now.</summary>
    public RecurringJobRecord Recurring(string name, OverlapPolicy policy = OverlapPolicy.Skip, int max = 1) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = policy,
        MaxQueuedOccurrences = policy == OverlapPolicy.Queue ? max : 1,
        NextRunAt = Clock.Now.AddHours(1),
    };

    /// <summary>Creates an occurrence that must start, and moves its job into <paramref name="state"/>.</summary>
    public async Task<JobId> StartedAsync(string name, OverlapPolicy policy, JobState state = JobState.Enqueued, int max = 1, string payload = "{}")
    {
        var decision = await CreateAsync(name, policy, max, payload);
        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"the test needs a started occurrence of {name}");
        var id = decision.Job!.Id;
        await MoveAsync(id, state);
        return id;
    }

    /// <summary>
    /// Moves an occurrence's job from where it is into <paramref name="state"/> through the store's operations: a claim,
    /// a run's end, a cancel, the Unroutable sweep, or a worker's heartbeat that brings an Unroutable job back. A failed
    /// job retries an hour later. Making a job Unroutable moves the clock on two minutes and marks every job enqueued
    /// for longer than a minute.
    /// </summary>
    public async Task MoveAsync(JobId id, JobState state)
    {
        var job = Memory.Job(id);
        switch (state)
        {
            case JobState.Enqueued when job.State == JobState.Unroutable:
                var heartbeat = new NodeHeartbeat(Worker, ["PlainJob"]);
                await Store.RecordHeartbeatAsync(heartbeat, Ct);
                (await Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().Contain(id);
                break;
            case JobState.Enqueued when job.State == JobState.Processing:
                (await Store.EndRunAsync(id, _tokens[id], Worker, RunOutcome.HandedBack, Ct)).Should().NotBeNull();
                break;
            case JobState.Enqueued:
                break;
            case JobState.Processing:
                await ClaimAsync(id);
                break;
            case JobState.Succeeded:
                await RunningAsync(id);
                (await Store.EndRunAsync(id, _tokens[id], Worker, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                break;
            case JobState.Failed:
                await RunningAsync(id);
                (await Store.EndRunAsync(id, _tokens[id], Worker, RunOutcome.Failed(_failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct))
                    .Should().NotBeNull();
                break;
            case JobState.DeadLettered:
                await RunningAsync(id);
                (await Store.EndRunAsync(id, _tokens[id], Worker, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct))
                    .Should().NotBeNull();
                break;
            case JobState.Cancelled when job.State == JobState.Processing:
                await Store.CancelJobAsync(id, "operator", Ct);
                (await Store.EndRunAsync(id, _tokens[id], Worker, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
                break;
            case JobState.Cancelled:
                await Store.CancelJobAsync(id, "operator", Ct);
                break;
            case JobState.Unroutable:
                if (job.State == JobState.Processing)
                {
                    await MoveAsync(id, JobState.Enqueued);
                }

                Clock.Now += TimeSpan.FromMinutes(2);
                (await Store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "sweeper", Ct))
                    .Select(j => j.Id).Should().Contain(id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "No occurrence's job reaches this state.");
        }

        Memory.Job(id).State.Should().Be(state);
    }

    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingAsync(string node = "node-b", int maxCount = 100) =>
        Store.StartWaitingOccurrencesAsync(maxCount, node, Ct);

    public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => Store.AllOccurrencesAsync(name, Ct);

    /// <summary>Every job the store holds, in the order it stored them.</summary>
    public Task<IReadOnlyList<JobInfo>> JobsAsync() => KeyHolders.AllJobsAsync(Memory);

    private async Task ClaimAsync(JobId id)
    {
        var queue = Memory.Job(id).Queue;
        var claimed = await Store.ClaimJobAsync(new JobClaim(Worker, [queue], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull($"job {id} is enqueued in {queue}");
        claimed!.Job.Id.Should().Be(id, $"the test claims the jobs of {queue} in the order they were enqueued");
        _tokens[id] = claimed.LeaseToken;
    }

    private async Task RunningAsync(JobId id)
    {
        if (Memory.Job(id).State != JobState.Processing)
        {
            await ClaimAsync(id);
        }
    }
}
