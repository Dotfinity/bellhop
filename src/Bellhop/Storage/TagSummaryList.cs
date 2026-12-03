namespace Bellhop.Storage;

/// <summary>One page of the tags in use in the store's namespace (<see cref="IJobStore.GetTagSummariesAsync"/>).</summary>
public sealed class TagSummaryList
{
    /// <summary>Gets the page's tags, in the store's order; empty when no tag follows the cursor.</summary>
    public required IReadOnlyList<TagSummary> Tags { get; init; }

    /// <summary>
    /// Gets the cursor of the next page, to pass as <see cref="TagSummaryPage.After"/>; null when no tag follows this
    /// page. It is the store's own text, at most <see cref="TagSummaryPage.MaxAfterLength"/> characters.
    /// </summary>
    public string? Next { get; init; }
}
