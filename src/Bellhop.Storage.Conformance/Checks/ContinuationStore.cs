using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store under the continuation checks of <see cref="ContinuationStoreChecks"/>, which run the same on every store.
/// Jobs are put into their states through the store's own operations; what no call can do by itself is written through
/// the <see cref="ConformanceStore"/>: the Unroutable state, a lease that has ended, and a finished job old enough for
/// retention. The view owns the <see cref="ConformanceStore"/> and disposes it.
/// </summary>
internal sealed class ContinuationStore(ConformanceStore conformance) : IAsyncDisposable
{
    /// <summary>The queue the parents are created in.</summary>
    public const string ParentQueue = "parents";

    /// <summary>The queue the continuations and chain steps are created in, which no parent uses.</summary>
    public const string ChildQueue = "continuations";

    public const string Name = "PlainJob";

    public const string Payload = "{\"To\":\"p1\",\"Count\":1}";

    /// <summary>The node every creation is recorded under.</summary>
    public const string Client = "client";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    public static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    /// <summary>The store under test, for what a check needs beyond the view.</summary>
    public ConformanceStore Conformance => conformance;

    public IJobStore Store => conformance.Store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A parent, in <see cref="ParentQueue"/>.</summary>
    public static NewJob Parent(int maxAttempts = 5, TimeSpan? delay = null, JobId? parentId = null, string? uniqueKey = null) =>
        new(Name, Payload, ParentQueue, delay: delay, parentId: parentId, maxAttempts: maxAttempts, uniqueKey: uniqueKey);

    /// <summary>A continuation of <paramref name="parentId"/>, or a chain step when it is null, in <see cref="ChildQueue"/>.</summary>
    public static NewJob Child(
        JobId? parentId = null, string? uniqueKey = null, DuplicatePolicy policy = DuplicatePolicy.Ignore, int maxAttempts = 5) =>
        new(Name, Payload, ChildQueue, parentId: parentId, maxAttempts: maxAttempts, uniqueKey: uniqueKey, duplicatePolicy: policy);

    /// <summary>The claim a worker draining <see cref="ChildQueue"/> makes.</summary>
    public static JobClaim ChildClaim(string node = "node-b") => new(node, [ChildQueue], [Name], Lease);

    /// <summary>Writes the job straight into <see cref="JobState.Unroutable"/>, which no single call ends in.</summary>
    public async Task<JobId> InsertUnroutableAsync(NewJob job)
    {
        var id = (await Store.CreateJobAsync(job, Client, Ct)).JobId;
        await conformance.SetJobStateAsync(id, JobState.Unroutable, Ct);
        return id;
    }

    /// <summary>Makes the lease of the processing job end before the store's current time, so recovery takes it back.</summary>
    public Task ExpireLeaseAsync(JobId id) => conformance.ExpireLeaseAsync(id, Ct);

    /// <summary>
    /// Makes the finished job's latest transition at least <paramref name="age"/> old by the store's clock. A store may
    /// age other jobs with it; the checks rely only on this one.
    /// </summary>
    public Task AgeAsync(JobId id, TimeSpan age) => conformance.AgeAsync(id, age, Ct);

    /// <summary>
    /// Moves the enqueued job, which must be the only enqueued job in the store, to <see cref="JobState.Unroutable"/>
    /// through MarkUnroutableJobsAsync, as the node "sweeper", by making it older than UnroutableAfter.
    /// </summary>
    public async Task MakeUnroutableAsync(JobId id)
    {
        // Two minutes outlast both the minute the job may wait and the minute after which a silent node counts as gone, so
        // no live node lists its name.
        await conformance.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);
        var minute = TimeSpan.FromMinutes(1);
        var marked = await Store.MarkUnroutableJobsAsync(minute, minute, 100, "sweeper", Ct);
        marked.Select(job => job.Id).Should().Equal([id], "job {0} is the only enqueued job", id);
    }

    /// <summary>Moves the store's time on by <paramref name="time"/> for every job it holds, as if that much time had passed.</summary>
    public Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    /// <summary>
    /// Every job of the default namespace, in the order they were created, read from the store's own data rather than
    /// through a query.
    /// </summary>
    public Task<IReadOnlyList<JobInfo>> AllJobsAsync() => conformance.ReadAllJobsAsync(Ct);

    public ValueTask DisposeAsync() => conformance.DisposeAsync();

    /// <summary>
    /// Creates a parent in <see cref="ParentQueue"/> and moves it into <paramref name="state"/>: a scheduled one is due a
    /// day later, a failed one retries an hour after its failure, an awaiting one is an OnSuccess continuation of an
    /// enqueued job, and a processing one is held under a lease of <see cref="Lease"/>.
    /// </summary>
    public async Task<JobId> CreateAsync(JobState state, int maxAttempts = 5, string? uniqueKey = null)
    {
        JobId id;
        switch (state)
        {
            case JobState.Unroutable:
                id = await InsertUnroutableAsync(Parent(maxAttempts, uniqueKey: uniqueKey));
                break;
            case JobState.Awaiting:
                var above = (await Store.CreateJobAsync(Parent(), Client, Ct)).JobId;
                var continuation = await Store.CreateContinuationAsync(
                    Parent(maxAttempts, parentId: above, uniqueKey: uniqueKey), ContinuationCondition.OnSuccess, Client, Ct);
                id = continuation!.JobId;
                break;
            case JobState.Scheduled or JobState.Enqueued or JobState.Cancelled:
                var delay = state == JobState.Scheduled ? TimeSpan.FromDays(1) : (TimeSpan?)null;
                id = (await Store.CreateJobAsync(Parent(maxAttempts, delay, uniqueKey: uniqueKey), Client, Ct)).JobId;
                if (state == JobState.Cancelled)
                {
                    (await Store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                }

                break;
            default:
                var (processing, claimed) = await ProcessingAsync(state == JobState.DeadLettered ? 1 : maxAttempts, uniqueKey);
                id = processing;
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await Store.MarkJobSucceededAsync(id, claimed.LeaseToken, "runner", null, Ct) is not null,
                    JobState.Failed => await Store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "runner", Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct) is not null,
                    JobState.DeadLettered => await Store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "runner", Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await JobAsync(id)).State.Should().Be(state);
        return id;
    }

    /// <summary>Creates an enqueued parent and claims it, so it is processing under the returned claim.</summary>
    public async Task<(JobId Id, ClaimedJob Claim)> ProcessingAsync(int maxAttempts = 5, string? uniqueKey = null)
    {
        var id = (await Store.CreateJobAsync(Parent(maxAttempts, uniqueKey: uniqueKey), Client, Ct)).JobId;
        return (id, await ClaimAsync(id));
    }

    /// <summary>Claims an enqueued job by its id, as the node "runner".</summary>
    public async Task<ClaimedJob> ClaimAsync(JobId id)
    {
        var claimed = (await Store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed;
        claimed.Should().NotBeNull("job {0} is enqueued", id);
        return claimed!;
    }

    /// <summary>Adds a continuation of <paramref name="parentId"/> through the store, as the client node.</summary>
    public Task<JobCreation?> AddAsync(
        JobId parentId, ContinuationCondition condition, string? uniqueKey = null, DuplicatePolicy policy = DuplicatePolicy.Ignore) =>
        Store.CreateContinuationAsync(Child(parentId, uniqueKey, policy), condition, Client, Ct);

    /// <summary>Adds a continuation that the parent's state leaves awaiting, and returns its id.</summary>
    public async Task<JobId> AddAwaitingAsync(JobId parentId, ContinuationCondition condition)
    {
        var creation = await AddAsync(parentId, condition);
        creation.Should().NotBeNull("the parent {0} is stored", parentId);
        (creation!.Outcome, creation.State).Should().Be((JobCreationOutcome.Created, (JobState?)JobState.Awaiting));
        return creation.JobId;
    }

    public async Task<JobInfo> JobAsync(JobId id) =>
        await Store.GetJobAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no job {id}.");

    public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) =>
        await Store.GetJobHistoryAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no job {id}.");

    /// <summary>The ids of every job the store holds, read through the jobs list.</summary>
    public async Task<IReadOnlyList<JobId>> AllIdsAsync()
    {
        var ids = new List<JobId>();
        JobId? after = null;
        while (true)
        {
            var page = await Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize, after), Ct);
            ids.AddRange(page.Select(j => j.Id));
            if (page.Count < JobIndexPage.MaxSize)
            {
                return ids;
            }

            after = page[^1].Id;
        }
    }
}
