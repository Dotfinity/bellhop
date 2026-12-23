using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Puts a job with tags into any state on the in-memory store through the store's own operations, as nodes would: a
/// scheduled one is due a day later, a failed one retries an hour later, a processing one is held under an hour's lease.
/// Awaiting and Unroutable, which no single operation ends in, are set directly on an enqueued job.
/// </summary>
internal static class TaggedJobs
{
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a PlainJob with <paramref name="tags"/> in <paramref name="state"/>, holding <paramref name="uniqueKey"/> when given.</summary>
    public static async Task<JobId> InStateAsync(InMemoryJobStore memory, JobState state, IReadOnlyList<string> tags, string? uniqueKey = null)
    {
        IJobStore store = memory;
        var job = new NewJob(
            "PlainJob",
            "{}",
            "tagged",
            delay: state == JobState.Scheduled ? TimeSpan.FromDays(1) : null,
            maxAttempts: state == JobState.DeadLettered ? 1 : 5,
            uniqueKey: uniqueKey,
            tags: tags);
        var id = (await store.CreateJobAsync(job, "client", Ct)).JobId;
        switch (state)
        {
            case JobState.Scheduled or JobState.Enqueued:
                break;
            case JobState.Awaiting or JobState.Unroutable:
                memory.SetStateForTest(id, state).Should().BeTrue();
                break;
            case JobState.Cancelled:
                (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                break;
            default:
                var token = (await store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromHours(1), Ct)).Claimed!.LeaseToken;
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await store.EndRunAsync(id, token, "node-a", RunOutcome.Succeeded(), Ct) is not null,
                    JobState.Failed => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(_failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct) is not null,
                    JobState.DeadLettered => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }

    /// <summary>One job with <paramref name="tag"/> in every state, by state.</summary>
    public static async Task<Dictionary<JobState, JobId>> OneInEveryStateAsync(InMemoryJobStore memory, string tag)
    {
        var jobs = new Dictionary<JobState, JobId>();
        foreach (var state in Enum.GetValues<JobState>())
        {
            jobs[state] = await InStateAsync(memory, state, [tag]);
        }

        return jobs;
    }
}
