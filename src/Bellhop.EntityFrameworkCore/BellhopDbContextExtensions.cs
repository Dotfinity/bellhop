using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.EntityFrameworkCore;

/// <summary>
/// Enqueues Bellhop jobs through a <see cref="DbContext"/>, inside the context's current transaction, so a job exists
/// exactly when the entities saved in that transaction do.
/// </summary>
public static class BellhopDbContextExtensions
{
    /// <summary>
    /// Stores a job as enqueued inside the context's current transaction, the direct path: the job is written in the
    /// application's database by the job store, so it exists, and a worker can claim it, only once that transaction
    /// commits, and a rollback leaves neither the job nor the entities saved with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call is <see cref="IJobClient.EnqueueAsync"/> with the context's transaction as
    /// <see cref="EnqueueOptions.Transaction"/>: the job store must support transactional enqueue
    /// (<see cref="StoreCapabilities.TransactionalEnqueue"/>) and share the application's database. The store decides
    /// whether it does, so a store on another database rejects the call, and so does a store without the capability.
    /// Bellhop never commits, rolls back or disposes the transaction: begin it with
    /// <c>context.Database.BeginTransactionAsync()</c> and commit it after <c>SaveChangesAsync</c>.
    /// </para>
    /// <para>
    /// No <see cref="Events.IJobEvents.OnEnqueued"/> is raised for the job, since Bellhop cannot see whether the
    /// transaction commits. The <see cref="IJobClient"/> comes from the container the context was created from, so the
    /// context must be registered with AddDbContext or AddDbContextFactory in the same container as AddBellhop.
    /// </para>
    /// </remarks>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="context">The context whose current transaction the job is created in.</param>
    /// <param name="job">The job.</param>
    /// <param name="options">
    /// Settings for this job, or null for the job type's; its transaction must be left unset, as the context's is used.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The new job's id; or, when an active job holds the call's unique key and nothing was created, that job's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> or <paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> sets a transaction; or the store cannot write through the context's transaction, which
    /// is on a database other than the store's; or a setting is invalid, as <see cref="IJobClient.EnqueueAsync"/> says.
    /// Nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The context has no current transaction, or was not created from a container where Bellhop's client is registered,
    /// or does not use a relational provider; or <see cref="IJobClient.EnqueueAsync"/> fails so.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The store does not support transactional enqueue, or jobs run inline; or <see cref="IJobClient.EnqueueAsync"/>
    /// fails so. Nothing was stored.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static Task<EnqueueResult> EnqueueAsync<TJob>(
        this DbContext context, TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(job);
        if (options?.Transaction is not null)
        {
            throw new ArgumentException(
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Transaction)} is set, but this call creates the job in the " +
                $"context's current transaction, so nothing was stored. Leave it unset, or call {nameof(IJobClient)}." +
                $"{nameof(IJobClient.EnqueueAsync)} to pass a transaction of your own.",
                nameof(options));
        }

        // Rejected rather than enqueued at once: outside a transaction the job would not depend on the entities saved
        // with it, which is the one thing this call promises.
        var transaction = context.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException(
            $"The {context.GetType().Name} has no current transaction, so the job was not enqueued. Begin one with " +
            "context.Database.BeginTransactionAsync() and commit it after SaveChangesAsync, or call " +
            $"{nameof(IJobClient)}.{nameof(IJobClient.EnqueueAsync)} to enqueue a job outside any transaction.");

        var client = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?.GetService<IJobClient>() ?? throw new InvalidOperationException(
            $"The {context.GetType().Name} was not created from a container where Bellhop's {nameof(IJobClient)} is registered, " +
            "so the job was not enqueued. Register the context with AddDbContext or AddDbContextFactory in the same container " +
            "as AddBellhop with AddClient or AddWorker, or give its options that container with UseApplicationServiceProvider.");

        return client.EnqueueAsync(job, (options ?? new EnqueueOptions()).WithTransaction(transaction), ct);
    }
}
