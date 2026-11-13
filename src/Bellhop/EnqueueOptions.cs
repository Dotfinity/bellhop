using System.Data.Common;
using Bellhop.Storage;

namespace Bellhop;

/// <summary>
/// Settings for one enqueue or schedule call. A value given here wins over the job type's attribute and its fluent
/// configuration; a value left null falls back to them.
/// </summary>
/// <remarks>
/// This preview stores the queue, the priority, the max attempts, the retry delays and the timeout. The other settings are not
/// supported yet, and a call that sets one fails with <see cref="NotSupportedException"/> and stores nothing, rather
/// than ignoring it.
/// </remarks>
public sealed class EnqueueOptions
{
    /// <summary>Gets the queue the job goes to; null for the job type's queue, or <c>default</c>.</summary>
    public string? Queue { get; init; }

    /// <summary>Gets the job's priority within its queue; null for the job type's priority, or 0.</summary>
    public int? Priority { get; init; }

    /// <summary>Gets the unique key: while an active job holds it, no second job with it is created. Not supported yet.</summary>
    public string? UniqueKey { get; init; }

    /// <summary>Gets what happens when the unique key is already held; null for the job type's policy. Not supported yet.</summary>
    public DuplicatePolicy? DuplicatePolicy { get; init; }

    /// <summary>Gets the key/value tags the job can be found by. Not supported yet.</summary>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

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

    /// <summary>Gets the concurrency key; null for the job type's key. Not supported yet.</summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>
    /// Gets the application's database transaction to create the job in, so the job exists exactly when the
    /// transaction commits. Only a store whose capabilities include <see cref="StoreCapabilities.TransactionalEnqueue"/>
    /// can take one; on any other store the call fails with <see cref="NotSupportedException"/> and stores nothing.
    /// </summary>
    public DbTransaction? Transaction { get; init; }
}
