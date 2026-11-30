using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// A store's secondary index: entries that file a job under an index and a value, such as a tag or a correlation id,
/// so jobs can be found and counted by them.
/// </summary>
/// <remarks>
/// <para>
/// An entry is the triple of job id, index and value, and it is held at most once. Index names and values are compared
/// ordinally and case-sensitively, exactly as given; nothing is trimmed or normalised. Entries are kept per namespace,
/// as jobs are (<see cref="IJobStore"/>): every call adds, removes, finds and counts the store's namespace's, and an
/// entry is for one of that namespace's own jobs. Adding one for another namespace's job id is not supported: a store
/// may key entries by index, value and job id across all its namespaces.
/// </para>
/// <para>
/// Every call changes at most one entry and makes its whole change or none. Adding an entry that exists, or removing
/// one that does not, changes nothing, so a call whose outcome is unknown can be repeated.
/// </para>
/// <para>
/// An entry is not tied to a job record: <see cref="AddAsync"/> does not check that the job exists. Store operations
/// that remove jobs document whether they also remove the job's entries.
/// </para>
/// <para>
/// Argument rules, the same for every store: an index name is 1 to <see cref="MaxIndexLength"/> characters and not
/// white space only; a value is 1 to <see cref="MaxValueLength"/> characters; neither holds a NUL character or an
/// unpaired surrogate. A call that breaks them throws <see cref="ArgumentException"/> and changes nothing.
/// </para>
/// <para>
/// Every call honours <c>ct</c>: when it is cancelled before the call starts, the call throws
/// <see cref="OperationCanceledException"/> and changes nothing. A call that fails or is cancelled after it started
/// may have made its change; the caller repeats it to be sure. A store that cannot be reached throws its own
/// exception.
/// </para>
/// </remarks>
public interface IJobIndex
{
    /// <summary>The longest index name, in UTF-16 code units.</summary>
    const int MaxIndexLength = 64;

    /// <summary>The longest indexed value, in UTF-16 code units.</summary>
    const int MaxValueLength = 256;

    /// <summary>
    /// The index a job's tags are filed under, each tag as the value exactly as it was set. The store files them itself;
    /// an entry added or removed directly through <see cref="AddAsync"/> or <see cref="RemoveAsync"/> does not change
    /// the job's <see cref="JobInfo.Tags"/>.
    /// </summary>
    const string TagIndex = "tag";

    /// <summary>
    /// The index a job's correlation id is filed under, the id as the value exactly as it was captured. The store files
    /// it itself; an entry added or removed directly through <see cref="AddAsync"/> or <see cref="RemoveAsync"/> does not
    /// change the job's <see cref="JobInfo.CorrelationId"/>.
    /// </summary>
    const string CorrelationIdIndex = "correlationId";

    /// <summary>
    /// Files a job under an index and a value. Reads and changes the one entry; nothing else.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="index">The index name, such as "tag".</param>
    /// <param name="value">The value the job is filed under.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the entry was added; false when it already existed and nothing changed.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="index"/> or <paramref name="value"/> breaks the argument rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct);

    /// <summary>
    /// Removes one entry. Reads and changes that entry only; the job and its other entries are untouched.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="index">The index name.</param>
    /// <param name="value">The value the job was filed under.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the entry was removed; false when there was none and nothing changed.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="index"/> or <paramref name="value"/> breaks the argument rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct);

    /// <summary>
    /// Reads one page of the jobs filed under an index and a value. Changes nothing.
    /// </summary>
    /// <remarks>
    /// The page holds the ids after <see cref="JobIndexPage.After"/>, in ascending order of their values, at most
    /// <see cref="JobIndexPage.Size"/> of them. The order is the store's own, such as its database collation, and the
    /// same for every page; stores need not agree with each other. It must be strict: no two different ids compare
    /// equal in it, or paging would skip one. Each page is read from one consistent state. While a caller
    /// pages through, an entry present the whole time is returned exactly once; one added or removed meanwhile may or
    /// may not be.
    /// </remarks>
    /// <param name="index">The index name.</param>
    /// <param name="value">The value.</param>
    /// <param name="page">Which page to read.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The page's ids; fewer than the page size, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="index"/> or <paramref name="value"/> breaks the argument rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct);

    /// <summary>
    /// Counts the jobs filed under an index and a value. Changes nothing.
    /// </summary>
    /// <param name="index">The index name.</param>
    /// <param name="value">The value.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The number of entries, which is the number of ids paging through <see cref="QueryAsync"/> returns.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="index"/> or <paramref name="value"/> breaks the argument rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<long> CountAsync(string index, string value, CancellationToken ct);
}
