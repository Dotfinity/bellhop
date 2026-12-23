using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Puts a job holding a unique key into a state through the store's own operations, as nodes would, and reads every job
/// the in-memory store holds. Only Awaiting is written directly: nothing creates an awaiting job yet.
/// </summary>
internal static class KeyHolders
{
    /// <summary>The queue holders are created in, so a claim of it takes the holder and no job a test created.</summary>
    public const string Queue = "holders";

    /// <summary>The payload every holder is created with, so a test can show a later call left it unchanged.</summary>
    public const string Payload = "{\"To\":\"p1\",\"Count\":1}";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    public static TheoryData<JobState> ActiveStates =>
        new(JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    public static TheoryData<JobState> ActiveStatesButScheduled =>
        new(JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a PlainJob holding <paramref name="key"/> and moves it into <paramref name="state"/>. A scheduled holder is
    /// due a day after the store's time, a failed one retries an hour after its failure.
    /// </summary>
    /// <param name="clock">The store's clock; an Unroutable holder moves it on by two minutes.</param>
    public static async Task<JobId> CreateAsync(InMemoryJobStore store, ManualClock clock, JobState state, string key)
    {
        if (state == JobState.Awaiting)
        {
            return store.InsertForTest(Holder(key), JobState.Awaiting);
        }

        var scheduledAt = state == JobState.Scheduled ? clock.Now.AddDays(1) : (DateTimeOffset?)null;
        var id = (await store.CreateJobAsync(Holder(key, scheduledAt), "client", Ct)).JobId;
        switch (state)
        {
            case JobState.Scheduled or JobState.Enqueued:
                break;
            case JobState.Cancelled:
                await store.CancelJobAsync(id, "operator", Ct);
                break;
            case JobState.Unroutable:
                clock.Now += TimeSpan.FromMinutes(2);
                (await store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "node-a", Ct))
                    .Select(job => job.Id).Should().Contain(id);
                break;
            default:
                var claimed = await store.ClaimJobAsync(new JobClaim("node-a", [Queue], ["PlainJob"], Lease), Ct);
                claimed!.Job.Id.Should().Be(id, "the holder is the only job in its queue");
                await EndRunAsync(store, id, claimed.LeaseToken, state);
                break;
        }

        store.Job(id).State.Should().Be(state);
        return id;
    }

    /// <summary>Every job the in-memory store holds, in the order it stored them.</summary>
    public static async Task<IReadOnlyList<JobInfo>> AllJobsAsync(IJobStore store)
    {
        var jobs = new List<JobInfo>();
        while (await store.GetJobAsync(Payloads.NthId(jobs.Count + 1), Ct) is { } job)
        {
            jobs.Add(job);
        }

        return jobs;
    }

    /// <summary>Whether a job in the state holds its unique key.</summary>
    public static bool IsActive(JobState state) =>
        state is JobState.Scheduled or JobState.Enqueued or JobState.Processing or JobState.Awaiting or JobState.Failed or JobState.Unroutable;

    private static NewJob Holder(string key, DateTimeOffset? scheduledAt = null) =>
        new("PlainJob", Payload, Queue, scheduledAt: scheduledAt, uniqueKey: key);

    private static async Task EndRunAsync(InMemoryJobStore store, JobId id, string token, JobState state)
    {
        var failure = new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()");
        var ended = state switch
        {
            JobState.Processing => true,
            JobState.Succeeded => await store.EndRunAsync(id, token, "node-a", RunOutcome.Succeeded(), Ct) is not null,
            JobState.Failed => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct) is not null,
            JobState.DeadLettered => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(failure, null, JobTransitionReason.AttemptsExhausted), Ct) is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
        };
        ended.Should().BeTrue();
    }
}
