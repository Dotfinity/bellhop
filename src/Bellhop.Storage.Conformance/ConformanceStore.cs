using System.Data.Common;
using Bellhop.Jobs;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// One store under the conformance suite: an empty storage with its schema in place, created for one test and disposed
/// after it. A store author derives from it to give the suite the store and the few writes no store member makes, such as
/// a state no single call ends in, or time passing.
/// </summary>
/// <remarks>
/// <para>
/// The suite reads the store's time only through <see cref="IJobStore.GetUtcNowAsync"/>, moves it only through
/// <see cref="PassTimeAsync"/>, and never waits for wall-clock time to pass, so a correct store passes it
/// deterministically. One whose clock can step back between two calls overrides <see cref="FreezeTimeAsync"/>.
/// </para>
/// <para>
/// Passing time may move the times the store holds back rather than its clock forward, the easy way for a store whose
/// clock is a database server's. That moves the times it reports too, so the suite never compares a time it read before
/// a <see cref="PassTimeAsync"/> with one read after it: it reads again. <see cref="ExpireLeaseAsync"/> and
/// <see cref="AgeAsync"/> pass time by default, and some checks compare times read on either side of them, so a store
/// that moves its stored times overrides both to move only the times of the job they name.
/// </para>
/// <para>
/// The suite calls the members of one instance from one test, some of them at once from the tasks of a race check.
/// </para>
/// </remarks>
public abstract class ConformanceStore : IAsyncDisposable
{
    /// <summary>The store under test, bound to the default namespace.</summary>
    public abstract IJobStore Store { get; }

    /// <summary>
    /// The finest time the store keeps: a time it stores is kept to a whole number of these. One tick unless the store
    /// keeps less, as a database's timestamp keeps microseconds.
    /// </summary>
    public virtual TimeSpan TimeResolution => TimeSpan.FromTicks(1);

    /// <summary>
    /// How far the store's clock can step back between two calls when <see cref="FreezeTimeAsync"/> cannot stop it: an
    /// allowance for a test clock that cannot be frozen, not a promise about the order of the store's times. A check that
    /// bounds the time a call took by the store's times read in other calls widens the bound by it, and one that reads as
    /// due what an earlier call created first passes this much time. Zero by default, so those checks stay exact.
    /// </summary>
    public virtual TimeSpan ClockStepBack => TimeSpan.Zero;

    /// <summary>
    /// The store bound to <paramref name="namespaceName"/> on the same storage, the default namespace's included. The
    /// suite asks it only of a store that reports <see cref="StoreCapabilities.Namespaces"/>. Stores it returns are this
    /// instance's to dispose.
    /// </summary>
    /// <param name="namespaceName">A valid namespace name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotSupportedException">The derived class does not override it.</exception>
    public virtual Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct) =>
        throw new NotSupportedException(
            $"{GetType().Name} reports StoreCapabilities.Namespaces but cannot bind another namespace; override {nameof(ForNamespaceAsync)}.");

    /// <summary>
    /// Another store of the default namespace on the same storage, as a second node opens it, with its own connections and
    /// caches: the race checks spread their callers over the stores it gives. Stores it opens are this instance's to
    /// dispose. By default <see cref="Store"/> itself, right for a store that has no per-node state.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    public virtual Task<IJobStore> OpenNodeAsync(CancellationToken ct) => Task.FromResult(Store);

    /// <summary>
    /// Begins a transaction on a connection of its own to the store's database, as an application begins one to create a
    /// job in it (<see cref="IJobStore.CreateJobInTransactionAsync"/>). The suite asks it only of a store that reports
    /// <see cref="StoreCapabilities.TransactionalEnqueue"/>, and commits or rolls back and disposes the transaction itself;
    /// the connection is this instance's to dispose.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The open transaction.</returns>
    /// <exception cref="NotSupportedException">The derived class does not override it.</exception>
    public virtual Task<DbTransaction> BeginTransactionAsync(CancellationToken ct) =>
        throw new NotSupportedException(
            $"{GetType().Name} reports StoreCapabilities.TransactionalEnqueue but cannot begin a transaction; override {nameof(BeginTransactionAsync)}.");

    /// <summary>
    /// Lets at least <paramref name="time"/> of the store's time pass for everything it holds, and at most a second more:
    /// every wait, lease, due time, cooldown and retention it judges has that much longer behind it.
    /// </summary>
    /// <param name="time">How much time passes; zero or more.</param>
    /// <param name="ct">Cancels the call.</param>
    public abstract Task PassTimeAsync(TimeSpan time, CancellationToken ct);

    /// <summary>
    /// From this call on, the store's time moves only through <see cref="PassTimeAsync"/>. The suite calls it before it
    /// reads <see cref="Store"/>, in a check that compares two times the store took from its clock in separate calls. By
    /// default it does nothing, right for a store whose clock never steps back; one whose clock can (a database server's,
    /// on a virtual machine) overrides it, and may give a different <see cref="Store"/> from then on.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    public virtual Task FreezeTimeAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Makes the lease of the processing job end before the store's time, so recovery takes it back. By default it reads
    /// the job's lease end and the store's time and passes time past it.
    /// </summary>
    /// <param name="id">A processing job of the default namespace.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="InvalidOperationException">The store has no such job, or the job holds no lease.</exception>
    public virtual async Task ExpireLeaseAsync(JobId id, CancellationToken ct)
    {
        var job = await Store.GetJobAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"The store has no job {id}.");
        var expires = job.LeaseExpiresAt ?? throw new InvalidOperationException($"Job {id} holds no lease.");
        var now = await Store.GetUtcNowAsync(ct).ConfigureAwait(false);
        if (now <= expires)
        {
            await PassTimeAsync(expires - now + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the finished job's latest transition at least <paramref name="age"/> old by the store's time. It may age other
    /// jobs with it; the suite relies only on this one. By default it passes time from the latest transition's time.
    /// </summary>
    /// <param name="id">A job of the default namespace with at least one transition.</param>
    /// <param name="age">How old the latest transition must be.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="InvalidOperationException">The store has no such job, or it has no transition.</exception>
    public virtual async Task AgeAsync(JobId id, TimeSpan age, CancellationToken ct)
    {
        var history = await Store.GetJobHistoryAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"The store has no job {id}.");
        if (history.Count == 0)
        {
            throw new InvalidOperationException($"Job {id} has no transition to age.");
        }

        var now = await Store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var old = history[^1].At + age;
        if (now < old)
        {
            await PassTimeAsync(old - now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Rewrites only the stored state of the job, recording no transition, for the states no single call ends in
    /// (<see cref="JobState.Unroutable"/>, <see cref="JobState.Awaiting"/>). The job must be enqueued: the suite asks it of
    /// a job it has just created.
    /// </summary>
    /// <param name="id">An enqueued job of the default namespace.</param>
    /// <param name="state">The state it is then in.</param>
    /// <param name="ct">Cancels the call.</param>
    public abstract Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct);

    /// <summary>Rewrites only the job's creation time, which no store member sets.</summary>
    /// <param name="id">A job of the default namespace.</param>
    /// <param name="createdAt">The creation time it then has, kept to <see cref="TimeResolution"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    public abstract Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct);

    /// <summary>
    /// Drops every stored occurrence of the default namespace's recurring job, keeping their jobs, as no store member does:
    /// what a reader finds once an occurrence it would judge is gone. A recurring job of that name in another namespace
    /// keeps its occurrences.
    /// </summary>
    /// <param name="recurringName">A recurring job of the default namespace that has occurrences.</param>
    /// <param name="ct">Cancels the call.</param>
    public abstract Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct);

    /// <summary>
    /// Waits until a read sees every write the store committed before this call. By default it does nothing, right for a
    /// store whose reads see a write at once; one that positions what it reads by what has ended (a database's
    /// transaction horizon) overrides it.
    /// </summary>
    /// <param name="ct">Cancels the wait.</param>
    public virtual Task SettleAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Every job of the default namespace, in the order they were created, read from the store's own data rather than
    /// through <see cref="IJobStore.QueryJobsAsync"/>, which some checks test against it.
    /// </summary>
    /// <param name="ct">Cancels the read.</param>
    public abstract Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct);

    /// <summary>Releases the storage and every store this instance opened.</summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases the storage and every store this instance opened; nothing by default.</summary>
    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
}
