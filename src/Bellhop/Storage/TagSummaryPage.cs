namespace Bellhop.Storage;

/// <summary>Which page of <see cref="IJobStore.GetTagSummariesAsync"/> to return.</summary>
/// <remarks>
/// Pages are keyed by a cursor, not by position: to read the next page, pass the <see cref="TagSummaryList.Next"/> of
/// this one. Tags added or removed between pages therefore never shift other tags into or out of a page.
/// </remarks>
public sealed class TagSummaryPage
{
    /// <summary>The largest page size.</summary>
    public const int MaxSize = 1000;

    /// <summary>The longest cursor a store gives or takes, in UTF-16 code units.</summary>
    public const int MaxAfterLength = 2 * IJobIndex.MaxValueLength;

    /// <summary>Creates a page request.</summary>
    /// <param name="size">How many tags to return at most, from 1 to <see cref="MaxSize"/>.</param>
    /// <param name="after">
    /// The <see cref="TagSummaryList.Next"/> of the page before, or null for the first page. It is the store's own text
    /// and need not name a tag that is still in use.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is outside 1 to <see cref="MaxSize"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="after"/> is empty, longer than <see cref="MaxAfterLength"/>, or holds a NUL character or an
    /// unpaired surrogate. The message never quotes it.
    /// </exception>
    public TagSummaryPage(int size, string? after = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, MaxSize);
        if (after is not null && StoreText.FindProblem(after, MaxAfterLength, allowBlank: true) is { } problem)
        {
            throw new ArgumentException($"The cursor is not valid. {problem}", nameof(after));
        }

        Size = size;
        After = after;
    }

    /// <summary>Gets the most tags the page holds.</summary>
    public int Size { get; }

    /// <summary>Gets the cursor the page starts after, or null for the first page.</summary>
    public string? After { get; }
}
