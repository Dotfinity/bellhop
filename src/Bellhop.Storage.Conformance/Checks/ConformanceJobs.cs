using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>The job steps many checks share: the failure a run fails with, a claim by id, and the end of a claimed run.</summary>
internal static class ConformanceJobs
{
    /// <summary>The failure every check fails a run with.</summary>
    public static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Claims the enqueued job by its id as <paramref name="node"/>; the claim must succeed.</summary>
    public static async Task<ClaimedJob> ClaimByIdAsync(IJobStore store, JobId id, string node, TimeSpan lease)
    {
        var claimed = (await store.ClaimJobByIdAsync(id, node, lease, Ct)).Claimed;
        claimed.Should().NotBeNull("job {0} is enqueued", id);
        return claimed!;
    }

    /// <summary>
    /// Ends the claimed run as <paramref name="node"/> so that the job is in <paramref name="state"/>: Processing leaves it
    /// running, Failed fails it with a retry an hour later, and DeadLettered fails it with its attempts exhausted. A run
    /// that ends stores <paramref name="parameters"/> with it.
    /// </summary>
    public static async Task EndRunAsync(
        IJobStore store, ClaimedJob claimed, JobState state, string node, IReadOnlyDictionary<string, string>? parameters = null)
    {
        var (id, token) = (claimed.Job.Id, claimed.LeaseToken);
        var ended = state switch
        {
            JobState.Processing => true,
            JobState.Succeeded => await store.MarkJobSucceededAsync(id, token, node, parameters, null, Ct) is not null,
            JobState.Failed => await store.MarkJobFailedAsync(
                id, token, node, Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, parameters, Ct) is not null,
            JobState.DeadLettered => await store.MarkJobFailedAsync(
                id, token, node, Failure, null, JobTransitionReason.AttemptsExhausted, parameters, Ct) is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
        };
        ended.Should().BeTrue("the run of job {0} is held under its lease", id);
    }
}
