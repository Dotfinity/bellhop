using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Puts finished jobs into the in-memory store through its own operations, as a worker would leave them: a dead letter
/// at its last attempt, a succeeded job and a job cancelled while it ran, each with a cancellation request recorded
/// during its last run unless asked otherwise. Every call takes its times from the store's clock.
/// </summary>
internal static class DeadLetters
{
    /// <summary>The node that ran the attempts.</summary>
    public const string Node = "node-a";

    /// <summary>A PlainJob's payload, which a worker can read.</summary>
    public const string PlainPayload = "{\"To\":\"p1\",\"Count\":1}";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    public static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a job, takes it to its last attempt and dead-letters it there. The queue must hold no other enqueued job
    /// of that name, so the claim takes this one.
    /// </summary>
    /// <param name="attempts">The job's max attempts, and the attempt it is dead-lettered at.</param>
    /// <param name="requested">True records a cancellation request during the last run.</param>
    public static async Task<JobId> CreateAsync(
        InMemoryJobStore store,
        string name = "PlainJob",
        string queue = "default",
        string? key = null,
        int attempts = 5,
        bool requested = true,
        string payload = PlainPayload,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        var job = new NewJob(name, payload, queue, maxAttempts: attempts, uniqueKey: key);
        var (id, token) = await ClaimedAsync(store, job, attempts - 1, parameters);
        if (requested)
        {
            (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
        }

        (await store.EndRunAsync(id, token, Node, RunOutcome.Failed(Failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        var stored = store.Job(id);
        (stored.State, stored.Attempt, stored.CancellationRequested).Should().Be((JobState.DeadLettered, attempts, requested));
        return id;
    }

    /// <summary>Creates a job and runs it once to Succeeded.</summary>
    public static async Task<JobId> SucceededAsync(InMemoryJobStore store, NewJob? job = null, bool requested = true)
    {
        var (id, token) = await ClaimedAsync(store, job ?? Plain());
        if (requested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        (await store.EndRunAsync(id, token, Node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (store.Job(id).State, store.Job(id).CancellationRequested).Should().Be((JobState.Succeeded, requested));
        return id;
    }

    /// <summary>Creates a job whose cancellation is requested while it runs, and ends the run as cancelled.</summary>
    public static async Task<JobId> CancelledWhileProcessingAsync(InMemoryJobStore store, NewJob? job = null)
    {
        var (id, token) = await ClaimedAsync(store, job ?? Plain());
        await store.CancelJobAsync(id, "operator", Ct);
        (await store.EndRunAsync(id, token, Node, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
        (store.Job(id).State, store.Job(id).CancellationRequested).Should().Be((JobState.Cancelled, true));
        return id;
    }

    /// <summary>A finished job in <paramref name="state"/>, with a cancellation request recorded during its last run.</summary>
    public static Task<JobId> FinishedAsync(InMemoryJobStore store, JobState state, NewJob? job = null) => state switch
    {
        JobState.Succeeded => SucceededAsync(store, job),
        JobState.Cancelled => CancelledWhileProcessingAsync(store, job),
        JobState.DeadLettered => job is null
            ? CreateAsync(store)
            : CreateAsync(store, job.Name, job.Queue, job.UniqueKey, payload: job.Payload),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not a finished state."),
    };

    /// <summary>
    /// Stores the job as enqueued after <paramref name="earlierAttempts"/> attempts and claims it, so it is Processing
    /// under <see cref="Node"/>'s lease. The queue must hold no other enqueued job of that name.
    /// </summary>
    public static async Task<(JobId Id, string LeaseToken)> ClaimedAsync(
        InMemoryJobStore store, NewJob job, int earlierAttempts = 0, IReadOnlyDictionary<string, string>? parameters = null)
    {
        var id = store.InsertForTest(job, JobState.Enqueued, attempt: earlierAttempts, parameters: parameters);
        var claimed = await store.ClaimJobAsync(new JobClaim(Node, [job.Queue], [job.Name], Lease), Ct);
        claimed!.Job.Id.Should().Be(id, "the job is the only one of its name waiting in its queue");
        return (id, claimed.LeaseToken);
    }

    public static NewJob Plain(string? key = null) => new("PlainJob", PlainPayload, "default", uniqueKey: key);
}
