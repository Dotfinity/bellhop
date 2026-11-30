using System.Data.Common;
using Bellhop.Storage;

namespace Bellhop;

/// <summary>
/// Settings for one enqueue or schedule call. A value given here wins over the job type's attribute and its fluent
/// configuration; a value left null falls back to them.
/// </summary>
/// <remarks>
/// Every setting is honoured; the transaction only on a store with transactional enqueue.
/// </remarks>
public sealed class EnqueueOptions
{
    private DbTransaction? _transaction;

    /// <summary>Gets the queue the job goes to; null for the job type's queue, or <c>default</c>.</summary>
    public string? Queue { get; init; }

    /// <summary>Gets the job's priority within its queue; null for the job type's priority, or 0.</summary>
    public int? Priority { get; init; }

    /// <summary>
    /// Gets the unique key: while a job holding it is active (scheduled, enqueued, processing, awaiting, failed or
    /// unroutable), no second job with it is created, whatever its name or queue; null for none. Keys are compared
    /// ordinally, character for character, and are 1 to <see cref="NewJob.MaxUniqueKeyLength"/> characters with no
    /// control character and no white space at either end. Derive it from what makes the work the same, such as
    /// <c>order-42</c>.
    /// </summary>
    public string? UniqueKey { get; init; }

    /// <summary>
    /// Gets what happens when an active job holds <see cref="UniqueKey"/>; null for the job type's policy, or
    /// <see cref="Bellhop.DuplicatePolicy.Ignore"/>. It decides nothing for a call without a unique key.
    /// </summary>
    public DuplicatePolicy? DuplicatePolicy { get; init; }

    /// <summary>
    /// Gets tags the job can be found by, such as <c>billing</c> or <c>tenant:acme</c>; null for none. Each is
    /// <c>key</c> or <c>key:value</c>: 1 to <see cref="NewJob.MaxTagLength"/> characters with at most one ':', a key and a
    /// value that are not empty, no control character, and no white space at either end or next to the ':'. They are
    /// added to the job type's <see cref="Attributes.TagAttribute"/> tags and those enqueue middleware adds
    /// (<see cref="IEnqueueMiddleware"/>); a tag given twice is kept once, and a job carries at most
    /// <see cref="NewJob.MaxTagCount"/>. A malformed tag, or too many, fails the call with
    /// <see cref="ArgumentException"/> and stores nothing. A query by tag matches the exact string: <c>tenant</c> does not
    /// find <c>tenant:acme</c>.
    /// </summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>
    /// Gets how long one execution may run, counted from its claim, before its handler's cancellation token is
    /// signalled; null for the job type's timeout, or <see cref="BellhopOptions.DefaultJobTimeout"/>. Greater than zero
    /// and at most 30 days.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets the number of attempts in total, the first one included, at least 1; null for the job type's number, or
    /// <see cref="BellhopOptions.MaxAttempts"/>.
    /// </summary>
    public int? MaxAttempts { get; init; }

    /// <summary>
    /// Gets the waits after the job's failed attempts, as <see cref="BellhopOptions.RetryDelays"/> describes them; null
    /// for the job type's delays, or the global ones. From 1 to 100 delays, each from zero to 30 days.
    /// </summary>
    public IReadOnlyList<TimeSpan>? RetryDelays { get; init; }

    /// <summary>
    /// Gets the concurrency key: no claim makes more jobs with it processing at once, across all nodes, than its Max,
    /// which is 1 unless one is set through <see cref="Throttling.IThrottleManager"/>; null for the job type's key, or
    /// none. A <c>{Name}</c> placeholder, as in <c>tenant:{TenantId}</c>, is filled from the job's top-level property of
    /// that name: its exact name, else the only one that matches ignoring case. A string gives its value, a number its
    /// JSON text, and a boolean <c>true</c> or <c>false</c>. A key with a brace outside a placeholder, a placeholder whose
    /// property is missing, null, an object or an array, or a key that, filled, is not 1 to
    /// <see cref="NewJob.MaxThrottleKeyLength"/> characters with no control character and no white space at either end,
    /// fails the call with <see cref="ArgumentException"/> and stores nothing. Keys are compared ordinally.
    /// </summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>
    /// Gets the application's open database transaction to create the job in, so the job exists, and a worker can claim
    /// it, exactly when the transaction commits; a rollback leaves no job. Bellhop never commits, rolls back or disposes
    /// it. Only a store whose capabilities include <see cref="StoreCapabilities.TransactionalEnqueue"/> can take one; on any
    /// other store the call fails with <see cref="NotSupportedException"/> and stores nothing. A transaction the store
    /// cannot write through (of another provider, completed, on a connection that is not open, or on a database other than
    /// the store's) fails the call with <see cref="ArgumentException"/>; nothing is written and the transaction is left
    /// usable.
    /// </summary>
    /// <remarks>
    /// EnqueueAsync and both ScheduleAsync overloads honour it. ContinueWithAsync and ChainAsync reject it with
    /// <see cref="NotSupportedException"/>, and so does an enqueue under inline execution, which would run the job
    /// before the transaction commits. A job created in the application's transaction raises no
    /// <see cref="Events.IJobEvents.OnEnqueued"/>, since Bellhop cannot see whether the transaction commits.
    /// </remarks>
    public DbTransaction? Transaction
    {
        get => _transaction;
        init => _transaction = value;
    }

    /// <summary>
    /// A copy of these options with every setting kept and only the transaction replaced, so a caller that supplies the
    /// transaction itself leaves the application's options as they were.
    /// </summary>
    internal EnqueueOptions WithTransaction(DbTransaction transaction)
    {
        var copy = (EnqueueOptions)MemberwiseClone();
        copy._transaction = transaction;
        return copy;
    }
}
