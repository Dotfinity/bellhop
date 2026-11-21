using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>Which page of a paged store read to return.</summary>
/// <remarks>
/// Pages are keyed by job id, not by position: a read returns the ids after <see cref="After"/> in its own order, which
/// is ascending for <see cref="IJobIndex.QueryAsync"/> and <see cref="IJobStore.QueryDeadLetteredJobsAsync"/> and
/// descending for <see cref="IJobStore.QueryJobsAsync"/>. To read the next page, pass the last id of this one. Entries
/// that change between pages therefore never shift other entries into or out of a page.
/// </remarks>
public sealed class JobIndexPage
{
    /// <summary>The largest page size.</summary>
    public const int MaxSize = 1000;

    /// <summary>Creates a page request.</summary>
    /// <param name="size">How many entries, ids or jobs, to return at most, from 1 to <see cref="MaxSize"/>.</param>
    /// <param name="after">The id the page starts after, or null for the first page. It need not be in the index or the id of a stored job.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is outside 1 to <see cref="MaxSize"/>.</exception>
    public JobIndexPage(int size, JobId? after = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, MaxSize);
        Size = size;
        After = after;
    }

    /// <summary>Gets the most entries the page holds.</summary>
    public int Size { get; }

    /// <summary>Gets the id the page starts after, or null for the first page.</summary>
    public JobId? After { get; }
}
