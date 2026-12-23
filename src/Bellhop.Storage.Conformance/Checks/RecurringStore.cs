using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store under the checks of recurring jobs' occurrences: it creates occurrences as a trigger now does, and moves their
/// jobs into any state through the store's own operations, as worker nodes would. Each recurring job's occurrences
/// enqueue PlainJobs into a queue named after it.
/// </summary>
internal sealed class RecurringStore(ConformanceStore conformance)
{
    /// <summary>The node that creates occurrences, as recorded with the transitions a decision makes.</summary>
    public const string Trigger = "trigger";

    /// <summary>The worker node that claims and runs the occurrences' jobs.</summary>
    public const string Worker = "node-a";

    public static readonly TimeSpan Lease = TimeSpan.FromHours(1);

    private readonly Dictionary<JobId, ClaimedJob> _claimed = [];

    public ConformanceStore Conformance => conformance;

    public IJobStore Store => conformance.Store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An occurrence of <paramref name="name"/> whose job is a PlainJob with <paramref name="payload"/>, in the queue named after it.</summary>
    public static NewOccurrence Occurrence(string name, OverlapPolicy policy, int max = 1, string payload = "{}", int maxAttempts = 3) =>
        new(name, new NewJob("PlainJob", payload, name, maxAttempts: maxAttempts), policy, max);

    /// <summary>An active runtime recurring job of PlainJob, due so far ahead that no check finds it due.</summary>
    public static RecurringJobRecord Definition(string name, OverlapPolicy policy = OverlapPolicy.Skip, int max = 1) =>
        RecurringTriggerChecks.Hourly(name, new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), policy, policy == OverlapPolicy.Queue ? max : 1);

    /// <summary>
    /// Creates an occurrence as a trigger now does, first storing <paramref name="name"/> as an active recurring job when
    /// it is not stored, since a waiting occurrence of a name that is not stored never starts.
    /// </summary>
    public async Task<OccurrenceDecision> CreateAsync(string name, OverlapPolicy policy, int max = 1, string payload = "{}", int maxAttempts = 3)
    {
        await Store.AddRecurringJobAsync(Definition(name, policy, max), Ct);
        return await TriggerAsync(Occurrence(name, policy, max, payload, maxAttempts));
    }

    /// <summary>
    /// Creates the occurrence, whether its recurring job is stored or not. Skips the running test on a store that keeps no
    /// occurrences.
    /// </summary>
    public async Task<OccurrenceDecision> TriggerAsync(NewOccurrence occurrence)
    {
        try
        {
            return await Store.CreateOccurrenceAsync(occurrence, Trigger, Ct);
        }
        catch (NotSupportedException)
        {
            Assert.Skip($"{Store.GetType().Name} keeps no occurrences, so the checks of their decisions and outcomes do not apply.");
            throw;
        }
    }

    /// <summary>Creates an occurrence that must start, and moves its job into <paramref name="state"/>.</summary>
    public async Task<JobId> StartedAsync(string name, OverlapPolicy policy, JobState state = JobState.Enqueued, int max = 1, string payload = "{}")
    {
        var decision = await CreateAsync(name, policy, max, payload);
        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "the check needs a started occurrence of {0}", name);
        await MoveAsync(decision.Job!.Id, state);
        return decision.Job.Id;
    }

    /// <summary>
    /// Moves an occurrence's job from where it is into <paramref name="state"/> through the store's operations: a claim,
    /// a run's end, a cancel, the Unroutable sweep, or a worker's heartbeat that brings an Unroutable job back. A failed
    /// job retries an hour later. Making a job Unroutable passes time (<see cref="PassUnroutableWaitAsync"/>), so times read
    /// before it are read again.
    /// </summary>
    public async Task MoveAsync(JobId id, JobState state)
    {
        var from = (await JobAsync(id)).State;
        switch (state)
        {
            case JobState.Enqueued when from == JobState.Unroutable:
                var heartbeat = new NodeHeartbeat(Worker, ["PlainJob"]);
                await Store.RecordHeartbeatAsync(heartbeat, Ct);
                (await Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().Contain(id);
                break;
            case JobState.Enqueued when from == JobState.Processing:
                (await Store.EndRunAsync(id, _claimed[id].LeaseToken, Worker, RunOutcome.HandedBack, Ct)).Should().NotBeNull();
                break;
            case JobState.Enqueued:
                break;
            case JobState.Cancelled:
                await Store.CancelJobAsync(id, "operator", Ct);
                if (from == JobState.Processing)
                {
                    (await Store.EndRunAsync(id, _claimed[id].LeaseToken, Worker, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
                }

                break;
            case JobState.Unroutable:
                await MoveAsync(id, JobState.Enqueued);
                await PassUnroutableWaitAsync();
                await MarkUnroutableAsync(id);
                break;
            default:
                await ConformanceJobs.EndRunAsync(Store, from == JobState.Processing ? _claimed[id] : await ClaimAsync(id), state, Worker);
                break;
        }

        (await JobAsync(id)).State.Should().Be(state);
    }

    /// <summary>Claims the enqueued job as <see cref="Worker"/>, and keeps the claim for the moves that end its run.</summary>
    public async Task<ClaimedJob> ClaimAsync(JobId id) =>
        _claimed[id] = await ConformanceJobs.ClaimByIdAsync(Store, id, Worker, Lease);

    /// <summary>
    /// Passes two minutes, which outlast both the minute a job waits before <see cref="MarkUnroutableAsync"/> marks it and
    /// the minute after which a silent node counts as gone.
    /// </summary>
    public Task PassUnroutableWaitAsync() => conformance.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);

    /// <summary>Marks every job that waited out <see cref="PassUnroutableWaitAsync"/>, <paramref name="id"/> among them, Unroutable.</summary>
    public async Task MarkUnroutableAsync(JobId id)
    {
        var minute = TimeSpan.FromMinutes(1);
        (await Store.MarkUnroutableJobsAsync(minute, minute, 100, "sweeper", Ct)).Select(j => j.Id).Should().Contain(id);
    }

    /// <summary>Makes the job's lease end and recovers it, which must leave it in <paramref name="state"/>.</summary>
    public async Task LoseLeaseAsync(JobId id, JobState state)
    {
        await conformance.ExpireLeaseAsync(id, Ct);
        (await Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle().Which.Should().Match<JobInfo>(j => j.Id == id && j.State == state);
    }

    /// <summary>Makes <paramref name="call"/>, and bounds the time it can have taken from the store's clock.</summary>
    public async Task<(T Result, StoreTimeWindow Window)> TimedAsync<T>(Func<Task<T>> call)
    {
        var before = await Store.GetUtcNowAsync(Ct);
        var result = await call();
        return (result, StoreTimeWindow.Between(before, await Store.GetUtcNowAsync(Ct), conformance.ClockStepBack));
    }

    public Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingAsync(string node = "node-b", int maxCount = 100) =>
        Store.StartWaitingOccurrencesAsync(maxCount, node, Ct);

    /// <summary>The recurring job's occurrences, in the order they were created.</summary>
    public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => Store.AllOccurrencesAsync(name, Ct);

    public async Task<RecurringJobRecord> RecurringAsync(string name) => (await Store.GetRecurringJobAsync(name, Ct))!;

    public Task<RecurringJobOutcome?> LastOutcomeAsync(string name) => Store.LastOutcomeAsync(name, Ct);

    public async Task<JobInfo> JobAsync(JobId id) => (await Store.GetJobAsync(id, Ct))!;

    /// <summary>The job's history, oldest transition first.</summary>
    public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) => (await Store.GetJobHistoryAsync(id, Ct))!;

    /// <summary>Every job the store holds, in the order they were created.</summary>
    public Task<IReadOnlyList<JobInfo>> JobsAsync() => conformance.ReadAllJobsAsync(Ct);

    /// <summary>How many jobs the occurrences of <paramref name="name"/> enqueued.</summary>
    public async Task<int> JobCountAsync(string name) => (await JobsAsync()).Count(j => j.Queue == name);
}
