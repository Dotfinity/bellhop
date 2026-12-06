using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store under the jobs-list checks of <see cref="QueryJobsChecks"/>, which run the same on every store. Jobs are put
/// into their states through the store's own operations; each store writes only what none of them sets: the creation
/// time a check asks for, and the Unroutable and Awaiting states, which no single call ends in.
/// </summary>
internal abstract class QueryStore : IAsyncDisposable
{
    public const string Payload = "{\"To\":\"p1\"}";

    public const string Node = "node-a";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    public abstract IJobStore Store { get; }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a job created at <paramref name="createdAt"/> (<see cref="ConformanceTime.Start"/> when null) and moves it into
    /// <paramref name="state"/>. A scheduled job is due a day later and a failed one retries an hour after its failure;
    /// a succeeded or failed one stores <paramref name="parameters"/> with its run.
    /// </summary>
    public async Task<JobId> CreateAsync(
        JobState state = JobState.Enqueued,
        DateTimeOffset? createdAt = null,
        string name = "PlainJob",
        string queue = "default",
        JobId? parentId = null,
        string? traceParent = null,
        string? traceState = null,
        IReadOnlyDictionary<string, string>? parameters = null,
        string? uniqueKey = null)
    {
        var at = createdAt ?? ConformanceTime.Start;
        var job = new NewJob(
            name,
            Payload,
            queue,
            delay: state == JobState.Scheduled ? TimeSpan.FromDays(1) : null,
            parentId: parentId,
            traceParent: traceParent,
            traceState: traceState,
            maxAttempts: state == JobState.DeadLettered ? 1 : 5,
            uniqueKey: uniqueKey);
        if (state is JobState.Unroutable or JobState.Awaiting)
        {
            var inserted = await InsertAsync(job, state, at);
            (await Store.GetJobAsync(inserted, Ct))!.State.Should().Be(state);
            return inserted;
        }

        var id = await CreateAtAsync(job, at);
        switch (state)
        {
            case JobState.Scheduled or JobState.Enqueued:
                break;
            case JobState.Cancelled:
                (await Store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                break;
            default:
                var claimed = (await Store.ClaimJobByIdAsync(id, Node, Lease, Ct)).Claimed!;
                claimed.Should().NotBeNull("the job is enqueued");
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await Store.MarkJobSucceededAsync(id, claimed.LeaseToken, Node, parameters, Ct) is not null,
                    JobState.Failed => await Store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, Node, _failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, parameters, Ct) is not null,
                    JobState.DeadLettered => await Store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, Node, _failure, null, JobTransitionReason.AttemptsExhausted, parameters, Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await Store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }

    /// <summary>Every job the store holds, read from the store's own data rather than through a query.</summary>
    public abstract Task<IReadOnlyList<JobInfo>> AllJobsAsync();

    /// <summary>Lets <paramref name="time"/> of the store's time pass, as <see cref="ConformanceStore.PassTimeAsync"/> does.</summary>
    public abstract Task PassTimeAsync(TimeSpan time);

    public abstract ValueTask DisposeAsync();

    /// <summary>Creates the job through the store, as created at <paramref name="createdAt"/>.</summary>
    protected abstract Task<JobId> CreateAtAsync(NewJob job, DateTimeOffset createdAt);

    /// <summary>Writes the job straight into <paramref name="state"/>, as created at <paramref name="createdAt"/>.</summary>
    protected abstract Task<JobId> InsertAsync(NewJob job, JobState state, DateTimeOffset createdAt);
}
