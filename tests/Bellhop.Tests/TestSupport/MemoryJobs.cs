using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Puts a job into a state on the in-memory store through the store's own operations, as nodes would. Only Awaiting is
/// written directly, as a job that awaits no parent, so no parent's outcome moves it.
/// </summary>
internal static class MemoryJobs
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    public static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a PlainJob in a queue no other job uses and moves it into <paramref name="state"/>. A scheduled job is
    /// due a day later, a failed one retries an hour after its failure. Unroutable moves the store's clock on past
    /// UnroutableAfter with <paramref name="advance"/>; every PlainJob is listed by a live node then, so only this
    /// job, an "Orphan", is parked.
    /// </summary>
    public static async Task<JobId> InStateAsync(InMemoryJobStore memory, JobState state, Action<TimeSpan> advance)
    {
        IJobStore store = memory;
        var queue = $"q-{Guid.NewGuid():N}";
        if (state == JobState.Awaiting)
        {
            return memory.InsertForTest(new NewJob("PlainJob", "{}", queue), JobState.Awaiting);
        }

        var name = state == JobState.Unroutable ? "Orphan" : "PlainJob";
        var delay = state == JobState.Scheduled ? TimeSpan.FromDays(1) : (TimeSpan?)null;
        var maxAttempts = state == JobState.DeadLettered ? 1 : 5;
        var id = (await store.CreateJobAsync(new NewJob(name, "{}", queue, delay: delay, maxAttempts: maxAttempts), "client", Ct)).JobId;
        switch (state)
        {
            case JobState.Scheduled or JobState.Enqueued:
                break;
            case JobState.Cancelled:
                (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                break;
            case JobState.Unroutable:
                advance(_fiveMinutes + TimeSpan.FromTicks(1));
                await store.RecordHeartbeatAsync(new NodeHeartbeat("lister", ["PlainJob"]), Ct);
                (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 100, "sweeper", Ct)).Select(j => j.Id).Should().Equal(id);
                break;
            default:
                var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", [queue], ["PlainJob"], Lease), Ct))!;
                claimed.Job.Id.Should().Be(id);
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, Ct) is not null,
                    JobState.Failed => await store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "node-a", Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct) is not null,
                    JobState.DeadLettered => await store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "node-a", Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }

    /// <summary>How many jobs the store holds in each state, every state present, read job by job.</summary>
    public static Dictionary<JobState, long> CountByState(InMemoryJobStore memory)
    {
        var counts = Enum.GetValues<JobState>().ToDictionary(s => s, _ => 0L);
        foreach (var job in memory.ListJobs())
        {
            counts[job.State]++;
        }

        return counts;
    }
}
