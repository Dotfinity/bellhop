using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The optional capabilities, checked the same way on every store: what a store that reports
/// <see cref="StoreCapabilities.TransactionalEnqueue"/> or <see cref="StoreCapabilities.PushNotifications"/> does with
/// them, and what one that does not does instead.
/// </summary>
internal static class CapabilityChecks
{
    public const string Queue = "capabilities";

    public const string Name = "PlainJob";

    public const string Key = "order-7";

    private static JobClaim Claim => new("worker", [Queue], [Name], TimeSpan.FromMinutes(10));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NewJob Job(string? uniqueKey = null) => new(Name, "{}", Queue, uniqueKey: uniqueKey);

    /// <summary>
    /// A job created in a transaction is neither read nor claimed while the transaction is open, and exists with its history
    /// once it commits.
    /// </summary>
    public static async Task AJobCreatedInATransaction_ExistsOnlyOnceTheTransactionCommitsAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        JobCreation creation;
        await using (var transaction = await conformance.BeginTransactionAsync(Ct))
        {
            creation = await store.CreateJobAsync(Job(), transaction, "client", Ct);

            creation.Outcome.Should().Be(JobCreationOutcome.Created);
            (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull("the job exists only once its transaction commits");
            (await store.ClaimJobAsync(Claim, Ct)).Should().BeNull("no worker claims a job whose transaction is still open");
            await transaction.CommitAsync(Ct);
        }

        (await store.GetJobAsync(creation.JobId, Ct))!.State.Should().Be(JobState.Enqueued, "the transaction committed");
        (await store.GetJobHistoryAsync(creation.JobId, Ct)).Should().ContainSingle().Which.Reason.Should().Be(JobTransitionReason.Created);
        (await store.ClaimJobAsync(Claim, Ct))!.Job.Id.Should().Be(creation.JobId, "a worker claims it once it exists");
    }

    /// <summary>
    /// A job created in a transaction that rolls back leaves nothing, and the unique key it took is free once the
    /// transaction ended.
    /// </summary>
    public static async Task AJobCreatedInATransactionThatRollsBack_LeavesNothing_AndItsKeyIsFreeAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        JobCreation creation;
        await using (var transaction = await conformance.BeginTransactionAsync(Ct))
        {
            creation = await store.CreateJobAsync(Job(Key), transaction, "client", Ct);
            creation.Outcome.Should().Be(JobCreationOutcome.Created);
            await transaction.RollbackAsync(Ct);
        }

        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull("a rollback leaves nothing");
        (await store.GetJobHistoryAsync(creation.JobId, Ct)).Should().BeNull("nor any history");
        (await conformance.ReadAllJobsAsync(Ct)).Should().BeEmpty();
        (await store.CreateJobAsync(Job(Key), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created, "the rolled-back job holds no key");
    }

    /// <summary>
    /// A create refused in a transaction because an active job holds its key leaves the transaction usable: what the
    /// application writes in it, here another job, commits.
    /// </summary>
    public static async Task ADuplicateRefusedInATransaction_LeavesTheTransactionUsableAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var holder = (await store.CreateJobAsync(Job(Key), "client", Ct)).JobId;
        JobCreation other;
        await using (var transaction = await conformance.BeginTransactionAsync(Ct))
        {
            var strict = new NewJob(Name, "{}", Queue, uniqueKey: Key, duplicatePolicy: DuplicatePolicy.Error);
            (await FluentActions.Awaiting(() => store.CreateJobAsync(strict, transaction, "client", Ct)).Should().ThrowAsync<DuplicateJobException>())
                .Which.ExistingJobId.Should().Be(holder);
            other = await store.CreateJobAsync(Job(), transaction, "client", Ct);
            await transaction.CommitAsync(Ct);
        }

        (await conformance.ReadAllJobsAsync(Ct)).Select(j => j.Id).Should().Equal([holder, other.JobId], "the refused job is not stored, and the other one is");
    }

    /// <summary>A store without transactional enqueue refuses a create in a transaction, and stores nothing.</summary>
    public static async Task CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothingAsync(ConformanceStore conformance)
    {
        await using var transaction = new ForeignTransaction();

        await FluentActions.Awaiting(() => conformance.Store.CreateJobAsync(Job(), transaction, "client", Ct))
            .Should().ThrowAsync<NotSupportedException>("only a store that reports TransactionalEnqueue implements it");

        (await conformance.ReadAllJobsAsync(Ct)).Should().BeEmpty();
    }

    /// <summary>
    /// Round after round, a wait for work on one node ends once another node creates a job. The test's own timeout bounds
    /// a wait that never ends.
    /// </summary>
    public static async Task AWaitForWork_EndsWhenAnotherNodeCreatesAJobAsync(IReadOnlyList<IJobStore> nodes, int rounds)
    {
        var (waiter, writer) = (nodes[0], nodes[^1]);
        for (var round = 0; round < rounds; round++)
        {
            var wait = waiter.WaitForWorkAsync(Ct);
            await writer.CreateJobAsync(Job(), $"client-{round}", Ct);

            await wait;
        }
    }

    /// <summary>A wait for work on a store without push notifications does not end when another node creates a job, only when it is cancelled.</summary>
    public static async Task AWaitForWork_WithoutPushNotifications_EndsOnlyWhenItIsCancelledAsync(IReadOnlyList<IJobStore> nodes)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var wait = nodes[0].WaitForWorkAsync(stop.Token);
        await nodes[^1].CreateJobAsync(Job(), "client", Ct);

        wait.IsCompleted.Should().BeFalse("a store without push notifications never completes the wait: its nodes poll");
        await stop.CancelAsync();
        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<OperationCanceledException>("the token ends the wait");
    }

    public static async Task AWaitForWork_WithACancelledToken_ThrowsAsync(IJobStore store)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.WaitForWorkAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }
}
