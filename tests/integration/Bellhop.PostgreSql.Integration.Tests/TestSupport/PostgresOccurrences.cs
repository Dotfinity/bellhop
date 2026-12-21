using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store driven as the core's occurrence tests drive the in-memory one: it creates occurrences as a
/// trigger now does, and moves their jobs into any state through the store's own operations, as worker nodes would.
/// Each recurring job's occurrences enqueue PlainJobs into a queue named after it, so a claim of that queue takes the
/// recurring job's earliest enqueued job and no other. Times are the database's own.
/// </summary>
internal sealed class PostgresOccurrences(TestDatabase db, PostgreSqlJobStore store)
{
    /// <summary>The node that creates occurrences, as recorded with the transitions a decision makes.</summary>
    public const string Trigger = "trigger";

    /// <summary>The worker node that claims and runs the occurrences' jobs.</summary>
    public const string Worker = "node-a";

    /// <summary>Long enough that no lease ends unless a test moves it back on purpose.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromHours(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private readonly Dictionary<JobId, string> _tokens = [];

    public TestDatabase Db => db;

    public PostgreSqlJobStore Store => store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An occurrence of <paramref name="name"/> whose job is a PlainJob with <paramref name="payload"/>, in the queue named after it.</summary>
    public static NewOccurrence Occurrence(string name, OverlapPolicy policy, int max = 1, string payload = "{}") =>
        new(name, new NewJob("PlainJob", payload, name), policy, max);

    /// <summary>An Active runtime recurring job of PlainJob, next due far in the future, so no trigger finds it due.</summary>
    public static RecurringJobRecord Recurring(string name, OverlapPolicy policy = OverlapPolicy.Skip, int max = 1) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = policy,
        MaxQueuedOccurrences = policy == OverlapPolicy.Queue ? max : 1,
        NextRunAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    /// <summary>
    /// Creates an occurrence as a trigger now does, first storing <paramref name="name"/> as an Active recurring job when
    /// it is not stored, since a waiting occurrence of a name that is not stored never starts.
    /// </summary>
    public async Task<OccurrenceDecision> CreateAsync(string name, OverlapPolicy policy, int max = 1, string payload = "{}")
    {
        await StoreRecurringAsync(name, policy, max);
        return await store.CreateOccurrenceAsync(Occurrence(name, policy, max, payload), Trigger, Ct);
    }

    /// <summary>Stores <paramref name="name"/> as an Active runtime recurring job of PlainJob, unless it is stored.</summary>
    public async Task StoreRecurringAsync(string name, OverlapPolicy policy = OverlapPolicy.Skip, int max = 1) =>
        await store.AddRecurringJobAsync(Recurring(name, policy, max), Ct);

    /// <summary>The stored recurring job with the name; null when there is none.</summary>
    public async Task<RecurringJobRecord?> RecurringAsync(string name) =>
        (await store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name);

    /// <summary>Creates an occurrence that must start, and moves its job into <paramref name="state"/>.</summary>
    public async Task<JobId> StartedAsync(string name, OverlapPolicy policy, JobState state = JobState.Enqueued, int max = 1, string payload = "{}")
    {
        var decision = await CreateAsync(name, policy, max, payload);
        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"the test needs a started occurrence of {name}");
        var id = decision.Job!.Id;
        await MoveAsync(id, state);
        return id;
    }

    public async Task<JobInfo> JobAsync(JobId id) => (await store.GetJobAsync(id, Ct))!;

    /// <summary>
    /// Moves an occurrence's job from where it is into <paramref name="state"/> through the store's operations: a claim,
    /// a run's end, a cancel, the Unroutable sweep, or a worker's heartbeat that brings an Unroutable job back. A failed
    /// job retries an hour later.
    /// </summary>
    public async Task MoveAsync(JobId id, JobState state)
    {
        var job = await JobAsync(id);
        switch (state)
        {
            case JobState.Enqueued when job.State == JobState.Unroutable:
                var heartbeat = new NodeHeartbeat(Worker, ["PlainJob"]);
                await store.RecordHeartbeatAsync(heartbeat, Ct);
                (await store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().Contain(id);
                break;
            case JobState.Enqueued when job.State == JobState.Processing:
                (await store.ReleaseJobAsync(id, _tokens[id], Worker, Ct)).Should().BeTrue();
                break;
            case JobState.Enqueued:
                break;
            case JobState.Processing:
                await ClaimAsync(id);
                break;
            case JobState.Succeeded:
                await RunningAsync(id);
                (await store.MarkJobSucceededAsync(id, _tokens[id], Worker, null, null, Ct)).Should().NotBeNull();
                break;
            case JobState.Failed:
                await RunningAsync(id);
                (await store.MarkJobFailedAsync(id, _tokens[id], Worker, _failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct))
                    .Should().NotBeNull();
                break;
            case JobState.DeadLettered:
                await RunningAsync(id);
                (await store.MarkJobFailedAsync(id, _tokens[id], Worker, _failure, null, JobTransitionReason.AttemptsExhausted, null, Ct))
                    .Should().NotBeNull();
                break;
            case JobState.Cancelled when job.State == JobState.Processing:
                await store.CancelJobAsync(id, "operator", Ct);
                (await store.MarkJobCancelledAsync(id, _tokens[id], Worker, null, null, Ct)).Should().NotBeNull();
                break;
            case JobState.Cancelled:
                await store.CancelJobAsync(id, "operator", Ct);
                break;
            case JobState.Unroutable:
                if (job.State == JobState.Processing)
                {
                    await MoveAsync(id, JobState.Enqueued);
                }

                await PostgresJobs.MakeUnroutableAsync(db, store, id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "No occurrence's job reaches this state.");
        }

        (await JobAsync(id)).State.Should().Be(state);
    }

    /// <summary>Claims the job, which must be the earliest enqueued in its queue, and keeps its lease token.</summary>
    public async Task<string> ClaimAsync(JobId id)
    {
        var queue = (await JobAsync(id)).Queue;
        var claimed = await store.ClaimJobAsync(new JobClaim(Worker, [queue], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull($"job {id} is enqueued in {queue}");
        claimed!.Job.Id.Should().Be(id, $"the test claims the jobs of {queue} in the order they were enqueued");
        _tokens[id] = claimed.LeaseToken;
        return claimed.LeaseToken;
    }

    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingAsync(string node = "node-b", int maxCount = 100) =>
        store.StartWaitingOccurrencesAsync(maxCount, node, Ct);

    public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => store.GetOccurrencesAsync(name, Ct);

    /// <summary>Every job the store holds, in the order it stored them.</summary>
    public Task<IReadOnlyList<JobInfo>> JobsAsync() => PostgresJobs.AllAsync(db, store);

    /// <summary>The job's history, oldest transition first.</summary>
    public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) => (await store.GetJobHistoryAsync(id, Ct))!;

    private async Task RunningAsync(JobId id)
    {
        if ((await JobAsync(id)).State != JobState.Processing)
        {
            await ClaimAsync(id);
        }
    }
}
